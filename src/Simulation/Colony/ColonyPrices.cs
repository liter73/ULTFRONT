using System;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Prices come from the economy, not from a table. A traded good costs what buyers actually paid. A good nobody sells
/// yet is quoted at the price that would let a new producer cover inputs, wages and the return of its capital.
/// </summary>
public sealed partial class ColonyWorld
{
    /// <summary>Lowest price per kg at which a new plant selling the given daily volume pays for itself in half the longest accepted term.</summary>
    private static long SupplyPrice(ColonyConfig config, EnterpriseType type, long[] prices, long wage, long gramsPerDay)
    {
        long batch = type.Outputs.Sum(o => Kg(o.Kg));
        long capacity = batch * HoursPerDay / type.CycleHours;
        long volume = gramsPerDay <= 0 ? capacity : Math.Clamp(gramsPerDay, Math.Max(1, capacity / 10), capacity);
        long running = checked(type.Workers * wage * type.CycleHours + type.Inputs.Sum(i => Value(Kg(i.Kg), prices[config.GoodIndex(i.Good)])));
        long capital = checked(Credits(type.BuildCost) + Value(Kg(type.BuildSteelKg), prices[config.GoodIndex("steel")]));
        long perDay = capital * 2 / config.Investors.MaxPaybackDays;
        return Math.Max(1, (long)(((Int128)running * 1000 + batch - 1) / batch + (Int128)perDay * 1000 / volume));
    }

    /// <summary>Opening quotes: every good at the cost of making it with the starting wage, worked through the whole production chain.</summary>
    public static long[] OpeningPrices(ColonyConfig config)
    {
        var prices = new long[config.Goods.Length];
        // Each pass carries costs one stage further down the chains; no chain is longer than the list of goods.
        for (int pass = 0; pass < prices.Length; pass++)
            for (int g = 0; g < prices.Length; g++)
                prices[g] = config.Enterprises.Where(t => t.Outputs.Any(o => o.Good == config.Goods[g].Id))
                    .Select(t => SupplyPrice(config, t, prices, config.Market.StartWagePerHour, 0)).DefaultIfEmpty(1).Min();
        return prices;
    }

    private long LocalWage() => CityWage(Capital);

    /// <summary>What a newcomer would have to charge today to supply the unmet demand for a good.</summary>
    private long EntryPrice(int good) => Config.Enterprises.Where(t => t.Outputs.Any(o => Config.GoodIndex(o.Good) == good))
        .Select(t => SupplyPrice(Config, t, State.MarketPrice, LocalWage(), IsService(good) ? 0 : State.Shortage[good])).DefaultIfEmpty(State.MarketPrice[good]).Min();

    /// <summary>The outside market's price today: large purchases by the colony push it up, and it eases back when they stop.</summary>
    public long? GalacticPrice(int good) => Config.Goods[good].GalacticPrice is long opening
        ? (long)((Int128)opening * (1000 + State.GalacticPressure[good]) * (OpeningMoney + State.Emitted) / 1000 / OpeningMoney) : null;

    /// <summary>Money the colony was founded with: the yardstick for how much issuing more devalues it.</summary>
    private long OpeningMoney => Math.Max(1, Credits(checked(Config.Start.Treasury + Config.Start.HouseholdCash + Config.Investors.StartCapital)));

    private void UpdateMarketPrices()
    {
        int step = Config.Market.PriceStepPermille;
        var entry = Enumerable.Range(0, goodCount).Select(EntryPrice).ToArray();
        for (int g = 0; g < goodCount; g++)
        {
            if (State.TradedToday[g] > 0) State.MarketPrice[g] = Math.Max(1, (long)((Int128)State.TradedValueToday[g] * 1000 / State.TradedToday[g]));
            else
            {
                State.MarketPrice[g] = Toward(State.MarketPrice[g], entry[g], step);
                foreach (var city in State.Cities) if (city.InTransit[g] == 0) city.LastPrice[g] = State.MarketPrice[g];
            }
            State.TradedYesterday[g] = State.TradedToday[g];
            State.TradedToday[g] = 0; State.TradedValueToday[g] = 0;
            if (Config.Goods[g].GalacticPrice is not long opening) continue;
            // Pressure follows the month's imports relative to what the outside market turns over in a day.
            long spent = Value(State.ImportedToday[g], opening);
            long load = (long)((Int128)spent * 1000 / Credits(Config.Galactic.DailyTurnover));
            State.GalacticPressure[g] = (State.GalacticPressure[g] * 29 + load) / 30;
        }
    }

    private static long Toward(long value, long target, int permille)
    {
        long gap = target - value;
        long move = gap * permille / 1000;
        return Math.Max(1, value + (move == 0 ? Math.Sign(gap) : move));
    }

    /// <summary>Unmet demand backed by the buyers' own budgets, in grams per day, smoothed so one late delivery is not a market.</summary>
    private void RecordShortage(int good, long gramsPerDay)
    {
        bool coming = State.Projects.Any(p => p.Kind == ProjectKind.Enterprise && !p.Cancelled &&
            types[p.Type].Outputs.Any(o => Config.GoodIndex(o.Good) == good));
        State.Shortage[good] = coming ? 0 : (State.Shortage[good] * 29 + gramsPerDay) / 30;
    }
}
