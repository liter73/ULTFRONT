using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Services: work sold directly to the residents of one city. A service is measured in worker-hours (stored in thousandths,
/// like grams of a good) and exists only while it is being done: it is never stocked, shipped or imported, and hours nobody
/// buys are lost. Private capital opens firms where residents have money for more service than the city offers; firms hire
/// for the demand they see, not for all their places.
/// </summary>
public sealed partial class ColonyWorld
{
    private bool IsService(int good) => Config.Goods[good].Kind == GoodKind.Service;
    private bool InCity(Enterprise e) => types[e.Type].Site == EnterpriseSite.InCity;
    private int ServiceOf(EnterpriseType type) => Config.GoodIndex(type.Outputs[0].Good);

    /// <summary>People a new production enterprise could hire: those without work and those who would leave services for it.</summary>
    private long Recruitable(City city) =>
        Unemployed(city) + State.Enterprises.Where(e => e.CityId == city.Id && InCity(e)).Sum(e => e.Workers);

    /// <summary>What one employee can serve in a day.</summary>
    private static long ServicePerWorkerDay(EnterpriseType type) => Kg(type.Outputs[0].Kg) * HoursPerDay / type.Workers;

    /// <summary>Workers an enterprise wants now: in services as many as yesterday's customers need, in production see <see cref="PlannedStaff"/>.</summary>
    private long WantedWorkers(Enterprise e)
    {
        if (!InCity(e)) return PlannedStaff(e);
        var type = types[e.Type];
        long perDay = ServicePerWorkerDay(type);
        long needed = (e.ProducedYesterday + e.UnmetYesterday[ServiceOf(type)] + perDay - 1) / perDay;
        // A quarter of one level keeps the doors open, so a new firm can find its first customers.
        return Math.Clamp(needed, Math.Max(1, type.Workers / 4), Capacity(e));
    }

    /// <summary>People left over by production are shared among the city's services in proportion to the staff each wants.</summary>
    private long ShareServiceStaff(City city, long people)
    {
        long hired = 0, wanted = 0;
        var firms = new List<Enterprise>();
        foreach (var e in State.Enterprises.Where(x => x.CityId == city.Id && InCity(x)))
        {
            e.Workers = 0;
            if (e.Suspended) continue;
            if (Starved(e)) { e.Status = EnterpriseStatus.NoInputs; continue; }
            firms.Add(e);
            wanted += WantedWorkers(e);
        }
        long available = Math.Min(people, wanted);
        foreach (var e in firms)
        {
            long wants = WantedWorkers(e);
            e.Workers = (long)((Int128)wants * available / wanted);
            hired += e.Workers;
        }
        return hired;
    }

    /// <summary>This hour's paid staff and materials set how much service can be sold; the previous hour's unsold time is lost.</summary>
    private void OfferService(Enterprise e, EnterpriseType type, long effective, long paid, long bill)
    {
        e.IdleCostToday += e.WorkCostCarry;
        long offer = (long)((Int128)effective * Kg(type.Outputs[0].Kg) / type.Workers);
        foreach (var input in type.Inputs)
            offer = Math.Min(offer, (long)((Int128)e.Stock[Config.GoodIndex(input.Good)] * type.Outputs[0].Kg / input.Kg));
        e.WorkCarry = offer;
        e.WorkCostCarry = paid;
        e.Status = e.Workers == 0 ? (Starved(e) ? EnterpriseStatus.NoInputs : EnterpriseStatus.NoWorkers) :
            paid < bill ? EnterpriseStatus.NoCash : offer == 0 ? EnterpriseStatus.NoInputs : EnterpriseStatus.Working;
    }

    /// <summary>Residents buy the planned services from the cheapest firm of their own city that still has free staff.</summary>
    private void SellServices()
    {
        for (int g = 0; g < goodCount; g++)
        {
            if (!IsService(g)) continue;
            long missing = 0;
            foreach (var city in State.Cities)
            {
                var firms = State.Enterprises.Where(e => e.CityId == city.Id && e.Price[g] > 0 && !e.Suspended).OrderBy(e => e.Price[g]).ThenBy(e => e.Id).ToArray();
                foreach (var firm in firms) Serve(city, firm, g);
                if (State.Hour % HoursPerDay != 0 || city.Planned[g] == 0) continue;
                // What residents set money aside for and nobody had time to do.
                missing = checked(missing + city.Planned[g]);
                foreach (var firm in firms) firm.UnmetToday[g] += city.Planned[g] / firms.Length;
            }
            if (State.Hour % HoursPerDay == 0) RecordShortage(g, missing);
        }
    }

    private void Serve(City city, Enterprise firm, int g)
    {
        long account = Ledger.CityAccount(city.Id), price = firm.Price[g];
        long affordable = (long)((Int128)State.Ledger.Balance(account) * 1000 / price);
        long amount = Math.Min(Math.Min(city.Planned[g], firm.WorkCarry), affordable);
        if (amount <= 0) return;
        var type = types[firm.Type];
        var used = new List<StockLot>();
        foreach (var input in type.Inputs)
        {
            int material = Config.GoodIndex(input.Good);
            long mass = Math.Min(firm.Stock[material], (long)(((Int128)amount * input.Kg + type.Outputs[0].Kg - 1) / type.Outputs[0].Kg));
            used.AddRange(TakeStock(firm.Stock, firm.Lots, material, mass));
            State.Consumed[material] = checked(State.Consumed[material] + mass);
        }
        long pay = Value(amount, price), labor = (long)((Int128)firm.WorkCostCarry * amount / firm.WorkCarry);
        Pay(account, Ledger.EnterpriseAccount(firm.Id), pay, MoneyReason.Sale, g, amount);
        firm.WorkCarry -= amount;
        firm.WorkCostCarry -= labor;
        long cost = checked(labor + LotCost(used));
        firm.ProductionCostToday = checked(firm.ProductionCostToday + cost);
        firm.SoldCostToday = checked(firm.SoldCostToday + cost);
        firm.RevenueToday += pay;
        firm.ProducedToday = checked(firm.ProducedToday + amount);
        long[] parts = Charge(city, g, amount, pay);
        for (int i = 0; i < FamilyCount; i++) city.Families[i].ConsumedToday[g] += parts[i];
        city.Planned[g] -= amount;
        city.ConsumedToday[g] += amount;
        city.SpentToday += pay;
        city.LastPrice[g] = price;
        State.Produced[g] = checked(State.Produced[g] + amount);
        State.Consumed[g] = checked(State.Consumed[g] + amount);
        State.TradedToday[g] += amount;
        State.TradedValueToday[g] = checked(State.TradedValueToday[g] + pay);
    }

    /// <summary>
    /// A firm that cannot take on more people while customers wait raises its price. Otherwise the price moves towards what
    /// a newcomer would charge, because anyone can open next door. It never falls below wages and materials.
    /// </summary>
    private void AdjustServicePrice(Enterprise e)
    {
        var type = types[e.Type];
        int g = ServiceOf(type), step = Config.Market.PriceStepPermille;
        long unmet = e.UnmetToday[g], served = Math.Max(1, ServicePerWorkerDay(type) * Math.Max(1, e.Workers));
        bool full = e.Workers >= Capacity(e) || Unemployed(CityById(e.CityId)!) == 0;
        long price = unmet > 0 && full && e.RevenueYesterday > 0
            ? e.Price[g] + Math.Max(1, (long)((Int128)e.Price[g] * step * Math.Min(unmet, served) / ((Int128)1000 * served)))
            : Toward(e.Price[g], EntryPrice(g), step);
        long cost = (checked(type.Workers * e.Wage + type.Inputs.Sum(i => Value(Kg(i.Kg), e.LastInputPrice[Config.GoodIndex(i.Good)]))) + type.Outputs[0].Kg - 1) / type.Outputs[0].Kg;
        e.Price[g] = Math.Max(Math.Max(1, cost * Config.Market.FloorPermilleOfCost / 1000), price);
        e.UnmetYesterday[g] = unmet;
        e.UnmetToday[g] = 0;
    }

    /// <summary>
    /// One decision a day per city and service. Where residents budget for clearly more than local firms can do at full
    /// staff, a closed firm reopens, a working one expands or a new one opens, if it pays back in time and people are free.
    /// Local firms are small: when private capital is short, residents add up to a tenth of their savings.
    /// </summary>
    private void InvestInServices()
    {
        if (Hour < State.CapitalFrozenUntil) return;
        foreach (var city in State.Cities)
            foreach (var type in Config.Enterprises.Where(t => t.Site == EnterpriseSite.InCity && t.PrivateAllowed))
            {
                if (Unemployed(city) < type.Workers / 2 || State.Projects.Any(p => p.CityId == city.Id && p.Type == type.Id)) continue;
                var firms = State.Enterprises.Where(e => e.CityId == city.Id && e.Type == type.Id).ToArray();
                long level = ServicePerWorkerDay(type) * type.Workers;
                long open = firms.Where(e => !e.Suspended).Sum(e => level * e.Level);
                double load = Math.Min(1, (city.Planned[ServiceOf(type)] - open) / (double)level);
                double profit = LevelProfitPerDay(type, city.Position, city) * load;
                if (load < 0.25 || profit <= 0) continue;
                var closed = firms.FirstOrDefault(e => e.Suspended);
                var growing = firms.FirstOrDefault(e => !e.Suspended && e.Level < type.MaxLevel);
                long cost = closed is not null ? checked(type.Workers * CityWage(city) * HoursPerDay * 2) :
                    growing is not null ? UpgradeOutlay(type) : MineOutlay(type);
                if (cost / profit >= Config.Investors.MaxPaybackDays) continue;
                long lacking = cost - State.Ledger.Balance(Ledger.Investors), savings = Ledger.CityAccount(city.Id);
                if (lacking > 0)
                {
                    if (State.Ledger.Balance(savings) / 10 < lacking) continue;
                    Pay(savings, Ledger.Investors, lacking, MoneyReason.CapitalInjection);
                }
                if (closed is not null)
                {
                    Pay(Ledger.Investors, Ledger.EnterpriseAccount(closed.Id), cost, MoneyReason.CapitalInjection);
                    closed.Suspended = false; closed.UnfundedDays = 0; closed.Wage = CityWage(city);
                    AllocateLabor(city);
                }
                else if (growing is not null) UpgradeEnterprise(growing);
                else BuildEnterprise(type.Id, city.Position, Owner.Private);
            }
    }
}
