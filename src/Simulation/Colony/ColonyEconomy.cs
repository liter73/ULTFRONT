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
            var city = CityById(e.CityId)!;
            long account = Ledger.EnterpriseAccount(e.Id);
            long bill = checked(e.Workers * e.Wage);
            // An owner keeps its enterprise solvent: a payroll the till cannot meet is topped up from the owner's funds.
            long shortOfPay = bill - State.Ledger.Balance(account);
            if (shortOfPay > 0)
            {
                long owner = e.Owner == Owner.State ? Ledger.Treasury : Ledger.Investors;
                long covered = PayUpTo(owner, account, shortOfPay, e.Owner == Owner.State ? MoneyReason.Subsidy : MoneyReason.CapitalInjection);
                if (e.Owner == Owner.State) State.SubsidiesToday += covered;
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
            e.WorkCarry = checked(e.WorkCarry + effective);
            var status = e.Workers == 0 ? (Overstocked(e) ? EnterpriseStatus.Overstocked : EnterpriseStatus.NoWorkers) : paid < bill ? EnterpriseStatus.NoCash : EnterpriseStatus.Working;
            while (e.WorkCarry >= type.Workers)
            {
                var blocked = TryBatch(e, type);
                if (blocked is not null) { status = blocked.Value; e.WorkCarry = Math.Min(e.WorkCarry, type.Workers); break; }
                e.WorkCarry -= type.Workers;
            }
            e.Status = status;
        }
    }

    /// <summary>One full-staff hour of work: inputs in, outputs out. Returns why it could not run, or null.</summary>
    private EnterpriseStatus? TryBatch(Enterprise e, EnterpriseType type)
    {
        int maxHours = Config.Market.MaxStockHours;
        foreach (var output in type.Outputs)
            if (e.Stock[Config.GoodIndex(output.Good)] + Kg(output.Kg) > Kg(output.Kg) * e.Level * maxHours) return EnterpriseStatus.StorageFull;
        foreach (var input in type.Inputs)
            if (e.Stock[Config.GoodIndex(input.Good)] < Kg(input.Kg)) return EnterpriseStatus.NoInputs;
        PlotRef? plot = e.Cell is int cell ? plots[cell] : null;
        if (plot is { } p0 && p0.Basin.RemainingGrams[p0.Index] == 0) return EnterpriseStatus.Depleted;
        foreach (var input in type.Inputs)
        {
            int g = Config.GoodIndex(input.Good);
            e.Stock[g] -= Kg(input.Kg);
            State.Consumed[g] = checked(State.Consumed[g] + Kg(input.Kg));
        }
        foreach (var output in type.Outputs)
        {
            int g = Config.GoodIndex(output.Good);
            long grams = Kg(output.Kg);
            if (plot is { } p)
            {
                grams = Math.Min(grams, p.Basin.RemainingGrams[p.Index]);
                p.Basin.RemainingGrams[p.Index] -= grams;
                if (p.Basin.RemainingGrams[p.Index] == 0) Log($"Участок исчерпан: {types[e.Type].Name} встаёт ({Config.Goods[p.Basin.Good].Name}).");
            }
            e.Stock[g] = checked(e.Stock[g] + grams);
            e.ProducedToday = checked(e.ProducedToday + grams);
            State.Produced[g] = checked(State.Produced[g] + grams);
        }
        return null;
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
                city.Stock[g] -= eaten;
                State.Consumed[g] = checked(State.Consumed[g] + eaten);
                city.RequiredToday[g] += required;
                city.ConsumedToday[g] += eaten;
            }
        }
    }

    // ---------- Daily processes ----------

    private void RunDaily()
    {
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
                type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])) * HoursPerDay) * e.Level);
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
                    long toOwners = dividend * f.OwnerConsumptionPermille / 1000;
                    Pay(account, Ledger.CityAccount(e.CityId), toOwners, MoneyReason.OwnerIncome);
                    var ownersCity = CityById(e.CityId)!;
                    ownersCity.IncomeToday += toOwners;
                    Attribute(ownersCity, IncomeSource.Capital, toOwners);
                    Pay(account, Ledger.Investors, dividend - toOwners, MoneyReason.CapitalIncome);
                }
            }
            e.TaxYesterday = tax; e.DividendYesterday = dividend;
            e.RevenueYesterday = e.RevenueToday; e.CostsYesterday = e.CostsToday; e.ProducedYesterday = e.ProducedToday;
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
        State.StateSpendingYesterday = spent;
        State.SubsidiesYesterday = State.SubsidiesToday;
        State.SubsidiesToday = 0;
        State.StateIncomeYesterday = State.StateIncomeToday;
        State.StateIncomeToday = 0;
    }

    /// <summary>
    /// Inventory-and-backlog pricing: stock above target pushes the asking price down in proportion to the excess;
    /// demand the seller could not serve pushes it up in proportion to the shortfall; otherwise the price holds.
    /// Bounded below by unit cost (wages and inputs) and above by a multiple of the base price.
    /// </summary>
    private void AdjustPrices()
    {
        var m = Config.Market;
        foreach (var e in State.Enterprises)
        {
            var type = types[e.Type];
            long batchCost = checked(type.Workers * e.Wage + type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)])));
            foreach (var output in type.Outputs)
            {
                int g = Config.GoodIndex(output.Good);
                long target = Kg(output.Kg) * e.Level * m.TargetStockHours;
                long gap = e.Stock[g] > target ? Math.Max(-target, target - e.Stock[g]) : Math.Min(target, e.UnmetToday[g]);
                long price = e.Price[g];
                long step = (long)((Int128)price * m.PriceStepPermille * gap / ((Int128)1000 * target));
                if (step == 0 && gap != 0) step = Math.Sign(gap);
                long unitCost = batchCost / Math.Max(1, output.Kg);
                long floor = Math.Max(1, unitCost * m.FloorPermilleOfCost / 1000);
                long ceiling = Config.Goods[g].BasePrice * m.CeilingMultipleOfBase;
                e.Price[g] = Math.Clamp(price + step, Math.Min(floor, ceiling), ceiling);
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
        bool slack = available > 0 && unemployed * 1000 > available * 100;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id))
        {
            if (e.Status is EnterpriseStatus.Overstocked or EnterpriseStatus.Depleted) continue; // Idle by choice, not short of hands.
            long required = Capacity(e);
            if (e.Workers < required && unemployed == 0) e.Wage += Math.Max(1, e.Wage * m.WageStepPermille / 1000);
            else if (slack && e.Workers == required) e.Wage = Math.Max(m.MinWagePerHour, e.Wage - Math.Max(1, e.Wage * m.WageStepPermille / 2000));
        }
    }

    /// <summary>An enterprise sitting on days of unsold output lays its staff off until stock runs down.</summary>
    /// Once idle it waits until stock falls to half that level, so it does not flicker on and off.
    private bool Overstocked(Enterprise e)
    {
        long hours = e.Status == EnterpriseStatus.Overstocked ? Config.Market.IdleStockHours / 2 : Config.Market.IdleStockHours;
        foreach (var output in types[e.Type].Outputs)
            if (e.Stock[Config.GoodIndex(output.Good)] >= Kg(output.Kg) * e.Level * hours) return true;
        return false;
    }

    /// <summary>
    /// The leadership and private owners come out of the working-age population first; the rest go to the best-paying
    /// jobs (ties by age of the enterprise). Stable and recent workers follow the change in employment.
    /// </summary>
    private void AllocateLabor(City city)
    {
        city.LaborForce = city.Population * Config.City.LaborSharePermille / 1000;
        city.Leaders = Math.Min(DesiredLeaders(city), city.LaborForce);
        city.Owners = Math.Min(DesiredOwners(city), city.LaborForce - city.Leaders);
        var priority = RegionOf(city).Priority;
        long available = city.LaborForce - city.Leaders - city.Owners, left = available;
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id).OrderByDescending(x => Favored(x,priority)).ThenByDescending(x => x.Wage).ThenBy(x => x.Id))
        {
            bool depleted = e.Cell is int cell && Reserve(cell) == 0, overstocked = !depleted && Overstocked(e);
            e.Workers = depleted || overstocked ? 0 : Math.Min(Capacity(e), left);
            // Marked at once, so the next checks wait for stock to fall to half the idle level instead of rehiring the next day.
            if (overstocked) e.Status = EnterpriseStatus.Overstocked;
            left -= e.Workers;
        }
        SetEmployment(city, available - left);
        societyMeasure = null;
    }

    private void GrowCity(City city)
    {
        var rules = Config.City;
        long weighted = 0, weights = 0;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            int g = needGood[n];
            long required = city.RequiredToday[g];
            if (required == 0) continue;
            int cap = Config.Needs[n].ComfortPermille > 0 ? 1500 : 1000;
            long satisfaction = Math.Min(cap, city.ConsumedToday[g] * 1000 / required);
            int weight = Config.Needs[n].Basic ? 2 : 1;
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
        (city.RequiredYesterday, city.RequiredToday) = (city.RequiredToday, Goods());
        (city.ConsumedYesterday, city.ConsumedToday) = (city.ConsumedToday, Goods());
        city.IncomeYesterday = city.IncomeToday; city.IncomeToday = 0;
        CloseCityIncome(city);
        city.SpentYesterday = city.SpentToday; city.SpentToday = 0;
    }

    private void UpdateMarketPrices()
    {
        for (int g = 0; g < goodCount; g++)
        {
            if (State.TradedToday[g] > 0) State.MarketPrice[g] = Math.Max(1, (long)((Int128)State.TradedValueToday[g] * 1000 / State.TradedToday[g]));
            State.TradedYesterday[g] = State.TradedToday[g];
            State.TradedToday[g] = 0; State.TradedValueToday[g] = 0;
        }
    }

    private void PlanHouseholds()
    {
        foreach (var city in State.Cities) PlanCity(city);
    }

    /// <summary>
    /// Linear expenditure system (Stone–Geary): households first budget the subsistence quantities of every active
    /// need (plus refilling a small buffer), then split what is left of the day's budget over comfort goods by fixed shares.
    /// </summary>
    private void PlanCity(City city)
    {
        var m = Config.Market;
        long cash = State.Ledger.Balance(Ledger.CityAccount(city.Id));
        long budget = Math.Min(cash, city.IncomeYesterday + cash / 10);
        city.BudgetToday = budget;
        var basic = new long[goodCount];
        var other = new long[goodCount];
        long basicCost = 0, otherCost = 0;
        for (int n = 0; n < Config.Needs.Length; n++)
        {
            int g = needGood[n];
            long perDay = checked(city.Population * Config.Needs[n].GramsPerCapitaDay[city.Tier]);
            if (perDay == 0) continue;
            long want = Math.Max(0, perDay + perDay * m.HouseholdBufferHours / HoursPerDay - city.Stock[g] - city.InTransit[g]);
            long cost = Value(want, city.LastPrice[g]);
            if (Config.Needs[n].Basic) { basic[g] = want; basicCost += cost; } else { other[g] = want; otherCost += cost; }
        }
        Array.Clear(city.Planned);
        if (budget <= basicCost)
        {
            for (int g = 0; g < goodCount; g++) city.Planned[g] = basicCost == 0 ? 0 : (long)((Int128)basic[g] * budget / basicCost);
            return;
        }
        long afterBasic = budget - basicCost;
        for (int g = 0; g < goodCount; g++)
            city.Planned[g] = basic[g] + (otherCost <= afterBasic ? other[g] : (long)((Int128)other[g] * afterBasic / otherCost));
        long supernumerary = Math.Max(0, afterBasic - otherCost);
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
