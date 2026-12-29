using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public enum LineKind { Monorail, Ferry }
public sealed record AccessView(long CityId, double ReachKm, int Blocks, int Level, int SpeedPermille);
public sealed record LineDesign(LineKind Kind, Dir A, Dir B, double Km);
public sealed class TransportLine
{
    public long Id { get; set; }
    public LineDesign Design { get; set; } = null!;
    public bool Closed { get; set; }
    public long GramsMoved { get; set; }
    public long FuelSpent { get; set; }
    public List<LineRun> Runs { get; set; } = [];
}
public sealed class LineRun
{
    public long Id { get; init; }
    public long Hub { get; init; }
    public long Start { get; init; }
    public long Depart { get; init; }
    public long Arrive { get; init; }
    public long Free { get; init; }
    public long Fuel { get; init; }
    public long Burned { get; set; }
    public long Grams { get; set; }
    public bool Reverse { get; init; }
    public List<long> Cargo { get; set; } = [];
}
internal sealed record TransferPlan(TransportLine Line, bool Reverse, long Start, long Board, long Depart, long Land, long Finish,
    long Sender, long Receiver, long FirstFuel, long LastFuel, long Power, long Share);
public sealed record LineView(long Id, LineKind Kind, Dir A, Dir B, int Queue, long WaitingKg, long MovedKg, long FuelKg, long Free, bool Closed);

public sealed partial class ColonyWorld
{
    private LineRules RulesFor(LineKind kind) => kind == LineKind.Monorail ? Config.Transport.Monorail : Config.Transport.Ferry;
    private readonly Dictionary<(Dir, Dir), bool> waterCache = new();
    public bool CrossesWater(Dir a, Dir b)
    {
        if (waterCache.TryGetValue((a, b), out bool wet)) return wet;
        double km = DistanceKm(a, b);
        int n = Math.Max(1, (int)Math.Ceiling(km / Config.Transport.SnapKm));
        for (int i = 0; i < n; i++)
            if (Terrain.At(Geography.Between(a, b, (i + .5) / n)).Water) return waterCache[(a, b)] = true;
        return waterCache[(a, b)] = false;
    }

    private bool WaterOn(Route path, Dir from, Dir to) => path.Legs.Length == 0 ? CrossesWater(from, to) :
        path.Legs.Any(l => l.Road == 0 && CrossesWater(l.From, l.To));

    private bool Serves(TransportLine line, Dir from, Dir to)
    {
        var d = line.Design;
        double reach = Config.City.CommuteKm;
        return DistanceKm(from, d.A) <= reach && DistanceKm(to, d.B) <= reach ||
            DistanceKm(from, d.B) <= reach && DistanceKm(to, d.A) <= reach;
    }

    public CommandResult BuildLine(long first, long second, LineKind kind)
    {
        var a = CityById(first);
        Dir? b = CityById(second)?.Position ?? State.Projects.FirstOrDefault(p =>
            p.Kind == ProjectKind.City && !p.Cancelled && p.Id == second)?.Position;
        if (a == null || b == null || !Enum.IsDefined(kind) || first == second)
            return CommandResult.Fail("Выберите два разных терминала.");
        bool water = CrossesWater(a.Position, b.Value);
        if (water != (kind == LineKind.Ferry))
            return CommandResult.Fail(water ? "Через открытую воду нужна переправа." : "Переправа требует водного участка.");
        double km = DistanceKm(a.Position, b.Value);
        if (km > Config.Transport.MaxRoadKm) return CommandResult.Fail("Слишком длинная линия.");
        var design = new LineDesign(kind, a.Position, b.Value, km);
        bool Same(LineDesign d) => d.Kind == kind && (d.A == design.A && d.B == design.B || d.B == design.A && d.A == design.B);
        if (State.Lines.Any(l => Same(l.Design)) || State.Projects.Any(p => !p.Cancelled && p.Line != null && Same(p.Line)))
            return CommandResult.Fail("Линия уже заказана.");
        var rule = RulesFor(kind);
        string name = kind == LineKind.Monorail ? "Монорельс" : "Переправа";
        long cost = Credits(2 * rule.TerminalCost + (long)Math.Ceiling(km * rule.CostPerKm));
        long steelKg = (long)Math.Ceiling(km * rule.SteelKgPerKm);
        int hours = (int)Math.Ceiling(km * Config.Transport.RoadBuildHoursPer100Km / 100);
        var result = StartProject(ProjectKind.Road, "line", $"{name} {km:0} км", Owner.State,
            a.Position, b.Value, null, cost, a.Id, Kg(steelKg), Math.Max(1, hours), 0);
        if (result.Ok) State.Projects[^1].Line = design;
        return result;
    }

    private void OpenLine(LineDesign design) => State.Lines.Add(new TransportLine { Id = NextId(), Design = design });

    public CommandResult SetLineOpen(long id, bool open)
    {
        var line = State.Lines.FirstOrDefault(l => l.Id == id);
        if (line == null || line.Closed != open) return CommandResult.Fail("Изменение не требуется.");
        line.Closed = !open;
        return new(true, open ? "Терминалы открыты." : "Приём новых грузов остановлен.");
    }

    private long AvailableFuel(City city) => city.Hub.Stock[Fuel] - city.Hub.Runs.Sum(t => t.Held()) -
        State.Lines.Sum(l => l.Runs.Where(r => r.Hub == city.Id).Sum(r => r.Fuel - r.Burned));

    private Route? QuoteFreight(Buyer buyer, Seller? seller, int g, Route path, GoodsOrder order)
    {
        var a = seller?.Position ?? Capital.Position;
        var b = buyer.Position;
        if (buyer.Kind == BuyerKind.Hub && seller == null) return path;
        var source = CityById(seller?.CityId ?? Capital.Id)!;
        bool water = WaterOn(path, a, b) || WaterOn(RouteFor(source.Position, a), source.Position, a) || WaterOn(RouteFor(b, source.Position), b, source.Position);
        Route? best = null;
        if (!water) best = QuoteGround(buyer, seller, g, path, order);
        else order.Wait = SupplyWait.Crossing;
        if (buyer.Kind == BuyerKind.Foreign) return best;
        foreach (var l in State.Lines)
        {
            if (l.Closed || !Serves(l, a, b)) continue;
            var alternative = TransferQuote(l, source, a, b, order, seller == null ? Config.Galactic.DeliveryHours : 0);
            if (alternative == null) continue;
            if (best == null || (buyer.Policy == Procurement.Fastest ?
                alternative.Preparation + alternative.Hours < best.Preparation + best.Hours :
                alternative.CostPerKg < best.CostPerKg)) best = alternative;
        }
        return best;
    }

    private Route? TransferQuote(TransportLine l, City home, Dir a, Dir b, GoodsOrder order, int lead)
    {
        var d = l.Design;
        var r = RulesFor(d.Kind);
        bool reverse = DistanceKm(a, d.B) < DistanceKm(a, d.A);
        var first = reverse ? d.B : d.A;
        var last = reverse ? d.A : d.B;
        var target = NearestCity(last)!;
        // A terminal at a future settlement can receive materials on site, but has no local trucks yet.
        if (DistanceKm(home.Position, first) > Config.Transport.SnapKm ||
            DistanceKm(target.Position, last) > Config.Transport.SnapKm && DistanceKm(last, b) > .001 ||
            CrossesWater(a, first) || CrossesWater(last, b)) return null;
        var inbound = LocalAccess(home, MakeRoute(Weighted(a, first), 0, []));
        var outbound = LocalAccess(target, MakeRoute(Weighted(last, b), 0, []));
        int startHours = inbound.OffroadKm < .001 ? 0 : inbound.Hours;
        int endHours = outbound.OffroadKm < .001 ? 0 : outbound.Hours;
        long start = Hour + lead + startHours + Trucks.HandlingHours;
        long board = start + startHours;
        long desired = board + r.TransferHours;
        int duration = Math.Max(1, (int)Math.Ceiling(d.Km / r.Kmh));
        var shared = l.Runs.FirstOrDefault(x => x.Reverse == reverse && x.Depart >= desired && x.Grams < Kg(r.CapacityKg));
        // The vehicle is based at A. A reverse trip needs the empty A → B leg before boarding.
        long ready = Math.Max(desired, (l.Runs.LastOrDefault()?.Free ?? Hour) + (reverse ? duration : 0));
        long depart = shared?.Depart ?? ((ready + r.PeriodHours - 1) / r.PeriodHours * r.PeriodHours);
        long land = depart + duration;
        long finish = land + r.TransferHours + endHours;
        long room = Math.Min(Kg(Trucks.PayloadKg), Kg(r.CapacityKg) - (shared?.Grams ?? 0));
        if (depart - desired > Config.Market.InputStockHours || room <= 0)
        { order.Wait = SupplyWait.Terminal; return null; }
        room = Math.Min(room, Math.Min(RampLeft(home.Hub, board), RampLeft(target.Hub, land)));
        if (room == 0) { order.Wait = SupplyWait.Ramp; return null; }
        long f = FuelFor(inbound), e = FuelFor(outbound);
        long power = shared == null ? (long)Math.Ceiling(d.Km * 2 * r.FuelGPerKm) : 0;
        if (AvailableFuel(home) < 2 * f + power + (home == target ? 2 * e : 0) || AvailableFuel(target) < 2 * e)
        { order.Wait = SupplyWait.Fuel; return null; }
        int Free(City city) => Math.Min(city.Hub.Trucks - city.Hub.Workshop.Count, city.Hub.Drivers) - city.Hub.Runs.Count;
        if (Free(home) < (f > 0 ? 1 : 0) + (target == home && e > 0 ? 1 : 0) || e > 0 && Free(target) <= 0)
        { order.Wait = SupplyWait.Truck; return null; }
        var plan = new TransferPlan(l, reverse, start, board, depart, land, finish, home.Id, target.Id, f, e, power, shared?.Id ?? 0);
        var booking = new FreightBooking(home.Id, target.Id, (int)(start - Hour - lead), startHours, endHours,
            f, power, e, [], room, false, false, 0, 0);
        double rate = inbound.CostPerKg * home.Hub.RatePermille / 1000 + outbound.CostPerKg * target.Hub.RatePermille / 1000 + d.Km * r.Tariff / 1000;
        return new Route(inbound.OffroadKm + outbound.OffroadKm, 0, [], (int)(finish - start), rate)
        {
            Transfer = plan, Booking = booking, Legs = [
                new(a, first, 0, board - start, 0), new(first, first, board - start, depart - start, 0),
                new(first, last, depart - start, land - start, -l.Id), new(last, last, land - start, land - start + r.TransferHours, 0),
                new(last, b, land - start + r.TransferHours, finish - start, 0)]
        };
    }

    private void Board(Shipment s, TransferPlan p, OrderLine row)
    {
        var line = p.Line;
        var r = RulesFor(line.Design.Kind);
        var run = line.Runs.FirstOrDefault(x => x.Id == p.Share);
        if (run == null)
        {
            long leg = p.Land - p.Depart;
            run = new LineRun { Id = NextId(), Depart = p.Depart, Arrive = p.Land, Hub = p.Sender, Fuel = p.Power,
                Start = p.Depart - (p.Reverse ? leg : 0), Free = p.Land + 2 * r.TransferHours + (p.Reverse ? 0 : leg),
                Reverse = p.Reverse };
            line.Runs.Add(run);
        }
        run.Cargo.Add(s.Id);
        run.Grams += s.Grams;
        var a = CityById(p.Sender)!;
        var b = CityById(p.Receiver)!;
        BookRamp(a.Hub, p.Board, s.Grams);
        BookRamp(b.Hub, p.Land, s.Grams);
        s.LineId = line.Id;
        s.TripId = run.Id;
        long Feed(City city, Dir from, Dir to, long start, long depart, long end, long go, long back)
        {
            if (go + back == 0) return 0;
            long id = NextId();
            city.Hub.Runs.Add(new HaulRun { Id = id, Start = start, Pickup = Math.Max(start, depart - Trucks.HandlingHours), Depart = depart,
                Arrival = end, Return = end + Trucks.HandlingHours, Free = end + Trucks.HandlingHours + (back > 0 ? end - depart : 0),
                From = from, To = to, AccessFuel = go, CargoFuel = go + back, BackFuel = back, Load = s.Grams,
                Feeder = true, Manifest = [s.Id], Good = s.Good });
            return id;
        }
        s.FeederIn = Feed(a, s.From, s.Path[0].To, p.Start - Trucks.HandlingHours - (p.Board - p.Start), p.Start, p.Board, p.FirstFuel, 0);
        s.FeederOut = Feed(b, s.Path[^1].From, s.To, p.Land, p.Land + r.TransferHours, p.Finish, 0, p.LastFuel);
        row.Shipments.Add(s.Id);
        State.Shipments.Add(s);
    }

    private void AdvanceLines()
    {
        foreach (var l in State.Lines)
        {
            foreach (var trip in l.Runs)
            {
                if (Hour == trip.Arrive) l.GramsMoved += trip.Grams;
                long burn = FuelUsed(trip.Fuel, trip.Start, trip.Free) - trip.Burned;
                if (burn <= 0) continue;
                var h = CityById(trip.Hub)!.Hub;
                h.OperatingCost += LotCost(TakeStock(h.Stock, h.Lots, Fuel, burn));
                trip.Burned += burn;
                l.FuelSpent += burn;
                State.Consumed[Fuel] += burn;
            }
            l.Runs.RemoveAll(t => t.Free <= Hour);
        }
    }

    private LineView[] LinesPicture() => State.Lines.Select(l =>
    {
        var waiting = l.Runs.Where(t => t.Depart > Hour).ToArray();
        return new LineView(l.Id, l.Design.Kind, l.Design.A, l.Design.B, waiting.Sum(t => t.Cargo.Count),
            waiting.Sum(t => t.Grams) / 1000, l.GramsMoved / 1000, l.FuelSpent / 1000, l.Runs.LastOrDefault()?.Free ?? Hour, l.Closed);
    }).ToArray();

    private void CheckLines()
    {
        foreach (var line in State.Lines)
        {
            long free = 0;
            foreach (var t in line.Runs)
            {
                if (t.Start < free || t.Depart < t.Start || t.Arrive <= t.Depart || t.Free < t.Arrive || t.Grams <= 0 ||
                    t.Grams > Kg(RulesFor(line.Design.Kind).CapacityKg) || t.Burned > t.Fuel ||
                    t.Arrive > Hour && t.Cargo.Sum(id => State.Shipments.Single(s => s.Id == id && s.TripId == t.Id).Grams) != t.Grams)
                    throw new InvalidOperationException("Invalid terminal schedule.");
                free = t.Free;
            }
        }
    }
}
