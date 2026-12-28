using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Foreign trade with neighbouring states. A neighbour can make every good itself or bring its materials from the galaxy,
/// only at a higher cost than the colony; it buys here what comes cheaper with delivery. Demand falls to zero as the
/// delivered price reaches that cost, and the whole day's purchases fit into a budget per head. Only stock above the seller's
/// own daily reserve leaves the country, and only while the player keeps trade with that neighbour open.
/// </summary>
public sealed partial class ColonyWorld
{
    private long[]? foreignCosts;
    /// <summary>What a neighbour pays per kg without the colony: raw materials from the galaxy, the rest worked up from them, all with its lower efficiency.</summary>
    private long[] ForeignCosts => foreignCosts ??= MakeForeignCosts(Config);

    private static long[] MakeForeignCosts(ColonyConfig config)
    {
        var prices = config.Goods.Select(g => g.GalacticPrice ?? 1).ToArray();
        for (int pass = 0; pass < prices.Length; pass++)
            for (int g = 0; g < prices.Length; g++)
                if (config.Goods[g].GalacticPrice is null)
                    prices[g] = config.Enterprises.Where(t => t.Outputs.Any(o => o.Good == config.Goods[g].Id))
                        .Select(t => SupplyPrice(config, t, prices, config.Market.StartWagePerHour, 0)).DefaultIfEmpty(1).Min();
        return prices.Select(p => checked(p * config.Neighbors.CostPermille / 1000)).ToArray();
    }

    /// <summary>Grams of each good a neighbour uses in a day: its residents' norms and the materials its industry needs to meet them.</summary>
    private long[] ForeignNeeds(Neighbor n)
    {
        int tier = 0;
        while (tier + 1 < Config.Tiers.Length && n.Population >= Config.Tiers[tier + 1].MinPopulation) tier++;
        var total = Goods();
        void Use(int good, long grams, int depth)
        {
            if (grams <= 0 || depth > goodCount) return;
            total[good] = checked(total[good] + grams);
            var type = Config.Enterprises.FirstOrDefault(t => t.Outputs[0].Good == Config.Goods[good].Id);
            if (type is null) return;
            foreach (var input in type.Inputs) Use(Config.GoodIndex(input.Good), (long)((Int128)grams * input.Kg / type.Outputs[0].Kg), depth + 1);
        }
        for (int i = 0; i < Config.Needs.Length; i++)
            if (!IsService(needGood[i])) Use(needGood[i], checked(n.Population * Config.Needs[i].GramsPerCapitaDay[tier]), 0);
        return total;
    }

    /// <summary>Share of its need a neighbour buys here: all of it at half its own cost or less, none at its own cost.</summary>
    private double ForeignAppetite(int good, double delivered) => Math.Clamp(2 * (1 - delivered / ForeignCosts[good]), 0, 1);

    private long ForeignBudget(Neighbor n) => checked(n.Population * Config.Neighbors.ImportBudgetPerHead);

    private void SettleExports()
    {
        for (int index = 0; index < State.Neighbors.Count; index++)
        {
            var n = State.Neighbors[index];
            GrowNeighbor(n);
            n.PaidYesterday = 0;
            if (!n.Trade) continue;
            var needs = ForeignNeeds(n);
            long budget = ForeignBudget(n);
            // The best bargains first: the largest saving against the neighbour's own cost.
            var offers = new List<(double Ratio, int Good, Enterprise Seller, Route Route)>();
            foreach (var e in State.Enterprises)
                foreach (var output in types[e.Type].Outputs)
                {
                    int g = Config.GoodIndex(output.Good);
                    if (IsService(g) || needs[g] == 0 || Surplus(e, g) <= 0) continue;
                    var route = Usable(RouteFor(e.Position, n.Center), e.Position, n.Center);
                    double delivered = e.Price[g] + route.CostPerKg;
                    if (delivered < ForeignCosts[g]) offers.Add((delivered / ForeignCosts[g], g, e, route));
                }
            var bought = Goods();
            foreach (var (_, g, seller, first) in offers.OrderBy(o => o.Ratio).ThenBy(o => o.Good).ThenBy(o => o.Seller.Id))
            {
                // Earlier deals of the day may have filled the road.
                var buyer = new Buyer { Kind = BuyerKind.Foreign, Id = index, Position = n.Center, Account = Ledger.Galaxy, Demand = needs[g] };
                var terms = OrderFor(buyer, g, budget);
                var route = QuoteFreight(buyer, new Seller(seller), g, Usable(first, seller.Position, n.Center), terms);
                if (route == null) continue;
                double delivered = seller.Price[g] + route.CostPerKg;
                long wanted = (long)(needs[g] * ForeignAppetite(g, delivered)) - bought[g];
                long affordable = (long)(budget * 1000.0 / delivered);
                long amount = Math.Min(Math.Min(wanted, affordable), Math.Min(Surplus(seller, g), RoadRoom(route))) / 1000 * 1000;
                amount = Math.Min(amount, route.Booking?.Room ?? long.MaxValue);
                amount = Math.Min(amount, Eligible(new Seller(seller), g, terms, Hour + route.Preparation + route.Hours)) / 1000 * 1000;
                if (amount <= 0) continue;
                long pay = Value(amount, seller.Price[g]), fee = TransportFee(amount, route);
                Settle(g, buyer,
                    new Seller(seller), route, amount, seller.Price[g], pay, fee);
                bought[g] += amount;
                budget = Math.Max(0, budget - pay - fee);
                n.PaidYesterday += pay + fee;
            }
        }
    }

    /// <summary>Stock a producer can spare after its reserve for customers at home.</summary>
    private long Surplus(Enterprise e, int good) => e.Closing ? e.Stock[good] : e.Stock[good] - HourlyOutput(e, good) * Config.Market.TargetStockHours;

    /// <summary>External states have an aggregate civilian economy. Only completed deliveries support growth.</summary>
    private void GrowNeighbor(Neighbor n)
    {
        int limit = n.Capacity + (int)Math.Min(2500, n.ImportedKg / 50);
        int next = n.Population + Math.Sign(limit - n.Population) * Math.Min(Math.Abs(limit - n.Population), Math.Max(1, n.Population / 500));
        if (!State.Cities.Any(c => DistanceKm(c.Position, n.Center) <= 135 + 10 * (next / 1000) + CityRadius(c))
            && !State.Projects.Any(p => p.Kind == ProjectKind.City && !p.Cancelled && DistanceKm(p.Position, n.Center) <= 285 + 10 * (next / 1000)))
            n.Population = next;
    }
}
