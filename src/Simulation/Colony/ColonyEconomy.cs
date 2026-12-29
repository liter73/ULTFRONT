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
        var output = State.Cities.ToDictionary(c => c.Id, Productivity);
        foreach (var e in State.Enterprises)
        {
            var type = types[e.Type];
            Regrow(e, type);
            if (e.Suspended) { e.Status = e.Closing ? EnterpriseStatus.Closing : EnterpriseStatus.Suspended; continue; }
            var city = CityById(e.CityId)!;
            if (OnStrike(city, type)) { e.Status = EnterpriseStatus.Strike; continue; }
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
            if (e.Type is "oil-well" or "refinery") State.Oil.Wages += paid;
            long tax = paid * PolicyValue(PolicyKind.IncomeTax) / 1000;
            Pay(account, Ledger.CityAccount(city.Id), paid - tax, MoneyReason.Wages);
            Pay(account, Ledger.Treasury, tax, MoneyReason.IncomeTax);
            city.IncomeToday += paid - tax;
            Attribute(city, IncomeSource.Labor, paid - tax);
            State.StateIncomeToday += tax;
            e.CostsToday += paid;
            long effective = bill == 0 ? 0 : (long)((Int128)e.Workers * paid / bill);
            effective = effective * output[city.Id] / 1000;
            if (e.ConditionPermille < 950) effective = effective * e.ConditionPermille / 1000;
            if (InCity(e) && HasSituation(SituationKind.Riot, city.Id)) effective = 0;
            if (InCity(e)) { OfferService(e, type, effective, paid, bill); continue; }
            e.WorkCarry = checked(e.WorkCarry + effective);
            e.WorkCostCarry = checked(e.WorkCostCarry + paid);
            var status = e.Workers == 0 ? IdleReason(e) :
                paid < bill ? EnterpriseStatus.NoCash : EnterpriseStatus.Working;
            long work = checked(type.Workers * type.CycleHours);
            if (e.ConditionPermille < 100) status = EnterpriseStatus.Maintenance;
            else for (int batch = 0; batch < 2 * e.Level && e.WorkCarry >= work; batch++)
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
            if (g == Fuel && e.Type == "refinery")
            {
                long oil = used.Where(l => l.GoodId == "oil").Sum(l => l.Grams);
                long domestic = used.Where(l => l.GoodId == "oil" && l.OriginId != 0).Sum(l => l.Grams);
                long local = oil == 0 ? 0 : (long)((Int128)grams * domestic / oil);
                lot = lot with { DomesticFuel = local };
                State.Oil.Refined += local;
                State.Oil.TotalFuel += grams;
            }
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

    // ---------- Daily processes ----------

    private void RunDaily()
    {
        Maintain();
        RememberSales();
        SettleFiscalDay();
        CloseRegions();
        AdjustPrices();
        foreach (var city in State.Cities) AdjustWages(city);
        // Labor follows today's population: growth first, then jobs (and with them the social groups).
        foreach (var city in State.Cities) GrowCity(city);
        MoveBetweenCities();
        RunSituations();
        foreach (var city in State.Cities) AllocateLabor(city);
        UpdateMarketPrices();
        PlanHouseholds();
        InvestStateProfits();
        InvestPrivately();
        InvestInServices();
        InvestInHousing();
        foreach (var road in State.Roads) { road.FlowYesterday = road.FlowToday; road.FlowToday = 0; }
        State.ImportedYesterday = State.ImportedToday; State.ImportedToday = Goods();
        State.ImportSpendYesterday = State.ImportSpendToday; State.ImportSpendToday = 0;
        CloseSocietyDay();
        RecordSociety();
        CloseJournalDay();
    }

    /// <summary>Wages and materials for the days an enterprise keeps in its till.</summary>
    private long CashReserve(Enterprise e)
    {
        var type = types[e.Type];
        long perDay = checked((type.Workers * e.Wage * HoursPerDay +
            type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])) * HoursPerDay / type.CycleHours) * e.Level);
        if (InCity(e)) perDay = (long)((Int128)perDay * WantedWorkers(e) / Capacity(e));
        return checked(perDay * Config.Fiscal.ReserveDays);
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
                tax = PayUpTo(account, Ledger.Treasury, profit * PolicyValue(PolicyKind.ProfitTax) / 1000, MoneyReason.ProfitTax);
                State.StateIncomeToday += tax;
            }
            long reserve = e.Closing ? 0 : checked(CashReserve(e) + GrowthFund(e));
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
                    // Capital keeps part of the profit for new projects; what they do not need, owners spend at home.
                    long toOwners = Math.Max(dividend * f.OwnerConsumptionPermille / 1000, dividend - CapitalLacking());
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
        foreach (var city in State.Cities) CollectRent(city);
        long corrupted = PayCorruption();
        // The social budget is a share of state income: first the wages of teachers, medics and police, the rest goes to residents by number.
        long budget = State.StateIncomeToday * PolicyValue(PolicyKind.SocialSpending) / 1000, staff = PayPublicStaff();
        long publicSpending = Math.Clamp(budget - staff, 0, State.Ledger.Balance(Ledger.Treasury));
        long population = State.Cities.Sum(c => c.Population);
        long spent = staff + corrupted;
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
    /// A guaranteed living minimum: where the families without a lasting job earned less today than the basic basket costs,
    /// the treasury pays the difference, at the share the benefits law sets. A job without pay feeds nobody either: families that
    /// work get help with necessities once both their pay and their savings fall short. An empty treasury issues new money for
    /// the necessities, and imports become dearer in return (see GalacticPrice).
    /// </summary>
    private long PayUnemployed()
    {
        long paid = 0;
        (FamilyGroup, SocialCategory)[] helped = [(FamilyGroup.Poor, SocialCategory.Precariat), (FamilyGroup.Working, SocialCategory.Proletariat)];
        foreach (var (city, group, category) in State.Cities.SelectMany(c => helped.Select(h => (c, h.Item1, h.Item2))))
        {
            var family = city.Families[(int)group];
            if (family.People == 0) continue;
            bool jobless = group == FamilyGroup.Poor && Unemployed(city) > 0;
            var (basics, services) = LivingBasket(city, family.People);
            int share = PolicyValue(PolicyKind.Benefits);
            long own = family.IncomeToday + (jobless ? 0 : family.Cash);
            long due = Math.Max(0, (jobless ? basics + services : basics) * share / 1000 - own);
            // Money is issued for the necessities only; services are supported while the treasury has something to pay with.
            long missing = Math.Max(0, basics * Math.Min(1000, share) / 1000 - own) - State.Ledger.Balance(Ledger.Treasury);
            if (missing > 0)
            {
                Pay(Ledger.Galaxy, Ledger.Treasury, missing, MoneyReason.Emission);
                State.Emitted = checked(State.Emitted + missing);
            }
            long moved = PayUpTo(Ledger.Treasury, Ledger.CityAccount(city.Id), due, MoneyReason.UnemploymentBenefit);
            var by = new long[CategoryCount];
            by[(int)category] = moved;
            Receive(city, IncomeSource.Transfer, by);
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
            if (e.Closing) { MarkDown(e); continue; }
            long batchCost = checked(type.Workers * e.Wage * type.CycleHours * 1000 / Productivity(CityById(e.CityId)!) + type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])));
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
        foreach (var site in State.Projects.Where(p => p.SaleEnds > 0)) site.SalePrice = MarkedDown(site.SalePrice);
    }

    /// <summary>Wages rise where jobs stay unfilled and labor is exhausted, and slip where unemployment is high.</summary>
    private void AdjustWages(City city)
    {
        var m = Config.Market;
        long unemployed = Unemployed(city), available = city.LaborForce - city.Leaders - city.Owners - PublicStaff(city), legal = LegalWage(city);
        // People in services move to production when it calls, so they are not a shortage yet.
        bool scarce = Recruitable(city) == 0;
        bool slack = available > 0 && unemployed * 1000 > available * 100;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id))
        {
            // Service firms pay the going wage; competing for people with wages would only feed prices, as wages are their whole cost.
            if (InCity(e)) { e.Wage = Math.Max(legal, CityWage(city)); continue; }
            if (e.Suspended || e.Status is EnterpriseStatus.Overstocked or EnterpriseStatus.Depleted) continue;
            long required = WantedWorkers(e);
            if (e.Workers < required && scarce) e.Wage += Math.Max(1, e.Wage * m.WageStepPermille / 1000);
            else if (slack && e.Workers == required) e.Wage = Math.Max(m.MinWagePerHour, e.Wage - Math.Max(1, e.Wage * m.WageStepPermille / 2000));
            e.Wage = Math.Max(e.Wage, legal);
        }
    }

    private EnterpriseStatus IdleReason(Enterprise e) => StaffForSales(e) == 0 ? EnterpriseStatus.Overstocked :
        Starved(e) ? EnterpriseStatus.NoInputs : PlannedStaff(e) == 0 ? EnterpriseStatus.NoCash : EnterpriseStatus.NoWorkers;

    private bool Starved(Enterprise e) => types[e.Type].Inputs.Any(i => e.Stock[Config.GoodIndex(i.Good)] < Kg(i.Kg));

    /// <summary>
    /// Staff for the usual sales, plus what brings stock back to its target in a few days (production smoothing: Holt, Modigliani,
    /// Muth and Simon, 1960). Orders already placed and not yet filled count as sales to make now.
    /// </summary>
    private long StaffForSales(Enterprise e)
    {
        var type = types[e.Type];
        var m = Config.Market;
        long capacity = Capacity(e), productivity = Productivity(CityById(e.CityId)!), staff = 0;
        foreach (var output in type.Outputs)
        {
            int g = Config.GoodIndex(output.Good);
            long hourly = HourlyOutput(e, g), perDay = Math.Max(1, (long)((Int128)hourly * HoursPerDay * productivity / 1000));
            long make = checked(e.UsualSales[g] + e.UnmetYesterday[g] + e.Orders[g] + (hourly * m.TargetStockHours - e.Stock[g]) / m.StockCorrectionDays);
            if (make > 0) staff = Math.Max(staff, make >= perDay ? capacity : (long)(((Int128)capacity * make + perDay - 1) / perDay));
        }
        return staff;
    }

    /// <summary>Staff for the sales, but no more people than the enterprise and its owner can pay for a day.</summary>
    private long PlannedStaff(Enterprise e)
    {
        long staff = StaffForSales(e);
        if (staff == 0) return 0;
        long money = checked(State.Ledger.Balance(Ledger.EnterpriseAccount(e.Id)) + Math.Max(e.RevenueYesterday, e.RevenueToday) +
            (e.Owner == Owner.State ? State.Ledger.Balance(Ledger.Treasury) + State.StateIncomeYesterday : State.Ledger.Balance(Ledger.Investors)));
        return Math.Min(staff, money / (e.Wage * HoursPerDay));
    }

    /// <summary>Sets the usual sales to what this share of full staff makes in a day.</summary>
    private void ExpectSales(Enterprise e, long part, long whole)
    {
        foreach (var output in types[e.Type].Outputs)
        {
            int g = Config.GoodIndex(output.Good);
            e.UsualSales[g] = (long)((Int128)HourlyOutput(e, g) * HoursPerDay * part / whole);
        }
    }

    /// <summary>Closes the day's sales and mixes them into the usual ones.</summary>
    private void RememberSales()
    {
        int days = Config.Market.SalesMemoryDays;
        foreach (var e in State.Enterprises)
            for (int g = 0; g < goodCount; g++)
            {
                e.UsualSales[g] = (e.UsualSales[g] * (days - 1) + e.SoldToday[g]) / days;
                e.SoldToday[g] = 0;
            }
    }

    /// <summary>
    /// The leadership and private owners come out of the working-age population first; the rest go to the best-paying
    /// jobs in production (ties by age of the enterprise), and services hire those who are left. Stable and recent workers follow the change in employment.
    /// </summary>
    private void AllocateLabor(City city)
    {
        city.LaborForce = Adults(city);
        city.Leaders = Math.Min(DesiredLeaders(city), city.LaborForce);
        city.Owners = Math.Min(DesiredOwners(city), city.LaborForce - city.Leaders);
        HirePublicStaff(city);
        var priority = RegionOf(city).Priority;
        long available = city.LaborForce - city.Leaders - city.Owners - PublicStaff(city), left = available;
        var fleet = city.Id == Capital.Id ? State.Fleet : null;
        city.Hub.Drivers = (int)Math.Min(city.Hub.Trucks, left);
        left -= city.Hub.Drivers;
        long onDuty = Math.Min(left, fleet?.Trips.Count ?? 0);
        left -= onDuty;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id && !InCity(x)).OrderByDescending(x => Favored(x,priority)).ThenByDescending(x => x.Wage).ThenBy(x => x.Id))
        {
            bool depleted = e.Cell is int cell && Reserve(cell) == 0, overstocked = !depleted && StaffForSales(e) == 0;
            // Without materials for a single batch people are not kept waiting on wages; deliveries go on and work resumes with them.
            bool starved = Starved(e);
            e.Workers = depleted || overstocked || starved || e.Suspended ? 0 : Math.Min(PlannedStaff(e), left);
            if (overstocked) e.Status = EnterpriseStatus.Overstocked;
            else if (starved && !e.Suspended) e.Status = EnterpriseStatus.NoInputs;
            left -= e.Workers;
        }
        if (fleet != null)
        {
            fleet.Drivers = (int)Math.Min(left + onDuty, fleet.Trucks);
            left -= fleet.Drivers - onDuty;
        }
        left -= ShareServiceStaff(city, left);
        SetEmployment(city, available - left);
        Regroup(city);
        societyMeasure = null;
    }

    private void GrowCity(City city)
    {
        MeasureLiving(city);
        LiveOneDay(city);
        Migrate(city);
        RunPublicServices(city);
        UpdateMoods(city);
        int w = city.WellbeingPermille;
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
}
