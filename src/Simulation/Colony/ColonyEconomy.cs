using System;
using System.Collections.Generic;
using System.Linq;
using Ultfront.Simulation.Core;

namespace Ultfront.Simulation.Colony;

public sealed partial class ColonyWorld
{
    // ---------- Hourly production and wages ----------

    private void Produce()
    {
        var fiscal = Config.Fiscal;
        foreach (var e in State.Enterprises)
        {
            var type = types[e.Type];
            Regrow(e, type);
            if (e.Suspended) { e.Status = EnterpriseStatus.Suspended; continue; }
            var city = CityById(e.CityId)!;
            long account = Ledger.EnterpriseAccount(e.Id);
            long bill = checked(e.Workers * e.Wage);
            long shortOfPay = bill - State.Ledger.Balance(account);
            if (shortOfPay > 0)
            {
                long owner = e.Owner == Owner.State ? Ledger.Treasury : Ledger.Investors;
                long covered = PayUpTo(owner, account, shortOfPay, e.Owner == Owner.State ? MoneyReason.Subsidy : MoneyReason.CapitalInjection);
                if (e.Owner == Owner.State) State.SubsidiesToday += covered;
                else e.OwnerCoveredToday = true;
            }
            long paid = Math.Min(bill, State.Ledger.Balance(account));
            long tax = paid * fiscal.IncomeTaxPermille / 1000;
            Pay(account, Ledger.CityAccount(city.Id), paid - tax, MoneyReason.Wages);
            Pay(account, Ledger.Treasury, tax, MoneyReason.IncomeTax);
            city.IncomeToday += paid - tax;
            Attribute(city, IncomeSource.Labor, paid - tax);
            State.StateIncomeToday += tax;
            e.CostsToday += paid;
            long effective = bill == 0 ? 0 : (long)((Int128)e.Workers * paid / bill);
            if (e.ConditionPermille < 950) effective = effective * e.ConditionPermille / 1000;
            if (InCity(e)) { OfferService(e, type, effective, paid, bill); continue; }
            e.WorkCarry = checked(e.WorkCarry + effective);
            e.WorkCostCarry = checked(e.WorkCostCarry + paid);
            var status = e.Workers == 0 ? (Overstocked(e) ? EnterpriseStatus.Overstocked : Starved(e) ? EnterpriseStatus.NoInputs : EnterpriseStatus.NoWorkers) :
                paid < bill ? EnterpriseStatus.NoCash : EnterpriseStatus.Working;
            long work = checked(type.Workers * type.CycleHours);
            if (e.ConditionPermille < 100) status = EnterpriseStatus.Maintenance;
            else for (int batch = 0; batch < e.Level && e.WorkCarry >= work; batch++)
            {
                long labor = (long)((Int128)e.WorkCostCarry * work / e.WorkCarry);
                var blocked = TryBatch(e, type, labor);
                if (blocked is not null) { status = blocked.Value; break; }
                e.WorkCarry -= work;
                e.WorkCostCarry -= labor;
            }
            // Unused hours cannot accumulate into unbounded future capacity.
            long maxCarry = checked(work * e.Level);
            if (e.WorkCarry > maxCarry)
            {
                long retained = (long)((Int128)e.WorkCostCarry * maxCarry / e.WorkCarry);
                e.IdleCostToday += e.WorkCostCarry - retained;
                e.WorkCostCarry = retained; e.WorkCarry = maxCarry;
            }
            if (effective == 0 && e.WorkCarry == 0) { e.IdleCostToday += e.WorkCostCarry; e.WorkCostCarry = 0; }
            e.Status = status;
        }
    }

    private EnterpriseStatus? TryBatch(Enterprise e, EnterpriseType type, long laborCost)
    {
        PlotRef? plot = e.Cell is int cell ? plots[cell] : null;
        if (plot is { } p0 && p0.Basin.RemainingGrams[p0.Index] == 0) return EnterpriseStatus.Depleted;
        long[] outputMass = type.Outputs.Select(o => Kg(o.Kg)).ToArray();
        if (plot is { } p) outputMass[0] = Math.Min(outputMass[0], p.Basin.RemainingGrams[p.Index]);
        if (type.Renewable is not null && e.RenewableGrams < outputMass[0]) return EnterpriseStatus.ResourceRecovering;
        for (int i = 0; i < type.Outputs.Length; i++)
        {
            int g = Config.GoodIndex(type.Outputs[i].Good);
            long cap = Math.Max(outputMass[i], Kg(type.Outputs[i].Kg) * e.Level * Config.Market.MaxStockHours / type.CycleHours);
            if (e.Stock[g] + outputMass[i] > cap) return EnterpriseStatus.StorageFull;
        }
        foreach (var input in type.Inputs)
            if (e.Stock[Config.GoodIndex(input.Good)] < Kg(input.Kg)) return EnterpriseStatus.NoInputs;
        var used = new List<StockLot>();
        foreach (var input in type.Inputs)
        {
            int g = Config.GoodIndex(input.Good);
            used.AddRange(TakeStock(e.Stock, e.Lots, g, Kg(input.Kg)));
            State.Consumed[g] = checked(State.Consumed[g] + Kg(input.Kg));
        }
        int quality = Math.Min(e.ConditionPermille, LotQuality(used));
        if (plot is { } deposit)
        {
            long remaining = deposit.Basin.RemainingGrams[deposit.Index];
            long initial = deposit.Basin.InitialGrams[deposit.Index];
            quality = Math.Min(quality, 650 + (int)((Int128)350 * remaining / initial));
            deposit.Basin.RemainingGrams[deposit.Index] -= outputMass[0];
            if (deposit.Basin.RemainingGrams[deposit.Index] == 0) Log($"Участок исчерпан: {type.Name}.");
        }
        if (type.Renewable is not null) e.RenewableGrams -= outputMass[0];
        long output = outputMass.Sum();
        long materials = LotCost(used);
        long depreciation = (long)((Int128)Credits(type.BuildCost) * type.WearPerCycle / 1_000_000);
        long cost = checked(materials + laborCost + depreciation);
        e.ProductionCostToday = checked(e.ProductionCostToday + cost);
        long waste = Math.Max(0, used.Sum(l => l.Grams) - output);
        e.WasteToday = checked(e.WasteToday + waste);
        long remainingOutput = output, remainingCost = cost;
        var produced = new List<StockLot>(type.Outputs.Length);
        for (int i = 0; i < type.Outputs.Length; i++)
        {
            int g = Config.GoodIndex(type.Outputs[i].Good);
            long grams = outputMass[i];
            long share = (long)((Int128)remainingCost * grams / remainingOutput);
            var lot = NewLot(g, grams, e.Id, quality, share);
            AddStock(e.Stock, e.Lots, g, lot);
            produced.Add(lot);
            remainingCost -= share; remainingOutput -= grams;
            e.ProducedToday = checked(e.ProducedToday + grams);
            State.Produced[g] = checked(State.Produced[g] + grams);
        }
        e.WearCarry += type.WearPerCycle;
        e.ConditionPermille = Math.Max(0, e.ConditionPermille - (int)(e.WearCarry / 1000));
        e.WearCarry %= 1000;
        e.LastBatch = new ProductionRun(Hour, used.ToArray(), produced.ToArray(), laborCost, materials, depreciation, waste);
        return null;
    }

    private bool SuitableRenewable(Dir at, RenewableRule rule)
    {
        var terrain = Terrain.At(at);
        return terrain.Arable && (!rule.Forest || terrain.Zone is Biome.Forest or Biome.Taiga or Biome.Rainforest || terrain.Moisture >= 45);
    }
    private long RenewableCapacity(Enterprise e, RenewableRule rule) => checked(Kg(rule.CapacityKg) * e.Level);
    private void InitializeRenewable(Enterprise e, EnterpriseType type)
    {
        if (type.Renewable is not { } rule) return;
        e.RenewableCapacity = RenewableCapacity(e, rule);
        e.RenewableGrams = e.RenewableCapacity;
    }
    private void Regrow(Enterprise e, EnterpriseType type)
    {
        if (type.Renewable is not { } rule) return;
        var terrain = Config.NaturalLandscape ? Terrain.At(e.Position, State.Environment!) : Terrain.At(e.Position);
        int climate = Math.Clamp(750 + terrain.Moisture * 5, 750, 1250);
        if (terrain.Celsius < 0 && Config.NaturalLandscape) climate /= 2;
        long growth = Kg(rule.RegrowthKgPerHour) * e.Level * climate / 1000;
        e.RenewableGrams = Math.Min(e.RenewableCapacity, checked(e.RenewableGrams + growth));
    }
    private long MaintenanceNeed(Enterprise e)
    {
        var type = types[e.Type];
        return e.ConditionPermille < 950 ? checked(Kg(type.MaintenanceSteelKg) * e.Level) : 0;
    }
    private void Maintain()
    {
        foreach (var e in State.Enterprises)
        {
            long need = MaintenanceNeed(e);
            if (need == 0 || e.Stock[steel] < need) continue;
            e.MaintenanceToday += LotCost(TakeStock(e.Stock, e.Lots, steel, need));
            State.Consumed[steel] += need;
            e.ConditionPermille = Math.Min(1000, e.ConditionPermille + 200);
        }
    }

    // ---------- Hourly household consumption ----------

    private void Consume()
    {
        int bufferHours = Config.Market.HouseholdBufferHours;
        foreach (var city in State.Cities)
        {
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                var need = Config.Needs[n];
                int g = needGood[n];
                long perDay = checked(city.Population * need.GramsPerCapitaDay[city.Tier]);
                if (perDay == 0) continue;
                if (IsService(g))
                {
                    long due = checked(perDay + city.ConsumeCarry[g]);
                    city.RequiredToday[g] += due / HoursPerDay;
                    city.ConsumeCarry[g] = due % HoursPerDay;
                    continue;
                }
                long total = checked(perDay + city.ConsumeCarry[g]);
                long required = total / HoursPerDay;
                city.ConsumeCarry[g] = total % HoursPerDay;
                long want = required;
                if (need.ComfortPermille > 0)
                {
                    long buffer = perDay * bufferHours / HoursPerDay;
                    want += Math.Max(0, city.Stock[g] - buffer) / HoursPerDay;
                }
                long eaten = Math.Min(want, city.Stock[g]);
                TakeStock(city.Stock, city.Lots, g, eaten);
                State.Consumed[g] = checked(State.Consumed[g] + eaten);
                city.RequiredToday[g] += required;
                city.ConsumedToday[g] += eaten;
            }
        }
    }

    // ---------- Daily processes ----------

    private void RunDaily()
    {
        Maintain();
        SettleFiscalDay();
        CloseRegions();
        AdjustPrices();
        foreach (var city in State.Cities) AdjustWages(city);
        // Labor follows today's population: growth first, then jobs (and with them the social groups).
        foreach (var city in State.Cities) GrowCity(city);
        foreach (var city in State.Cities) AllocateLabor(city);
        UpdateMarketPrices();
        PlanHouseholds();
        InvestPrivately();
        InvestInServices();
        foreach (var road in State.Roads) { road.FlowYesterday = road.FlowToday; road.FlowToday = 0; }
        State.ImportedYesterday = State.ImportedToday; State.ImportedToday = Goods();
        State.ImportSpendYesterday = State.ImportSpendToday; State.ImportSpendToday = 0;
        CloseSocietyDay();
        RecordSociety();
        CloseJournalDay();
    }

    /// <summary>Profit tax on private firms, dividends above a cash reserve, then public spending of part of state income.</summary>
    private void SettleFiscalDay()
    {
        var f = Config.Fiscal;
        foreach (var e in State.Enterprises)
        {
            var type = types[e.Type];
            long account = Ledger.EnterpriseAccount(e.Id);
            long profit = e.RevenueToday - e.CostsToday;
            long tax = 0, dividend = 0;
            if (e.Owner == Owner.Private && profit > 0)
            {
                tax = PayUpTo(account, Ledger.Treasury, profit * f.ProfitTaxPermille / 1000, MoneyReason.ProfitTax);
                State.StateIncomeToday += tax;
            }
            long dailyCost = checked((type.Workers * e.Wage * HoursPerDay +
                type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])) * HoursPerDay / type.CycleHours) * e.Level);
            if (InCity(e)) dailyCost = (long)((Int128)dailyCost * WantedWorkers(e) / Capacity(e));
            long reserve = checked(dailyCost * f.ReserveDays);
            long surplus = State.Ledger.Balance(account) - reserve;
            if (surplus > 0)
            {
                dividend = surplus;
                if (e.Owner == Owner.State)
                {
                    Pay(account, Ledger.Treasury, dividend, MoneyReason.StateProfit);
                    State.StateIncomeToday += dividend;
                }
                else
                {
                    // Capital keeps part of the profit for new projects; once its fund is full, owners spend the rest at home.
                    long fund = Math.Max(0, Credits(Config.Investors.StartCapital) - State.Ledger.Balance(Ledger.Investors));
                    long toOwners = Math.Max(dividend * f.OwnerConsumptionPermille / 1000, dividend - fund);
                    Pay(account, Ledger.CityAccount(e.CityId), toOwners, MoneyReason.OwnerIncome);
                    var ownersCity = CityById(e.CityId)!;
                    ownersCity.IncomeToday += toOwners;
                    Attribute(ownersCity, IncomeSource.Capital, toOwners);
                    Pay(account, Ledger.Investors, dividend - toOwners, MoneyReason.CapitalIncome);
                }
            }
            e.TaxYesterday = tax; e.DividendYesterday = dividend;
            e.RevenueYesterday = e.RevenueToday; e.CostsYesterday = e.CostsToday; e.ProducedYesterday = e.ProducedToday;
            e.ProductionCostYesterday = e.ProductionCostToday; e.ProductionCostToday = 0;
            e.SoldCostYesterday = e.SoldCostToday; e.SoldCostToday = 0;
            e.IdleCostYesterday = e.IdleCostToday; e.IdleCostToday = 0;
            e.MaintenanceYesterday = e.MaintenanceToday; e.MaintenanceToday = 0;
            e.WasteYesterday = e.WasteToday; e.WasteToday = 0;
            e.SpoilageCostYesterday = e.SpoilageCostToday; e.SpoilageCostToday = 0;
            if (e.Owner == Owner.Private && !e.Suspended)
            {
                // Owners carry a loss-making plant for a week, or a plant without money to buy materials; then they close it.
                e.UnfundedDays = e.OwnerCoveredToday || (e.Status == EnterpriseStatus.NoInputs && e.RevenueToday == 0) ? e.UnfundedDays + 1 : 0;
                e.OwnerCoveredToday = false;
                if (e.UnfundedDays >= 7)
                {
                    e.Suspended = true;
                    e.IdleCostToday += e.WorkCostCarry;
                    e.WorkCarry = 0; e.WorkCostCarry = 0;
                    e.Status = EnterpriseStatus.Suspended;
                    Log($"Частное предприятие «{type.Name}» приостановлено из-за нехватки денег.");
                }
            }
            e.RevenueToday = 0; e.CostsToday = 0; e.ProducedToday = 0;
        }
        // Public sector: teachers, clinics, administration are paid out of state income, by population.
        long publicSpending = Math.Min(State.Ledger.Balance(Ledger.Treasury), State.StateIncomeToday * f.PublicSpendingPermille / 1000);
        long population = State.Cities.Sum(c => c.Population);
        long spent = 0;
        if (publicSpending > 0 && population > 0)
            foreach (var city in State.Cities)
            {
                long share = (long)((Int128)publicSpending * city.Population / population);
                Pay(Ledger.Treasury, Ledger.CityAccount(city.Id), share, MoneyReason.PublicSpending);
                city.IncomeToday += share;
                Attribute(city, IncomeSource.Transfer, share);
                spent += share;
            }
        spent += PayLeaders();
        spent += PayUnemployed();
        State.StateSpendingYesterday = spent;
        State.SubsidiesYesterday = State.SubsidiesToday;
        State.SubsidiesToday = 0;
        State.StateIncomeYesterday = State.StateIncomeToday;
        State.StateIncomeToday = 0;
    }

    /// <summary>
    /// A guaranteed living minimum: where people have no work and the city's income of the day does not buy the basic basket,
    /// the treasury pays the difference to the unemployed. The basket is valued at the cost of supply, so a shortage price
    /// does not raise the benefit, which would only raise the price again. An empty treasury issues new money for it, and
    /// imports become dearer in return (see GalacticPrice).
    /// </summary>
    private long PayUnemployed()
    {
        long paid = 0;
        foreach (var city in State.Cities)
        {
            if (Unemployed(city) == 0) continue;
            long basics = 0, services = 0;
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                var need = Config.Needs[n];
                if (!need.Basic && !need.LivingMinimum) continue;
                long cost = Value(NeedPerDay(city, needGood[n]), Math.Min(city.LastPrice[needGood[n]], EntryPrice(needGood[n])));
                if (need.Basic) basics = checked(basics + cost); else services = checked(services + cost);
            }
            long due = Math.Max(0, (basics + services) * Config.Fiscal.LivingMinimumPermille / 1000 - city.IncomeToday);
            // Money is issued for the necessities only; services are supported while the treasury has something to pay with.
            long missing = Math.Max(0, basics * Config.Fiscal.LivingMinimumPermille / 1000 - city.IncomeToday) - State.Ledger.Balance(Ledger.Treasury);
            if (missing > 0)
            {
                Pay(Ledger.Galaxy, Ledger.Treasury, missing, MoneyReason.Emission);
                State.Emitted = checked(State.Emitted + missing);
            }
            long moved = PayUpTo(Ledger.Treasury, Ledger.CityAccount(city.Id), due, MoneyReason.UnemploymentBenefit);
            city.IncomeToday += moved;
            city.CategoryIncomeToday[Slot(SocialCategory.Precariat, IncomeSource.Transfer)] += moved;
            paid += moved;
        }
        return paid;
    }

    /// <summary>
    /// Inventory-and-backlog pricing: stock above target pushes the asking price down in proportion to the excess;
    /// demand the seller could not serve pushes it up in proportion to the shortfall; otherwise the price holds.
    /// Bounded below by unit cost (wages and inputs). There is no upper bound: buyers' budgets stop the rise, because
    /// unaffordable goods stay on the shelf.
    /// </summary>
    private void AdjustPrices()
    {
        var m = Config.Market;
        foreach (var e in State.Enterprises)
        {
            var type = types[e.Type];
            if (InCity(e)) { AdjustServicePrice(e); continue; }
            long batchCost = checked(type.Workers * e.Wage * type.CycleHours + type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])));
            foreach (var output in type.Outputs)
            {
                int g = Config.GoodIndex(output.Good);
                long target = Math.Max(1, Kg(output.Kg) * e.Level * m.TargetStockHours / type.CycleHours);
                long gap = e.Stock[g] > target ? Math.Max(-target, target - e.Stock[g]) : Math.Min(target, e.UnmetToday[g]);
                long price = e.Price[g];
                long step = (long)((Int128)price * m.PriceStepPermille * gap / ((Int128)1000 * target));
                if (step == 0 && gap != 0) step = Math.Sign(gap);
                long unitCost = batchCost / Math.Max(1, output.Kg);
                long floor = Math.Max(1, unitCost * m.FloorPermilleOfCost / 1000);
                // Only real sales reveal that buyers accept a higher price; an empty shelf is quoted at the cost of supply.
                e.Price[g] = gap > 0 && e.Stock[g] == 0 && e.RevenueYesterday == 0
                    ? Math.Max(floor, Toward(price, EntryPrice(g), m.PriceStepPermille)) : Math.Max(price + step, floor);
                e.UnmetYesterday[g] = e.UnmetToday[g];
                e.UnmetToday[g] = 0;
            }
        }
    }

    /// <summary>Wages rise where jobs stay unfilled and labor is exhausted, and slip where unemployment is high.</summary>
    private void AdjustWages(City city)
    {
        var m = Config.Market;
        long unemployed = Unemployed(city), available = city.LaborForce - city.Leaders - city.Owners;
        // People in services move to production when it calls, so they are not a shortage yet.
        bool scarce = Recruitable(city) == 0;
        bool slack = available > 0 && unemployed * 1000 > available * 100;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id))
        {
            // Service firms pay the going wage; competing for people with wages would only feed prices, as wages are their whole cost.
            if (InCity(e)) { e.Wage = CityWage(city); continue; }
            if (e.Suspended || e.Status is EnterpriseStatus.Overstocked or EnterpriseStatus.Depleted) continue;
            long required = WantedWorkers(e);
            if (e.Workers < required && scarce) e.Wage += Math.Max(1, e.Wage * m.WageStepPermille / 1000);
            else if (slack && e.Workers == required) e.Wage = Math.Max(m.MinWagePerHour, e.Wage - Math.Max(1, e.Wage * m.WageStepPermille / 2000));
        }
    }

    private bool Starved(Enterprise e) => types[e.Type].Inputs.Any(i => e.Stock[Config.GoodIndex(i.Good)] < Kg(i.Kg));

    /// <summary>An enterprise sitting on days of unsold output lays its staff off until stock runs down.</summary>
    /// Once idle it waits until stock falls to half that level, so it does not flicker on and off.
    private bool Overstocked(Enterprise e)
    {
        long hours = e.Status == EnterpriseStatus.Overstocked ? Config.Market.IdleStockHours / 2 : Config.Market.IdleStockHours;
        foreach (var output in types[e.Type].Outputs)
            if (e.Stock[Config.GoodIndex(output.Good)] >= Math.Max(1, Kg(output.Kg) * e.Level * hours / types[e.Type].CycleHours)) return true;
        return false;
    }

    /// <summary>
    /// The leadership and private owners come out of the working-age population first; the rest go to the best-paying
    /// jobs in production (ties by age of the enterprise), and services hire those who are left. Stable and recent workers follow the change in employment.
    /// </summary>
    private void AllocateLabor(City city)
    {
        city.LaborForce = city.Population * Config.City.LaborSharePermille / 1000;
        city.Leaders = Math.Min(DesiredLeaders(city), city.LaborForce);
        city.Owners = Math.Min(DesiredOwners(city), city.LaborForce - city.Leaders);
        var priority = RegionOf(city).Priority;
        long available = city.LaborForce - city.Leaders - city.Owners, left = available;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id && !InCity(x)).OrderByDescending(x => Favored(x,priority)).ThenByDescending(x => x.Wage).ThenBy(x => x.Id))
        {
            bool depleted = e.Cell is int cell && Reserve(cell) == 0, overstocked = !depleted && Overstocked(e);
            // Without materials for a single batch people are not kept waiting on wages; deliveries go on and work resumes with them.
            bool starved = Starved(e);
            e.Workers = depleted || overstocked || starved || e.Suspended ? 0 : Math.Min(Capacity(e), left);
            // Marked at once, so the next checks wait for stock to fall to half the idle level instead of rehiring the next day.
            if (overstocked) e.Status = EnterpriseStatus.Overstocked;
            else if (starved && !e.Suspended) e.Status = EnterpriseStatus.NoInputs;
            left -= e.Workers;
        }
        left -= ShareServiceStaff(city, left);
        SetEmployment(city, available - left);
        societyMeasure = null;
    }

    private void GrowCity(City city)
    {
        var rules = Config.City;
        long weighted = 0, weights = 0;
        int serviceNeeds = Math.Max(1, needGood.Count(IsService));
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            int g = needGood[n];
            long required = city.RequiredToday[g];
            if (required == 0) continue;
            int cap = Config.Needs[n].ComfortPermille > 0 ? 1500 : 1000;
            long satisfaction = Math.Min(cap, city.ConsumedToday[g] * 1000 / required);
            // All services together count as one comfort.
            int weight = IsService(g) ? 1 : (Config.Needs[n].Basic ? 2 : 1) * serviceNeeds;
            weighted += satisfaction * weight; weights += weight;
        }
        city.WellbeingPermille = weights == 0 ? 1000 : (int)(weighted / weights);
        int w = city.WellbeingPermille, threshold = rules.GrowthThresholdPermille;
        long bp = w >= threshold
            ? Math.Min(rules.MaxGrowthBpPerDay, (long)rules.MaxGrowthBpPerDay * (w - threshold) / (1000 - threshold))
            : -(long)rules.MaxDeclineBpPerDay * (threshold - w) / threshold;
        long delta = checked(city.Population * bp + city.GrowthCarry);
        long change = delta / 10_000;
        city.GrowthCarry = delta % 10_000;
        city.Population = Math.Max(0, city.Population + change);
        if (city.Tier + 1 < Config.Tiers.Length)
        {
            var next = Config.Tiers[city.Tier + 1];
            if (city.Population >= next.MinPopulation && w >= next.MinWellbeingPermille)
            {
                city.Tier++;
                Log($"«{city.Name}» вырос до уровня «{next.Name}»: у жителей появились новые потребности.");
            }
        }
        // A shrinking town returns to simpler needs; the gap below the threshold keeps it from flickering between levels.
        if (city.Tier > 0 && city.Population < Config.Tiers[city.Tier].MinPopulation * 8 / 10)
        {
            city.Tier--;
            Log($"«{city.Name}» сократился до уровня «{Config.Tiers[city.Tier].Name}».");
        }
        (city.RequiredYesterday, city.RequiredToday) = (city.RequiredToday, Goods());
        (city.ConsumedYesterday, city.ConsumedToday) = (city.ConsumedToday, Goods());
        city.IncomeYesterday = city.IncomeToday; city.IncomeToday = 0;
        CloseCityIncome(city);
        city.SpentYesterday = city.SpentToday; city.SpentToday = 0;
    }

    private void PlanHouseholds()
    {
        foreach (var city in State.Cities) PlanCity(city);
    }

    /// <summary>
    /// Linear expenditure system (Stone–Geary): households first budget the subsistence quantities of every active
    /// need, then refill a small buffer, then split what is left of the day's budget over comfort goods by fixed shares.
    /// </summary>
    private void PlanCity(City city)
    {
        var m = Config.Market;
        long cash = State.Ledger.Balance(Ledger.CityAccount(city.Id));
        long budget = Math.Min(cash, city.IncomeYesterday + cash / 10);
        city.BudgetToday = budget;
        long left = budget;
        Array.Clear(city.Planned);
        // First what is used up today: necessities, the rest of the living minimum, everything else; only then reserves. Money must not wait for a reserve
        // of a scarce good while other goods stay on the shelves.
        bool Afford(int rank, bool reserve)
        {
            var want = new long[goodCount];
            long cost = 0;
            for (int n = 0; n < Config.Needs.Length; n++)
            {
                if ((Config.Needs[n].Basic ? 0 : Config.Needs[n].LivingMinimum ? 1 : 2) != rank) continue;
                int g = needGood[n];
                long perDay = NeedPerDay(city, g), have = city.Stock[g] + city.InTransit[g];
                // A day and a quarter: the last hours of today's stock must last until tomorrow's purchases arrive.
                long today = IsService(g) ? perDay : Math.Max(0, perDay * 5 / 4 - have);
                // Services cannot be bought ahead.
                want[g] = reserve && IsService(g) ? 0 : reserve ? Math.Max(0, perDay + perDay * m.HouseholdBufferHours / HoursPerDay - have - today) : today;
                cost = checked(cost + Value(want[g], city.LastPrice[g]));
            }
            for (int g = 0; g < goodCount; g++) city.Planned[g] += cost <= left ? want[g] : (long)((Int128)want[g] * left / cost);
            left = Math.Max(0, left - cost);
            return left > 0;
        }
        if (!Afford(0, false) || !Afford(1, false) || !Afford(2, false) || !Afford(0, true) || !Afford(1, true) || !Afford(2, true)) return;
        long supernumerary = left;
        int shares = 0;
        for (int n = 0; n < Config.Needs.Length; n++)
            if (Config.Needs[n].ComfortPermille > 0 && Config.Needs[n].GramsPerCapitaDay[city.Tier] > 0) shares += Config.Needs[n].ComfortPermille;
        if (supernumerary == 0 || shares == 0) return;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            var need = Config.Needs[n];
            if (need.ComfortPermille == 0 || need.GramsPerCapitaDay[city.Tier] == 0) continue;
            int g = needGood[n];
            long money = supernumerary * need.ComfortPermille / shares;
            city.Planned[g] += (long)((Int128)money * 1000 / Math.Max(1, city.LastPrice[g]));
        }
    }
}
