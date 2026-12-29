using System;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed record RoadEstimate(string Error, double Km = 0, int Bridges = 0, long SteelKg = 0, int Hours = 0,
    long Work = 0, long Steel = 0, int? OldHours = null, int NewHours = 0, long Before = 0, long After = 0,
    long ServedKg = 0, long ExcessKg = 0, long PerTonne = 0, long Service = 0);
public sealed record RoadRepair(long WorkCost, long SteelKg, int Hours, long Escrow);
public sealed record RoadAccess(int Bridges, bool Damaged, bool Closed, int ConditionPermille, long ClearAt, long BookedKg, long? RepairId,
    RoadRepair Repair, int DirectHours, long DirectFee, int? DetourHours, long? DetourFee);

public sealed partial class ColonyWorld
{
    private long ServiceMass => Kg(Config.Transport.RoadCapacityKgPerHour) * Config.Transport.ServiceFullHours;

    private void RecordRoadUse(Road road, long grams)
    {
        road.FlowToday += grams;
        road.WearGrams += Math.Min(grams, ServiceMass - road.WearGrams);
        if (road.Closed || road.WearGrams < ServiceMass) return;
        road.Closed = true;
        NetworkChanged();
        Log($"Магистраль №{road.Id} исчерпала ресурс и закрыта для новых рейсов.");
    }

    private Project? RepairFor(Road road) =>
        State.Projects.FirstOrDefault(p => p.RepairRoadId == road.Id && !p.Cancelled);

    // Stop taking new bookings immediately. A paid journey retains its reserved entry and
    // cannot strand a cargo between nodes. Empty trips retain the route promised at pickup.
    private long ClearAt(Road road)
    {
        long clear = Hour;
        foreach (var s in State.Shipments)
            foreach (var leg in s.Path)
                if (leg.Road == road.Id) clear = Math.Max(clear, s.DepartHour + (long)Math.Ceiling(leg.End));
        if (State.Fleet is { } depot)
            foreach (var t in depot.Trips)
            {
                if (t.PickupRoads.Contains(road.Id))
                    clear = Math.Max(clear, t.Aborted ? t.Free : t.ShipmentId == 0 ? t.Depart : t.Pickup);
                if (!t.Aborted && t.ReturnRoads.Contains(road.Id)) clear = Math.Max(clear, t.Free);
            }
        foreach (var t in State.Cities.SelectMany(c => c.Hub.Runs))
            if (t.EmptyRoads.Contains(road.Id)) clear = Math.Max(clear, t.Free);
        return clear;
    }

    public CommandResult SetRoadOpen(long id, bool open)
    {
        var road = State.Roads.FirstOrDefault(r => r.Id == id);
        if (road is null) return CommandResult.Fail("Магистраль не найдена.");
        if (RepairFor(road) != null) return CommandResult.Fail("На участке идёт ремонт.");
        if (open && (road.Damaged || road.WearGrams >= ServiceMass)) return CommandResult.Fail("Сначала отремонтируйте участок.");
        if (open == !road.Closed) return CommandResult.Fail("Участок уже в этом состоянии.");
        road.Closed = !open;
        NetworkChanged();
        string message = open ? $"Магистраль №{id} открыта." : $"Магистраль №{id} закрыта для новых рейсов.";
        Log(message);
        return new(true, message);
    }

    private RoadRepair QuoteRepair(Road road)
    {
        var t = Config.Transport;
        double km = (road.WorkKm > 0 ? road.WorkKm : road.LengthKm) * t.RepairPermille / 1000;
        long cost = Credits((long)Math.Ceiling(km * t.RoadCostPerKm));
        long material = (long)Math.Ceiling(km * t.RoadSteelKgPerKm);
        int hours = Math.Max(1, (int)Math.Ceiling(km / 100 * t.RoadBuildHoursPer100Km));
        return new RoadRepair(cost, material, hours, cost + Value(Kg(material), State.MarketPrice[steel]) * 3 / 2);
    }

    public CommandResult RepairRoad(long id)
    {
        var road = State.Roads.FirstOrDefault(r => r.Id == id);
        if (road is not { Closed: true }) return CommandResult.Fail("Сначала закройте участок.");
        if (RepairFor(road) != null) return CommandResult.Fail("Ремонт уже заказан.");
        if (ClearAt(road) > Hour || road.Entries.Count > 0) return CommandResult.Fail("Дождитесь прохода согласованных рейсов.");
        var a = Node(road.A).Position;
        var q = QuoteRepair(road);
        var result = StartProject(ProjectKind.Road, "road-repair", $"Ремонт магистрали №{id}", Owner.State,
            a, Node(road.B).Position, null, q.WorkCost, NearestCity(a)!.Id, Kg(q.SteelKg), q.Hours, 0);
        if (result.Ok) State.Projects[^1].RepairRoadId = road.Id;
        return result;
    }

    private void FinishRepair(long id)
    {
        var road = State.Roads.Single(r => r.Id == id);
        road.Damaged = false;
        road.WearGrams = 0;
        road.Closed = false;
        NetworkChanged();
    }

    private RoadAccess RoadStatus(Road r)
    {
        Route? detour = r.Closed ? RouteFor(Node(r.A).Position, Node(r.B).Position) : null;
        if (detour != null && WaterOn(detour, Node(r.A).Position, Node(r.B).Position)) detour = null;
        var normal = MakeRoute(0, r.LengthKm, [r.Id]);
        int condition = 1000 - (int)((Int128)r.WearGrams * 1000 / ServiceMass);
        return new RoadAccess(r.Bridges, r.Damaged, r.Closed, condition, r.Closed ? ClearAt(r) : Hour,
            r.Entries.Values.Sum() / 1000, RepairFor(r)?.Id, QuoteRepair(r), normal.Hours, TransportFee(1_000_000, normal),
            detour?.Hours, detour == null ? null : TransportFee(1_000_000, detour));
    }

    private void CheckRoads()
    {
        foreach (var r in State.Roads)
            if (r.WearGrams < 0 || r.WearGrams > ServiceMass || (!r.Closed && (r.Damaged || r.WearGrams >= ServiceMass)) ||
                r.WorkKm < 0 || !double.IsFinite(r.WorkKm))
                throw new InvalidOperationException("Invalid road wear.");
        foreach (var repairs in State.Projects.Where(p => p.RepairRoadId != 0 && !p.Cancelled).GroupBy(p => p.RepairRoadId))
            if (repairs.Count() != 1 || repairs.First().Kind != ProjectKind.Road ||
                !State.Roads.Any(r => r.Id == repairs.Key && r.Closed && r.Entries.Count == 0 && ClearAt(r) <= Hour))
                throw new InvalidOperationException("Repair requires a closed and clear road.");
    }
}
