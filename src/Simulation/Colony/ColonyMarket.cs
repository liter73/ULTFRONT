using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>A delivery path: off-road legs to and from the magistral network plus the roads in between.</summary>
public sealed record Route(double OffroadKm, double RoadKm, long[] Roads, int Hours, double CostPerKg)
{
    internal TransferPlan? Transfer { get; init; }
    internal FreightBooking? Booking { get; init; }
    public int Preparation => Booking?.Delay ?? 0;
    public JourneyLeg[] Legs { get; init; } = [];
}

public sealed partial class ColonyWorld
{
    private readonly Dictionary<(Dir, Dir), Route> routes = new();
    private Dictionary<long, (Dictionary<long, double> Dist, Dictionary<long, long> ViaRoad)>? roadPaths;

    // ---------- Magistral roads and routing ----------

    private Dir? SnapToNode(Dir at) =>
        State.RoadNodes.Where(n => DistanceKm(n.Position, at) <= Config.Transport.SnapKm)
            .OrderBy(n => n.Position.AngleTo(at)).Select(n => (Dir?)n.Position).FirstOrDefault();

    private bool SameEnds(Road road, Dir a, Dir b)
    {
        Dir ra = Node(road.A).Position, rb = Node(road.B).Position;
        double snap = Config.Transport.SnapKm;
        return (DistanceKm(ra, a) <= snap && DistanceKm(rb, b) <= snap) || (DistanceKm(ra, b) <= snap && DistanceKm(rb, a) <= snap);
    }

    private RoadNode Node(long id) => State.RoadNodes.First(n => n.Id == id);

    private RoadNode NodeAt(Dir at)
    {
        var existing = State.RoadNodes.Where(n => DistanceKm(n.Position, at) <= Config.Transport.SnapKm)
            .OrderBy(n => n.Position.AngleTo(at)).FirstOrDefault();
        if (existing is not null) return existing;
        var node = new RoadNode { Id = NextId(), Position = at };
        State.RoadNodes.Add(node);
        return node;
    }

    private void AddRoad(Dir a, Dir b, double workKm, int bridges)
    {
        var na = NodeAt(a); var nb = NodeAt(b);
        if (na.Id == nb.Id) return;
        State.Roads.Add(new Road { Id = NextId(), A = na.Id, B = nb.Id, LengthKm = DistanceKm(na.Position, nb.Position), WorkKm = workKm, Bridges = bridges });
        NetworkChanged();
    }

    private void NetworkChanged()
    {
        routes.Clear();
        roadPaths = null;
    }

    /// <summary>Shortest magistral distances between nodes (Dijkstra from every node; the network is small).</summary>
    private Dictionary<long, (Dictionary<long, double> Dist, Dictionary<long, long> ViaRoad)> RoadPaths()
    {
        if (roadPaths is not null) return roadPaths;
        var adjacency = State.RoadNodes.ToDictionary(n => n.Id, _ => new List<Road>());
        foreach (var r in State.Roads.Where(r => !r.Closed)) { adjacency[r.A].Add(r); adjacency[r.B].Add(r); }
        roadPaths = new();
        foreach (var source in State.RoadNodes)
        {
            var dist = new Dictionary<long, double> { [source.Id] = 0 };
            var via = new Dictionary<long, long>();
            var queue = new PriorityQueue<long, double>();
            queue.Enqueue(source.Id, 0);
            while (queue.TryDequeue(out long node, out double d))
            {
                if (d > dist[node]) continue;
                foreach (var r in adjacency[node])
                {
                    long next = r.A == node ? r.B : r.A;
                    double nd = d + r.LengthKm;
                    if (dist.TryGetValue(next, out double old) && old <= nd) continue;
                    dist[next] = nd; via[next] = r.Id;
                    queue.Enqueue(next, nd);
                }
            }
            roadPaths[source.Id] = (dist, via);
        }
        return roadPaths;
    }

    private long[] RoadsBetween(long from, long to)
    {
        var via = RoadPaths()[from].ViaRoad;
        var list = new List<long>();
        long node = to;
        while (node != from)
        {
            var road = State.Roads.First(r => r.Id == via[node]);
            list.Add(road.Id);
            node = road.A == node ? road.B : road.A;
        }
        list.Reverse();
        return list.ToArray();
    }

    private readonly Dictionary<(Dir,Dir),double> terrainCosts = new();
    private double Weighted(Dir a,Dir b)
    {
        if (!terrainCosts.TryGetValue((a,b),out double km))
            terrainCosts[(a,b)] = km = Terrain.TravelKm(a,b);
        return km;
    }

    private Route MakeRoute(double offKm, double roadKm, long[] roads)
    {
        var t = Config.Transport;
        int hours = Math.Max(1, (int)Math.Ceiling(offKm / t.OffroadKmh + roadKm / t.RoadKmh));
        return new Route(offKm, roadKm, roads, hours, (offKm * t.OffroadPerTonneKm + roadKm * t.RoadPerTonneKm) / 1000.0);
    }

    /// <summary>Cheapest way between two points: straight off-road, or off-road to a magistral, along it, and off again.</summary>
    public Route RouteFor(Dir from, Dir to)
    {
        if (routes.TryGetValue((from, to), out var cached)) return cached;
        var t = Config.Transport;
        double direct = Weighted(from, to);
        var best = MakeRoute(direct, 0, []);
        double bestCost = direct * t.OffroadPerTonneKm;
        if (State.Roads.Count > 0)
        {
            var paths = RoadPaths();
            foreach (var a in State.RoadNodes)
            {
                double toA = Weighted(from, a.Position) * t.OffroadPerTonneKm;
                if (toA >= bestCost) continue;
                foreach (var (b, roadKm) in paths[a.Id].Dist)
                {
                    if (b == a.Id) continue;
                    double offB = Weighted(Node(b).Position, to);
                    double cost = toA + roadKm * t.RoadPerTonneKm + offB * t.OffroadPerTonneKm;
                    if (cost >= bestCost) continue;
                    bestCost = cost;
                    best = MakeRoute(toA / t.OffroadPerTonneKm + offB, roadKm, [a.Id, b]);
                }
            }
            if (best.Roads.Length == 2)
            {
                long node = best.Roads[0];
                long[] roads = RoadsBetween(node,best.Roads[1]);
                var legs = new List<JourneyLeg>();
                double time = 0;
                void Leg(Dir a,Dir b,double hours,long road)
                {
                    if (hours < 1e-8) return;
                    legs.Add(new JourneyLeg(a,b,time,time+hours,road));
                    time += hours;
                }
                var enter = Node(node).Position;
                Leg(from,enter,Weighted(from,enter)/t.OffroadKmh,0);
                foreach(var id in roads)
                {
                    var r = State.Roads.First(x=>x.Id==id);
                    long next = r.A==node ? r.B : r.A;
                    Leg(Node(node).Position,Node(next).Position,r.LengthKm/t.RoadKmh,id);
                    node=next;
                }
                var exit=Node(node).Position;
                Leg(exit,to,Weighted(exit,to)/t.OffroadKmh,0);
                best = best with { Roads = roads, Legs = legs.ToArray(), Hours = Math.Max(1,(int)Math.Ceiling(time)) };
            }
        }
        routes[(from, to)] = best;
        return best;
    }

    // Each road is charged at the hour the shipment enters it, including delayed imports.
    private IEnumerable<(Road Road,long Hour)> Entries(Route route,bool imported)
    {
        long start=State.Hour+route.Preparation+(imported?Config.Galactic.DeliveryHours:0);
        foreach(var leg in route.Legs)
            if(leg.Road>0) yield return (State.Roads.First(r=>r.Id==leg.Road),start+(long)Math.Floor(leg.Start));
    }

    private long RoadRoom(Route route,bool imported=false)
    {
        if (route.Roads.Length == 0) return long.MaxValue;
        long room = long.MaxValue;
        foreach (var (road,hour) in Entries(route,imported))
            room = Math.Min(room,Config.Transport.RoadCapacityKgPerHour*1000-road.Entries.GetValueOrDefault(hour));
        return Math.Max(0, room);
    }

    private long TransportFee(long grams, Route route)
    {
        double milli = grams * route.CostPerKg / 1000.0;
        return (long)Math.Ceiling(milli);
    }

    // ---------- Market of direct deals ----------

    private sealed class Buyer
    {
        public GoodsOrder? Order;
        public Procurement Policy;
        public Project? Site;
        public BuyerKind Kind;
        public long Id;
        public Dir Position;
        public long Account;
        public long Demand;
        public long Exclude;
        public bool Urgent;
        /// <summary>What the buyer lacks for one day of use; the rest of its demand only refills a reserve.</summary>
        public long Missing;
        public long Sponsor;
        /// <summary>Money on the account that is set aside for something else: a site's builders.</summary>
        public long Reserved;
    }

    /// <summary>Whoever has goods to sell: an enterprise, or an abandoned site with its steel.</summary>
    private sealed record Seller(Enterprise? Firm, Project? Site = null, City? Store = null)
    {
        public long Id => Firm?.Id ?? Store?.Id ?? Site!.Id;
        public Dir Position => Firm?.Position ?? Store?.Position ?? Site!.Position;
        public long CityId => Firm?.CityId ?? Store?.Id ?? Site!.CityId;
        /// <summary>It sells off and leaves, so buyers cannot count on it.</summary>
        public bool Leaving => Firm is not { Closing: false };
        public long Price(int good) => Store == null ? Firm?.Price[good] ?? Site!.SalePrice :
            Math.Max(1, (long)(Store.Hub.Lots.Where(l => l.GoodId != "fuel").Sum(l => l.Cost) * 1000.0 / Math.Max(1, Stock(good))));
        public long Stock(int good) => Firm?.Stock[good] ?? Store?.Hub.Stock[good] ?? Site!.SteelDelivered;
    }

    /// <summary>
    /// Every buyer buys from the single seller with the lowest delivered price (asking price plus haulage),
    /// as far as stock, money and road capacity allow. Buyers take turns in an order that rotates each hour.
    /// The galaxy sells raw resources without limit at a high price, delivered to the first colony. Buyers turn to
    /// the galaxy only when they are close to running out (urgency hours of stock left), since delivery takes days.
    /// </summary>
    private void TradeHour()
    {
        StartMarketHour();
        DispatchReservations();
        var buyers = new List<Buyer>();
        for (int g = 0; g < goodCount; g++)
        {
            if (IsService(g)) continue;
            if (State.Hour % HoursPerDay == 0) foreach (var e in State.Enterprises) e.Orders[g] = 0;
            long? galactic = GalacticPrice(g);
            var sellers = State.Enterprises.Where(e => e.Price[g] > 0 && e.Stock[g] > 0).Select(e => new Seller(e)).ToList();
            if (g == steel) sellers.AddRange(State.Projects.Where(p => p.SaleEnds > 0 && p.SteelDelivered > 0).Select(p => new Seller(null, p)));
            sellers.AddRange(State.Cities.Where(c => c.Hub.WarehouseGood == g && c.Hub.Stock[g] > 0).Select(c => new Seller(null, null, c)));
            buyers.Clear();
            // With no domestic supply at all, buyers plan around the galactic delivery time and order that much earlier.
            int leadHours = sellers.All(s => s.Leaving) && galactic is not null ? Config.Galactic.DeliveryHours : 0;
            CollectBuyers(g, buyers, leadHours);
            if (buyers.Count == 0) { if (State.Hour % HoursPerDay == 0) RecordShortage(g, 0); continue; }
            int offset = (int)(State.Hour % buyers.Count);
            for (int i = 0; i < buyers.Count; i++) Shop(g, buyers[(i + offset) % buyers.Count], sellers, galactic);
            // Once a day, in the last hour, demand of buyers about to run out that nobody could cover is a shortage
            // signal to every domestic producer. Unfilled wishes to build a reserve are not a shortage.
            if (State.Hour % HoursPerDay != 0) continue;
            RecordShortage(g, buyers.Where(b => b.Kind == BuyerKind.City).Sum(b => b.Demand) * HoursPerDay / (HoursPerDay + Config.Market.HouseholdBufferHours) +
                buyers.Where(b => b.Kind == BuyerKind.Enterprise).Sum(b => b.Demand) * HoursPerDay / (Config.Market.InputStockHours + leadHours));
            ShareOrders(g, buyers.Where(b => b.Kind != BuyerKind.City).Sum(b => b.Demand));
            long shortfall = buyers.Where(b => b.Urgent).Sum(b => Math.Min(b.Demand, b.Missing));
            // A seller that ends the day sold out while buyers still wanted more is underpricing too, even if those buyers
            // had cargo on the way. This part applies only to importable goods and stops at the import price, which caps what
            // reserves are worth; without such a cap household reserve wishes would drive a price to its ceiling.
            long backlog = galactic is null ? 0 : buyers.Where(b => !b.Urgent).Sum(b => b.Demand) / 4;
            if (shortfall == 0 && backlog == 0) continue;
            foreach (var e in State.Enterprises)
            {
                if (e.Price[g] == 0 || e.Closing || e.Status == EnterpriseStatus.Depleted) continue;
                bool soldOut = e.Stock[g] < HourlyOutput(e, g);
                e.UnmetToday[g] += shortfall + (soldOut && e.Price[g] < galactic ? backlog : 0);
            }
        }
    }

    /// <summary>Orders of plants and building sites nobody could fill today: producers share them by capacity and staff up for them.</summary>
    private void ShareOrders(int g, long ordered)
    {
        var makers = ordered == 0 ? [] : State.Enterprises.Where(e => !e.Closing && !e.Suspended && HourlyOutput(e, g) > 0).ToArray();
        long all = makers.Sum(e => HourlyOutput(e, g));
        foreach (var e in makers) e.Orders[g] = (long)((Int128)ordered * HourlyOutput(e, g) / all);
    }

    private void CollectBuyers(int g, List<Buyer> buyers, int leadHours)
    {
        foreach (var c in State.Cities)
        {
            var h = c.Hub;
            if (g != Fuel && h.WarehouseGood != g) continue;
            long target = g == Fuel ? Kg(Trucks.FuelBatchKg * h.Trucks) : Kg(Trucks.WarehouseKg);
            long missing = target - h.Stock[g] - h.Incoming[g];
            if (missing > 0 && (g != Fuel || missing >= target / 4))
                buyers.Add(new Buyer { Kind = g == Fuel ? BuyerKind.Hub : BuyerKind.Warehouse,
                    Id = c.Id, Position = c.Position, Account = Ledger.Transit, Demand = missing,
                    Urgent = g == Fuel && missing >= target / 2 });
        }
        if (State.Fleet is { } depot && g == Fuel)
        {
            long need = Kg(Trucks.FuelBatchKg) * depot.Trucks - depot.Stock[g] - depot.InTransit;
            if (need > 0) buyers.Add(DepotBuyer(need));
        }
        foreach (var city in State.Cities)
            if (city.Planned[g] > 0)
                buyers.Add(new Buyer { Kind = BuyerKind.City, Id = city.Id, Position = city.Position, Account = Ledger.CityAccount(city.Id), Demand = city.Planned[g],
                    Missing = Math.Max(0, NeedPerDay(city, g) - city.Stock[g] - city.InTransit[g]),
                    Urgent = city.Stock[g] + city.InTransit[g] < NeedPerDay(city, g) * (Config.Market.GalacticUrgencyHours + leadHours) / HoursPerDay });
        foreach (var e in State.Enterprises)
        {
            if (e.Suspended) continue;
            var type = types[e.Type];
            long input = e.Status is EnterpriseStatus.Depleted or EnterpriseStatus.Overstocked ? 0 :
                type.Inputs.Where(i => Config.GoodIndex(i.Good) == g).Sum(i => (long)((Int128)Kg(i.Kg) * e.Level * WantedWorkers(e) / Capacity(e)) / type.CycleHours);
            long maintenance = g == steel ? MaintenanceNeed(e) : 0;
            int lead = Config.Goods[g].Id == "oil" && RegionOf(CityById(e.CityId)!).Policy == Procurement.ImportOnly
                ? Config.Galactic.DeliveryHours : leadHours;
            long target = input * (Config.Market.InputStockHours + lead) + maintenance;
            long want = Math.Max(target - e.Stock[g] - e.InTransit[g], lead > 0 || input == 0 ? 0 : UntilImportsArrive(e, g, input));
            // Refill in truckloads while the plant still has a full day on its own floor.
            // A plant short of a day's supply accepts a partial load immediately.
            if (input > 0 && e.Stock[g] >= input * HoursPerDay + maintenance && want < Kg(Trucks.PayloadKg)) continue;
            if (want > 0) buyers.Add(new Buyer { Kind = BuyerKind.Enterprise, Id = e.Id, Position = e.Position, Account = Ledger.EnterpriseAccount(e.Id), Demand = want, Exclude = e.Id,
                Missing = Math.Max(0, input * HoursPerDay + maintenance - e.Stock[g] - e.InTransit[g]),
                Urgent = e.Stock[g] + e.InTransit[g] < input * (Config.Market.GalacticUrgencyHours + lead) + maintenance });
        }
        if (g == steel)
            foreach (var p in State.Projects)
            {
                if (p.Cancelled) continue;
                long want = OpenGrams(p);
                if (want > 0) buyers.Add(new Buyer { Kind = BuyerKind.Project, Id = p.Id, Position = p.Position, Account = Ledger.ProjectAccount(p.Id), Demand = want,
                    Site = p, Sponsor = p.Owner == Owner.State ? Ledger.Treasury : Ledger.Investors,
                    Reserved = p.WorkCost - p.WorkPaid + p.Order!.ReservedCost });
            }
    }

    /// <summary>
    /// Imports on the way do not keep a plant running before they arrive: what it lacks to work until then, it buys nearby.
    /// </summary>
    private long UntilImportsArrive(Enterprise e, int g, long perHour)
    {
        if (e.InTransit[g] == 0) return 0;
        var imports = State.Shipments.Where(s => s.Galactic && s.BuyerKind == BuyerKind.Enterprise && s.BuyerId == e.Id && s.Good == g).ToArray();
        long near = e.Stock[g] + e.InTransit[g] - imports.Sum(s => s.Grams);
        long next = imports.Where(s => s.ArriveHour > State.Hour + near / perHour).Select(s => s.ArriveHour - State.Hour).DefaultIfEmpty(0).Min();
        return perHour * Math.Min(next, Config.Market.InputStockHours) - near;
    }

    private long NeedPerDay(City city, int g)
    {
        int n = Array.IndexOf(needGood, g);
        if (n < 0) return 0;
        long sum = 0;
        for (int i = 0; i < FamilyCount; i++) sum = checked(sum + NeedPerDay(city, i, n));
        return sum;
    }

    private void Buy(int g, Buyer buyer, List<Seller> sellers, long? galactic)
    {
        var order = buyer.Site?.Order ?? buyer.Order!;
        bool fleet = FleetOrder(buyer.Site);
        for (int round = 0; round < 6 && buyer.Demand > 0; round++)
        {
            if (fleet && !order!.Hold)
            {
                var depot = State.Fleet!;
                if (order.Pending.Any(l => l.TripId == 0)) return;
                if (depot.Trips.Count >= depot.Drivers)
                {
                    order.Wait = depot.Drivers < depot.Trucks ? SupplyWait.Driver : SupplyWait.Truck;
                    return;
                }
            }
            Seller? best = null;
            Route? bestRoute = null;
            double bestScore = double.MaxValue;
            long available = 0, price = 0;
            order.Wait = order.Hold ? SupplyWait.Held : SupplyWait.Stock;
            void Consider(Seller? seller, long unit, Route route)
            {
                bool imported = seller == null;
                if (fleet && (seller == null || WaterOn(route, seller.Position, buyer.Position) ||
                    WaterOn(RouteFor(Capital.Position, seller.Position), Capital.Position, seller.Position) ||
                    WaterOn(RouteFor(buyer.Position, Capital.Position), buyer.Position, Capital.Position)))
                { order.Wait = SupplyWait.Crossing; return; }
                if (!fleet)
                {
                    var quote = QuoteFreight(buyer, seller, g, route, order);
                    if (quote == null) return;
                    route = quote;
                }
                long eta = Hour + route.Preparation + route.Hours + (imported ? Config.Galactic.DeliveryHours : 0);
                if (fleet) eta += RouteFor(Capital.Position, seller!.Position).Hours + Trucks.HandlingHours;
                if (order.HardDeadline && eta > order.Deadline) { order.Wait = SupplyWait.Deadline; return; }
                long volume = seller == null ? long.MaxValue : Eligible(seller, g, order, eta);
                if (volume == 0) return;
                if (route.Booking != null) volume = Math.Min(volume, route.Booking.Room);
                double cost = unit + route.CostPerKg;
                double score = buyer.Policy == Procurement.Fastest ? eta - Hour : cost;
                if (score >= bestScore) return;
                best = seller;
                bestRoute = route;
                bestScore = score;
                price = unit;
                available = volume;
            }
            foreach (var s in sellers)
            {
                if (s.Stock(g) == 0 || s.Id == buyer.Exclude || (s.Store != null &&
                    (buyer.Account == Ledger.Transit || s.Store.Id != order.CityId || buyer.Kind == BuyerKind.Project))) continue;
                if (((order.Hold || fleet) && s.Leaving) || (order.Supplier > 0 && order.Supplier != s.Id) ||
                    (buyer.Policy == Procurement.ImportOnly && Config.Goods[g].Id == "oil") ||
                    (buyer.Policy == Procurement.LocalOnly && CityById(s.CityId)!.RegionId != CityById(order.CityId)!.RegionId))
                { order.Wait = SupplyWait.Policy; continue; }
                var route = RouteFor(s.Position, buyer.Position);
                Consider(s, s.Price(g), fleet ? route : Usable(route, s.Position, buyer.Position));
            }
            if (buyer.Kind == BuyerKind.Hub && buyer.Urgent && bestRoute == null)
                Consider(null, Trucks.FuelPrice, MakeRoute(0, 0, []));
            if (galactic is long gp && buyer.Urgent && buyer.Policy != Procurement.LocalOnly && order.Supplier == 0 &&
                !(buyer.Policy == Procurement.DomesticOil && Config.Goods[g].Id == "oil"))
                Consider(null, gp, Usable(RouteFor(Capital.Position, buyer.Position), Capital.Position, buyer.Position, true));
            if (bestRoute is null) return;
            order.Wait = SupplyWait.None;
            bool fromGalaxy = best is null;
            double bestDelivered = price + bestRoute.CostPerKg;
            if (fleet)
                available = Math.Min(available, Kg(Math.Min(Trucks.PayloadKg, Math.Min(Trucks.RampKgPerHour, Config.Transport.RoadCapacityKgPerHour))));
            if (buyer.Sponsor != 0)
            {
                // Cost overruns of a construction site are covered by its owner while the owner can pay.
                long needed = (long)Math.Ceiling(buyer.Demand * bestDelivered / 1000.0);
                long have = State.Ledger.Balance(buyer.Account) - buyer.Reserved;
                if (needed > have) PayUpTo(buyer.Sponsor, buyer.Account, needed - have, MoneyReason.ConstructionTopUp);
            }
            long cash = State.Ledger.Balance(buyer.Account) - buyer.Reserved;
            long affordable = (long)Math.Floor(cash * 1000.0 / Math.Max(1e-9, bestDelivered));
            long grams = Math.Min(Math.Min(buyer.Demand, available), Math.Min(affordable, fleet ? long.MaxValue : RoadRoom(bestRoute,fromGalaxy)));
            long pay = 0, fee = 0;
            while (grams > 0)
            {
                pay = Value(grams, price); fee = TransportFee(grams, bestRoute);
                if (pay + fee <= cash) break;
                grams = (long)((Int128)grams * cash / (pay + fee)) - 1;
            }
            if (grams <= 0)
            {
                order.Wait = SupplyWait.Money;
                return;
            }
            OrderLine? line = null;
            if (buyer.Site is { } site)
            {
                line = ReserveSteel(site, best!, grams, price, pay, fee);
                if (order!.Hold || fleet)
                {
                    if (fleet && !order.Hold) AssignTruck(site, line, best!, bestRoute);
                    buyer.Reserved += pay + fee;
                    buyer.Demand -= grams;
                    continue;
                }
            }
            Settle(g, buyer, best, bestRoute, grams, price, pay, fee, line);
        }
    }

    /// <summary>A route over full magistrals falls back to the off-road straight line.</summary>
    private Route Usable(Route route, Dir from, Dir to,bool imported=false) =>
        route.Roads.Length > 0 && RoadRoom(route,imported) == 0 ? MakeRoute(Weighted(from, to), 0, []) : route;

    private void Settle(int g, Buyer buyer, Seller? seller, Route route, long grams, long price, long pay, long fee, OrderLine? line = null)
    {
        var order = OrderFor(buyer, g, buyer.Kind == BuyerKind.Foreign ? pay + fee : State.Ledger.Balance(buyer.Account));
        long eta = Hour + route.Preparation + route.Hours + (seller == null ? Config.Galactic.DeliveryHours : 0);
        if (line == null)
        {
            if (order.Lines.Count == 0) State.Orders.Add(order);
            line = new OrderLine { SoldGood = g, SellerId = seller?.Id ?? 0, Grams = grams, UnitPrice = price, PricePaid = pay, Fee = fee };
            if (seller?.Firm is { } source)
                line.Lots = TakeStock(source.Stock, source.Lots, g, grams, l => Qualifies(l, g, order, eta));
            else if (seller?.Site is { } site) line.Lots = TakeSteel(site, grams);
            else if (seller?.Store is { } store)
                line.Lots = TakeStock(store.Hub.Stock, store.Hub.Lots, g, grams, l => Qualifies(l, g, order, eta));
            order.Lines.Add(line);
        }
        line.PaymentId = State.PaymentHistory!.NextId;
        long[] familyShares = [];
        int requested = order.Good;
        List<StockLot> cargo;
        if (seller is null)
        {
            Pay(buyer.Account, Ledger.Galaxy, pay, MoneyReason.Import, g, grams);
            cargo = [NewLot(g, grams, 0, 1000, pay)];
            State.ExternalInflow[g] = checked(State.ExternalInflow[g] + grams);
            State.ImportedToday[g] += grams;
            State.ImportSpendToday += pay;
        }
        else
        {
            Pay(buyer.Account, seller.Store != null ? Ledger.Transit : seller.Firm is null ? Ledger.ProjectAccount(seller.Id) : Ledger.EnterpriseAccount(seller.Id), pay,
                buyer.Kind == BuyerKind.Foreign ? MoneyReason.Export : MoneyReason.Sale, g, grams);
            if (seller.Firm is { } firm)
            {
                cargo = line.Lots;
                firm.SoldCostToday += LotCost(cargo);
                firm.RevenueToday += pay;
                firm.SoldToday[g] = checked(firm.SoldToday[g] + grams);
            }
            else cargo = line.Lots;
        }
        long carrier = line.TripId > 0 || route.Booking?.Public == true ? Ledger.Carrier : Ledger.Transit;
        if (buyer.Account == carrier) fee = line.Fee = 0;
        if (fee > 0)
        {
            line.FreightPaymentId = State.PaymentHistory!.NextId;
            Pay(buyer.Account, carrier, fee, MoneyReason.Haulage, g, grams);
            if (carrier == Ledger.Transit) CityById(route.Booking!.Hub)!.Hub.Revenue += fee;
            if (route.Booking is { Discount: > 0 } booking)
            {
                long grant = (long)((Int128)fee * booking.Discount / (1000 - booking.Discount));
                State.SubsidiesToday += PayUpTo(Ledger.Treasury, carrier, grant, MoneyReason.Subsidy);
            }
        }
        Reprice(cargo, checked(pay + fee));
        RecordDeal(order, grams, pay, fee);
        if (seller?.Firm?.Type == "refinery" && g == Fuel) State.Oil.FuelSales += pay;
        if (seller?.Firm?.Type == "oil-well") State.Oil.WellSales += pay;
        if (buyer.Kind == BuyerKind.Enterprise && Config.Goods[g].Id == "oil")
        {
            var stream = seller == null ? State.Oil.Import : State.Oil.Local;
            stream.Product += pay;
            stream.Freight += fee;
            stream.Ordered += grams;
        }
        foreach(var (road,hour) in Entries(route,seller is null))
            road.Entries[hour]=road.Entries.GetValueOrDefault(hour)+grams;
        long deliveredPerKg = (long)Math.Ceiling(price + route.CostPerKg);
        switch (buyer.Kind)
        {
            case BuyerKind.Hub:
            case BuyerKind.Warehouse:
                CityById(buyer.Id)!.Hub.Incoming[g] += grams;
                break;
            case BuyerKind.Depot:
                State.Fleet!.InTransit += grams;
                break;
            case BuyerKind.City:
            {
                var city = CityById(buyer.Id)!;
                familyShares = Charge(city, requested, grams, pay + fee);
                for (int i = 0; i < FamilyCount; i++) city.Families[i].Ordered[requested] += familyShares[i];
                city.Planned[requested] -= Math.Min(city.Planned[requested], grams);
                city.InTransit[requested] += grams;
                city.LastPrice[requested] = fee == 0 ? price : deliveredPerKg;
                city.SpentToday += pay + fee;
                break;
            }
            case BuyerKind.Enterprise:
            {
                var e = State.Enterprises.First(x => x.Id == buyer.Id);
                e.InTransit[requested] += grams;
                e.LastInputPrice[requested] = deliveredPerKg;
                e.CostsToday += pay + fee;
                break;
            }
            case BuyerKind.Project:
                State.Projects.First(x => x.Id == buyer.Id).SteelInTransit += grams;
                break;
        }
        buyer.Demand -= grams;
        State.TradedToday[g] += grams;
        State.TradedValueToday[g] = checked(State.TradedValueToday[g] + pay);
        var shipment = new Shipment
        {
            Id = NextId(), OrderId = order.Id, Need = requested, FamilyShares = familyShares, Good = g, Grams = grams, Lots = cargo, BuyerKind = buyer.Kind, BuyerId = buyer.Id,
            CarrierAccount = carrier, DepartHour = eta - route.Hours,
            Path = route.Legs,
            ArriveHour = eta,
            From = seller?.Position ?? Capital.Position, To = buyer.Position, ViaRoad = route.Roads.Length > 0, Galactic = seller is null
        };
        {
            line.LotIds = cargo.Select(l => l.Id).ToArray();
            line.State = LineState.Shipped;
            line.Lots = [];
            line.ShipmentId = shipment.Id;
            if (line.TripId != 0)
            {
                shipment.TripId = line.TripId;
                State.Fleet!.Trips.Single(t => t.Id == line.TripId).ShipmentId = shipment.Id;
            }
            line.ArrivalHour = shipment.ArriveHour;
            shipment.OrderLine = order.Lines.Count == 1 ? 1 : order.Lines.IndexOf(line) + 1;
        }
        if (route.Transfer != null) Board(shipment, route.Transfer, line);
        else ShipParts(shipment, route, line);
    }

    private void DeliverShipments()
    {
        foreach (var s in State.Shipments)
        {
            if (s.ArriveHour > State.Hour) continue;
            var order = OrderOf(s);
            var line = order.Lines[s.OrderLine - 1];
            int g = order.Good;
            long good = 0, losses = 0;
            var usable = new List<StockLot>();
            foreach (var lot in s.Lots)
            {
                if (Expired(lot, s.Good))
                {
                    Spoil(s.Good, lot.Grams);
                    losses += lot.Cost;
                    continue;
                }
                good += lot.Grams;
                if (s.Good == g) usable.Add(lot);
                else
                {
                    // A narrower product can be assigned to an explicitly compatible consumption class.
                    State.Reclassified[s.Good] -= lot.Grams;
                    State.Reclassified[g] += lot.Grams;
                    usable.Add(lot with { GoodId = Config.Goods[g].Id, Expires = BestBefore(lot, s.Good) });
                }
            }
            if (s.BuyerKind == BuyerKind.Enterprise && Config.Goods[g].Id == "oil")
            {
                var stream = s.Galactic ? State.Oil.Import : State.Oil.Local;
                stream.Received += good;
                stream.GramHours += checked(good * (Hour - order.PlacedHour));
            }
            line.ReceivedGrams += good;
            line.LostGrams += s.Grams - good;
            if (line.ReceivedGrams + line.LostGrams == line.Grams)
                line.State = line.LostGrams == 0 ? LineState.Received : LineState.WrittenOff;
            switch (s.BuyerKind)
            {
                case BuyerKind.Hub:
                case BuyerKind.Warehouse:
                    var hub = CityById(s.BuyerId)!.Hub;
                    hub.Incoming[g] -= s.Grams;
                    foreach (var lot in usable) AddStock(hub.Stock, hub.Lots, g, lot);
                    break;
                case BuyerKind.Depot:
                    var depot = State.Fleet!;
                    State.Oil.ToDepot += usable.Sum(l => l.DomesticFuel);
                    depot.InTransit -= s.Grams;
                    foreach (var lot in usable) AddStock(depot.Stock, depot.Lots, g, lot);
                    break;
                case BuyerKind.Foreign:
                    State.Neighbors[(int)s.BuyerId].ImportedKg += good / 1000;
                    State.Neighbors[(int)s.BuyerId].Imported[g] += good;
                    State.Consumed[g] += good;
                    break;
                case BuyerKind.City:
                    var c = CityById(s.BuyerId)!;
                    c.InTransit[g] -= s.Grams;
                    foreach (var lot in usable) AddStock(c.Stock, c.Lots, g, lot);
                    Receive(c, g, s.FamilyShares, good);
                    break;
                case BuyerKind.Enterprise:
                    var e = State.Enterprises.First(x => x.Id == s.BuyerId);
                    e.InTransit[g] -= s.Grams;
                    e.SpoilageCostToday += losses;
                    foreach (var lot in usable) AddStock(e.Stock, e.Lots, g, lot);
                    break;
                case BuyerKind.Project:
                    var p = State.Projects.First(x => x.Id == s.BuyerId);
                    p.SteelInTransit -= s.Grams;
                    p.SteelDelivered += good;
                    p.Lots.AddRange(usable);
                    break;
            }
        }
        State.Shipments.RemoveAll(s => s.ArriveHour <= State.Hour);
    }
}

public sealed partial class ColonyWorld
{
    /// <summary>Grams of a good the enterprise makes in one hour at full staff.</summary>
    private long HourlyOutput(Enterprise e, int good)
    {
        foreach (var output in types[e.Type].Outputs)
            if (Config.GoodIndex(output.Good) == good) return Math.Max(1, Kg(output.Kg) * e.Level / types[e.Type].CycleHours);
        return 0;
    }
}
