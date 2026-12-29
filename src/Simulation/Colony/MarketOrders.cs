using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public enum Procurement { DeliveredPrice, LocalOnly, Fastest, Substitutes, ImportOnly, Express, DomesticOil }

public sealed class LocalTrade
{
    public int Good { get; init; }
    public long LastHour { get; set; } = -1;
    public long Volume { get; set; }
    public long Value { get; set; }
    public long Freight { get; set; }
    public long Shortage { get; set; }
    public SupplyWait Wait { get; set; }
}

public sealed record QuoteView(int Good, long Price, long Freight, long Shortage, long? Age, SupplyWait Wait);
public sealed record MarketView(long Region, Procurement Policy, QuoteView[] Quotes);
public sealed record SellerView(long Id, string Name, long AvailableKg, long Price, int Quality, int Hours, long Fee);

public sealed partial class ColonyWorld
{
    public CommandResult SetProcurement(long regionId, Procurement policy)
    {
        if (State.Regions.FirstOrDefault(r => r.Id == regionId) is not { } region || !Enum.IsDefined(policy))
            return CommandResult.Fail("Регион или режим закупки недоступен.");
        region.Policy = policy;
        return new(true, "Правила закупки изменены для новых сделок.");
    }

    public CommandResult SetSteelTerms(long projectId, long seller, long deadline, int quality)
    {
        var p = State.Projects.FirstOrDefault(p => p.Id == projectId);
        if (p is not { Owner: Owner.State, Cancelled: false, Order: { } order } ||
            (seller != 0 && !State.Enterprises.Any(e => e.Id == seller && e.Price[steel] > 0)) ||
            (deadline != 0 && deadline <= Hour) || quality is < 0 or > 1000)
            return CommandResult.Fail("Проверьте поставщика, срок и качество.");
        foreach (var line in order.Pending) ReleaseSteel(line);
        order.Supplier = seller;
        order.MinQuality = quality;
        order.HardDeadline = deadline > 0;
        order.Deadline = deadline > 0 ? deadline : Hour + Config.Market.InputStockHours;
        order.Wait = SupplyWait.None;
        return new(true, "Условия заказа обновлены. Отправленные грузы продолжают путь.");
    }

    private GoodsOrder OpenOrder(BuyerKind kind, long id, Dir address, int g, long grams, long budget, long cityId) =>
        new() { Id = State.NextOrderId++, PlacedHour = Hour, Kind = kind, BuyerId = id, Address = address, Good = g,
            Grams = grams, Budget = Math.Max(0, budget), CityId = cityId, Deadline = Hour + Config.Market.InputStockHours,
            MinQuality = Config.Goods[g].MinimumQuality, FreshHours = Config.Goods[g].FreshHours };

    private long Destination(Buyer b) => b.Kind switch
    {
        BuyerKind.City or BuyerKind.Hub or BuyerKind.Warehouse => b.Id,
        BuyerKind.Enterprise => State.Enterprises.First(e => e.Id == b.Id).CityId,
        BuyerKind.Project => b.Site!.CityId,
        _ => Capital.Id
    };

    private GoodsOrder OrderFor(Buyer b, int good, long budget)
    {
        if (b.Site?.Order is { } site) return site;
        if (b.Order != null) return b.Order;
        b.Order = OpenOrder(b.Kind, b.Id, b.Position, good, b.Demand, budget, Destination(b));
        b.Order.Deadline = Hour + (b.Urgent ? Config.Market.GalacticUrgencyHours : Config.Market.InputStockHours);
        return b.Order;
    }

    private LocalTrade Local(Region region, int good)
    {
        var market = region.Markets.FirstOrDefault(m => m.Good == good);
        if (market != null) return market;
        market = new LocalTrade { Good = good };
        region.Markets.Add(market);
        return market;
    }

    private void RecordDeal(GoodsOrder order, long grams, long price, long freight)
    {
        if (order.Kind == BuyerKind.Foreign) return;
        var m = Local(RegionOf(CityById(order.CityId)!), order.Good);
        if (m.LastHour / HoursPerDay != Hour / HoursPerDay) m.Volume = m.Value = m.Freight = 0;
        m.LastHour = Hour;
        m.Volume += grams;
        m.Value += price;
        m.Freight += freight;
    }

    private MarketView[] LocalMarkets() => State.Regions.Select(r => new MarketView(r.Id, r.Policy,
        Enumerable.Range(0, goodCount).Where(g => !IsService(g)).Select(g =>
        {
            var m = r.Markets.FirstOrDefault(m => m.Good == g);
            return m is { Volume: > 0 } ? new QuoteView(g, (long)((Int128)m.Value * 1000 / m.Volume),
                (long)((Int128)m.Freight * 1000 / m.Volume), m.Shortage, Hour - m.LastHour, m.Wait)
                : new QuoteView(g, State.MarketPrice[g], 0, m?.Shortage ?? 0, null, m?.Wait ?? SupplyWait.None);
        }).ToArray())).ToArray();

    private long BestBefore(StockLot lot, int g)
    {
        int life = Config.Goods[g].ShelfLifeHours;
        return Math.Min(lot.Expires ?? long.MaxValue, life > 0 ? lot.BornHour + life : long.MaxValue);
    }

    private bool Qualifies(StockLot lot, int g, GoodsOrder order, long eta) =>
        lot.QualityPermille >= order.MinQuality && BestBefore(lot, g) > eta + order.FreshHours;

    private long Eligible(Seller s, int g, GoodsOrder order, long eta)
    {
        long available = 0;
        foreach (var l in s.Firm?.Lots ?? s.Store?.Hub.Lots ?? s.Site!.Lots)
        {
            if (l.GoodId != Config.Goods[g].Id) continue;
            if (Qualifies(l, g, order, eta)) available += l.Grams;
            else order.Wait = l.QualityPermille < order.MinQuality ? SupplyWait.Quality : SupplyWait.Expiry;
        }
        return available;
    }

    private void Shop(int good, Buyer buyer, List<Seller> sellers, long? galactic)
    {
        var order = OrderFor(buyer, good, State.Ledger.Balance(buyer.Account) - buyer.Reserved);
        var region = RegionOf(CityById(order.CityId)!);
        buyer.Policy = region.Policy;
        if (buyer.Site == null) order.Wait = SupplyWait.None;
        Buy(good, buyer, sellers, galactic);
        if (buyer.Demand > 0 && region.Policy == Procurement.Substitutes && buyer.Kind is BuyerKind.City or BuyerKind.Enterprise)
        {
            string use = buyer.Kind == BuyerKind.City ? "household" : State.Enterprises.First(e => e.Id == buyer.Id).Type;
            foreach (var rule in Config.Substitutes.Where(x => x.Use == use && x.Need == Config.Goods[good].Id))
            {
                int alt = Config.GoodIndex(rule.Instead);
                Buy(alt, buyer, State.Enterprises.Where(e => e.Stock[alt] > 0 && e.Price[alt] > 0)
                    .Select(e => new Seller(e)).ToList(), null);
            }
        }
        if (buyer.Demand > 0)
        {
            var m = Local(region, good);
            m.Shortage += buyer.Demand;
            m.Wait = order.Wait == SupplyWait.None ? SupplyWait.Stock : order.Wait;
        }
    }

    private readonly Dictionary<long, GoodsOrder> orderIndex = new();

    private void StartMarketHour()
    {
        foreach (var region in State.Regions)
            foreach (var m in region.Markets) { m.Shortage = 0; m.Wait = SupplyWait.None; }
        orderIndex.Clear();
        State.Orders.RemoveAll(o => o.PlacedHour + HoursPerDay < Hour &&
            o.Lines.All(l => l.State is LineState.Received or LineState.Released or LineState.WrittenOff));
    }

    private GoodsOrder OrderOf(Shipment s) => s.BuyerKind == BuyerKind.Project ?
        State.Projects.First(p => p.Id == s.BuyerId).Order! : orderIndex.TryGetValue(s.OrderId, out var found) ? found : orderIndex[s.OrderId] = State.Orders.First(o => o.Id == s.OrderId);

    private void CheckTrade()
    {
        if (State.Reclassified.Length != goodCount || State.Reclassified.Sum() != 0)
            throw new InvalidOperationException("Substitutions must conserve mass.");
        foreach (var o in State.Orders)
        {
            orderIndex[o.Id] = o;
            if (o.Id <= 0 || o.Id >= State.NextOrderId || o.Grams <= 0 || o.Lines.Sum(l => l.Grams) > o.Grams ||
                o.Lines.Sum(l => l.PricePaid + l.Fee) > o.Budget || o.Lines.Any(l => l.ReceivedGrams + l.LostGrams > l.Grams))
                throw new InvalidOperationException("Order exceeds demand or budget.");
        }
        foreach (var s in State.Shipments)
        {
            var o = OrderOf(s);
            if (o.Id != s.OrderId || o.Good != s.Need || s.OrderLine <= 0 || s.OrderLine > o.Lines.Count || o.Kind != s.BuyerKind || o.BuyerId != s.BuyerId ||
                o.Lines[s.OrderLine - 1].State != LineState.Shipped || s.BuyerKind == BuyerKind.City && s.FamilyShares.Sum() != s.Grams)
                throw new InvalidOperationException("Shipment does not match the order.");
        }
    }
}
