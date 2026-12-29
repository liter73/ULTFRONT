using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>One piece of a homogeneous batch. Splits retain the batch ID, date and source; cost follows the mass.</summary>
public sealed record StockLot(long Id, string GoodId, long Grams, long BornHour, long OriginId, int QualityPermille, long Cost, long? Expires = null, long DomesticFuel = 0);
public sealed record ProductionRun(long Hour, StockLot[] Inputs, StockLot[] Outputs, long Labor, long Materials, long Depreciation, long WasteGrams);

public sealed partial class ColonyWorld
{
    private StockLot NewLot(int good, long grams, long origin, int quality, long cost) =>
        new(State.NextLotId++, Config.Goods[good].Id, grams, Hour, origin, quality, cost);

    internal void AddStock(long[] stock, List<StockLot> lots, int good, StockLot lot)
    {
        if (lot.Grams <= 0 || lot.GoodId != Config.Goods[good].Id) throw new ArgumentException("Invalid stock lot.");
        stock[good] = checked(stock[good] + lot.Grams);
        lots.Add(lot);
    }

    internal List<StockLot> TakeStock(long[] stock, List<StockLot> lots, int good, long grams, Func<StockLot, bool>? eligible = null)
    {
        if (grams < 0 || grams > stock[good]) throw new InvalidOperationException("Insufficient stock.");
        if (eligible != null && lots.Where(l => l.GoodId == Config.Goods[good].Id && eligible(l)).Sum(l => l.Grams) < grams)
            throw new InvalidOperationException("Insufficient eligible inventory.");
        var result = new List<StockLot>();
        string id = Config.Goods[good].Id;
        long remaining = grams;
        for (int i = 0; i < lots.Count && remaining > 0;)
        {
            var lot = lots[i];
            if (lot.GoodId != id || eligible != null && !eligible(lot)) { i++; continue; }
            long take = Math.Min(remaining, lot.Grams);
            long cost = (long)((Int128)lot.Cost * take / lot.Grams);
            long local = (long)((Int128)lot.DomesticFuel * take / lot.Grams);
            result.Add(lot with { Grams = take, Cost = cost, DomesticFuel = local });
            if (take == lot.Grams) lots.RemoveAt(i);
            else { lots[i] = lot with { Grams = lot.Grams - take, Cost = lot.Cost - cost, DomesticFuel = lot.DomesticFuel - local }; i++; }
            remaining -= take;
        }
        if (remaining != 0) throw new InvalidOperationException("Batch ledger does not match stock.");
        stock[good] -= grams;
        return result;
    }

    internal void Inflow(long[] stock, List<StockLot> lots, int good, long grams)
    {
        AddStock(stock, lots, good, NewLot(good, grams, 0, 1000, Value(grams, State.MarketPrice[good])));
        State.ExternalInflow[good] = checked(State.ExternalInflow[good] + grams);
    }

    private static long LotCost(IEnumerable<StockLot> lots) => lots.Sum(l => l.Cost);
    private static int LotQuality(IEnumerable<StockLot> lots)
    {
        Int128 weighted = 0;
        long mass = 0;
        foreach (var lot in lots) { weighted += (Int128)lot.Grams * lot.QualityPermille; mass = checked(mass + lot.Grams); }
        return mass == 0 ? 1000 : (int)(weighted / mass);
    }

    private static void Reprice(List<StockLot> lots, long cost)
    {
        long grams = lots.Sum(l => l.Grams);
        for (int i = 0; i < lots.Count; i++)
        {
            var lot = lots[i];
            long share = (long)((Int128)cost * lot.Grams / grams);
            lots[i] = lot with { Cost = share };
            cost -= share; grams -= lot.Grams;
        }
    }

    private bool Expired(StockLot lot, int good) =>
        lot.Expires <= Hour || Config.Goods[good].ShelfLifeHours is int life && life > 0 && Hour - lot.BornHour >= life;

    private void Spoil(int good, long grams)
    {
        State.Consumed[good] = checked(State.Consumed[good] + grams);
        State.Spoiled[good] = checked(State.Spoiled[good] + grams);
    }

    private long ExpireStock(long[] stock, List<StockLot> lots)
    {
        long cost = 0;
        for (int i = lots.Count - 1; i >= 0; i--)
        {
            var lot = lots[i]; int good = Config.GoodIndex(lot.GoodId);
            if (!Expired(lot, good)) continue;
            stock[good] -= lot.Grams;
            Spoil(good, lot.Grams);
            cost = checked(cost + lot.Cost);
            lots.RemoveAt(i);
        }
        return cost;
    }

    private void AgeInventories()
    {
        foreach (var c in State.Cities) { ExpireStock(c.Stock, c.Lots); ExpireStock(c.Hub.Stock, c.Hub.Lots); }
        foreach (var e in State.Enterprises) e.SpoilageCostToday += ExpireStock(e.Stock, e.Lots);
    }

    private void CheckLots()
    {
        if (State.NextLotId < 1) throw new InvalidOperationException("Invalid next batch ID.");
        void Check(IEnumerable<StockLot> lots, long[] expected)
        {
            var total = Goods();
            foreach (var lot in lots)
            {
                if (lot.DomesticFuel < 0 || lot.DomesticFuel > lot.Grams || lot.Id <= 0 || lot.Id >= State.NextLotId || lot.Grams <= 0 || lot.BornHour < 0 || lot.BornHour > Hour ||
                    lot.QualityPermille is < 0 or > 1000 || lot.Cost < 0)
                    throw new InvalidOperationException("Invalid inventory lot.");
                int g = Config.GoodIndex(lot.GoodId);
                total[g] = checked(total[g] + lot.Grams);
            }
            if (!expected.SequenceEqual(total)) throw new InvalidOperationException("Inventory batches and mass totals disagree.");
        }
        foreach (var c in State.Cities) { Check(c.Lots, c.Stock); Check(c.Hub.Lots, c.Hub.Stock); }
        foreach (var e in State.Enterprises) Check(e.Lots, e.Stock);
        if (State.Fleet is { } depot) Check(depot.Lots, depot.Stock);
        foreach (var p in State.Projects) { var total = Goods(); total[steel] = p.SteelDelivered; Check(p.Lots, total); }
        foreach (var p in State.Projects)
            if (p.Order is { } order)
                foreach (var line in order.Pending) { var total = Goods(); total[steel] = line.Grams; Check(line.Lots, total); }
        foreach (var s in State.Shipments) { var total = Goods(); total[s.Good] = s.Grams; Check(s.Lots, total); }
    }
}
