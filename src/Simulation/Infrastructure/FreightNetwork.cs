using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;

namespace Ultfront.Simulation.Infrastructure;

/// <summary>All freight mass is integer grams; time is integer game hours.</summary>
public sealed record RegionalNode(string Id, long StorageGrams, long ThroughputGramsPerHour);
public sealed record TransportLink(string Id, string From, string To, string CarrierId,
    long CapacityGrams, long ThroughputGramsPerHour, int DurationHours, long Cost,
    long FuelUnitsPerDeparture, bool MaintenanceAvailable = true, bool Closed = false,
    int ExtraDelayHours = 0);
public sealed record CargoRequest(string Id, string ExternalLotId, string? ContractId,
    string OwnerId, string CommodityId, string Origin, string Destination, long Grams);
public enum ShipmentStatus { Queued, InTransit, Delivered, Released, Lost }
public sealed record CargoLoss(long Hour, long Grams, string Reason);
public sealed record ShipmentState(CargoRequest Request, ImmutableArray<string> Route,
    int LegIndex, string CurrentNode, ShipmentStatus Status, long CargoGrams, long LostGrams,
    long QueuedHour, long? DepartureHour, long? DueHour, long? DeliveryHour,
    ImmutableArray<CargoLoss> Losses);
public sealed record CargoReceipt(string RequestId, string ExternalLotId, string? ContractId,
    string OwnerId, string CommodityId, string NodeId, long Grams, long DeliveryHour);
public sealed record CarrierFuel(string CarrierId, long Units);
public sealed record NodeOccupancy(string NodeId, long StoredGrams, long ReservedIncomingGrams);
public sealed record FreightState(long CurrentHour, ImmutableArray<RegionalNode> Nodes,
    ImmutableArray<TransportLink> Links, ImmutableArray<CarrierFuel> Fuel,
    ImmutableArray<ShipmentState> Shipments);
public sealed record RoutePlan(ImmutableArray<string> LinkIds, Int128 Cost, long DurationHours);

/// <summary>
/// Deterministic whole-consignment freight scheduler. The caller must escrow the external lot
/// before Queue; this engine never creates inventory. Delivered cargo remains stored until ReleaseDelivery.
/// </summary>
public sealed class FreightNetwork
{
    private readonly SortedDictionary<string, RegionalNode> nodes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, TransportLink> links = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> fuel = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, ShipmentState> shipments = new(StringComparer.Ordinal);
    public long CurrentHour { get; private set; }

    public FreightNetwork(IEnumerable<RegionalNode> nodes, IEnumerable<TransportLink> links)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(links);
        foreach (var n in nodes)
        {
            ArgumentNullException.ThrowIfNull(n);
            ValidId(n.Id);
            if (n.StorageGrams <= 0 || n.ThroughputGramsPerHour <= 0 || !this.nodes.TryAdd(n.Id, n))
                throw new ArgumentException("Invalid or duplicate regional node.");
        }
        if (this.nodes.Count is < 1 or > 32) throw new ArgumentException("Expected 1..32 nodes.");
        foreach (var e in links)
        {
            ArgumentNullException.ThrowIfNull(e);
            ValidId(e.Id); ValidId(e.CarrierId);
            if (!this.nodes.ContainsKey(e.From) || !this.nodes.ContainsKey(e.To) || e.From == e.To ||
                e.CapacityGrams <= 0 || e.ThroughputGramsPerHour <= 0 || e.DurationHours <= 0 ||
                e.Cost < 0 || e.FuelUnitsPerDeparture < 0 || e.ExtraDelayHours < 0 || !this.links.TryAdd(e.Id, e))
                throw new ArgumentException("Invalid or duplicate transport link.");
            fuel.TryAdd(e.CarrierId, 0);
        }
        if (this.links.Count > 128) throw new ArgumentException("At most 128 links supported.");
    }

    internal static void ValidId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An identifier must be nonblank.");
    }

    public static long KilogramsToGrams(long kilograms)
    {
        if (kilograms < 0) throw new ArgumentOutOfRangeException(nameof(kilograms));
        return checked(kilograms * 1000);
    }

    public void SupplyFuel(string carrierId, long units)
    {
        if (units <= 0) throw new ArgumentOutOfRangeException(nameof(units));
        if (!fuel.TryGetValue(carrierId, out var available)) throw new ArgumentException("Unknown carrier.");
        fuel[carrierId] = checked(available + units);
    }

    public void SetLinkAvailability(string linkId, bool closed, bool maintenanceAvailable, int extraDelayHours = 0)
    {
        if (extraDelayHours < 0) throw new ArgumentOutOfRangeException(nameof(extraDelayHours));
        var e = links[linkId];
        links[linkId] = e with { Closed = closed, MaintenanceAvailable = maintenanceAvailable, ExtraDelayHours = extraDelayHours };
    }

    /// <summary>Exhaustive simple-path search, bounded to 100,000 explored links; throws rather than silently returning a suboptimal plan.</summary>
    public RoutePlan? PlanRoute(string origin, string destination, long grams)
    {
        if (!nodes.ContainsKey(origin) || !nodes.ContainsKey(destination) || origin == destination || grams <= 0)
            throw new ArgumentException("Invalid route endpoints or mass.");
        RoutePlan? best = null;
        var visited = new HashSet<string>(StringComparer.Ordinal) { origin };
        var path = new List<string>();
        var budget = 100_000;
        void Search(string at, Int128 cost, long duration)
        {
            if (at == destination)
            {
                var candidate = new RoutePlan(path.ToImmutableArray(), cost, duration);
                if (best is null || Compare(candidate, best) < 0) best = candidate;
                return;
            }
            foreach (var e in links.Values.Where(e => e.From == at))
            {
                if (--budget < 0) throw new InvalidOperationException("Route search budget exceeded.");
                if (e.Closed || !e.MaintenanceAvailable || visited.Contains(e.To) ||
                    grams > e.CapacityGrams || grams > e.ThroughputGramsPerHour ||
                    grams > nodes[e.From].ThroughputGramsPerHour || grams > nodes[e.To].ThroughputGramsPerHour ||
                    grams > nodes[e.From].StorageGrams || grams > nodes[e.To].StorageGrams) continue;
                visited.Add(e.To); path.Add(e.Id);
                Search(e.To, checked(cost + e.Cost), checked(duration + e.DurationHours + e.ExtraDelayHours));
                path.RemoveAt(path.Count - 1); visited.Remove(e.To);
            }
        }
        Search(origin, 0, 0);
        return best;
    }

    private static int Compare(RoutePlan a, RoutePlan b)
    {
        var c = a.Cost.CompareTo(b.Cost);
        if (c != 0) return c;
        c = a.DurationHours.CompareTo(b.DurationHours);
        if (c != 0) return c;
        for (var i = 0; i < Math.Min(a.LinkIds.Length, b.LinkIds.Length); i++)
        {
            c = StringComparer.Ordinal.Compare(a.LinkIds[i], b.LinkIds[i]);
            if (c != 0) return c;
        }
        return a.LinkIds.Length.CompareTo(b.LinkIds.Length);
    }

    public ShipmentState Queue(CargoRequest request)
    {
        ValidateRequest(request);
        if (shipments.ContainsKey(request.Id)) throw new ArgumentException("Duplicate request ID.");
        var route = PlanRoute(request.Origin, request.Destination, request.Grams)
            ?? throw new InvalidOperationException("No feasible route.");
        if (Occupied(request.Origin) + request.Grams > nodes[request.Origin].StorageGrams)
            throw new InvalidOperationException("Origin storage full; cargo was not accepted.");
        var shipment = new ShipmentState(request, route.LinkIds, 0, request.Origin, ShipmentStatus.Queued,
            request.Grams, 0, CurrentHour, null, null, null, ImmutableArray<CargoLoss>.Empty);
        shipments.Add(request.Id, shipment);
        return shipment;
    }

    private void ValidateRequest(CargoRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        ValidId(r.Id); ValidId(r.ExternalLotId); ValidId(r.OwnerId); ValidId(r.CommodityId);
        if (r.ContractId is not null) ValidId(r.ContractId);
        if (r.Grams <= 0 || r.Origin == r.Destination || !nodes.ContainsKey(r.Origin) || !nodes.ContainsKey(r.Destination))
            throw new ArgumentException("Invalid cargo request.");
    }

    private IEnumerable<ShipmentState> Ordered() => shipments.Values.OrderBy(s => s.QueuedHour)
        .ThenBy(s => s.Request.Id, StringComparer.Ordinal);
    private Int128 Occupied(string node) => Stored(node) + Reserved(node);
    private Int128 Stored(string node) => Sum(shipments.Values.Where(s =>
        s.CurrentNode == node && s.Status is ShipmentStatus.Queued or ShipmentStatus.Delivered).Select(s => s.CargoGrams));
    private Int128 Reserved(string node) => Sum(shipments.Values.Where(s => s.Status == ShipmentStatus.InTransit &&
        links[s.Route[s.LegIndex]].To == node).Select(s => s.CargoGrams));
    internal static Int128 Sum(IEnumerable<long> values)
    {
        Int128 sum = 0;
        foreach (var value in values) sum = checked(sum + value);
        return sum;
    }

    public ImmutableArray<NodeOccupancy> GetOccupancy() => nodes.Keys.Select(id =>
        new NodeOccupancy(id, checked((long)Stored(id)), checked((long)Reserved(id)))).ToImmutableArray();

    /// <summary>Processes complete hours, arrivals before departures. Queue order is queued hour then ordinal request ID.</summary>
    public void AdvanceTo(long gameHour)
    {
        if (gameHour < CurrentHour) throw new ArgumentOutOfRangeException(nameof(gameHour));
        while (CurrentHour < gameHour)
        {
            CurrentHour = checked(CurrentHour + 1);
            var nodeUsed = nodes.Keys.ToDictionary(id => id, _ => (Int128)0, StringComparer.Ordinal);
            var edgeUsed = links.Keys.ToDictionary(id => id, _ => (Int128)0, StringComparer.Ordinal);
            foreach (var s in Ordered().ToArray())
            {
                if (s.Status != ShipmentStatus.InTransit || s.DueHour > CurrentHour) continue;
                var e = links[s.Route[s.LegIndex]];
                if (e.Closed || !e.MaintenanceAvailable || nodeUsed[e.To] + s.CargoGrams > nodes[e.To].ThroughputGramsPerHour) continue;
                nodeUsed[e.To] = checked(nodeUsed[e.To] + s.CargoGrams);
                var delivered = s.LegIndex + 1 == s.Route.Length;
                shipments[s.Request.Id] = s with { CurrentNode = e.To, LegIndex = s.LegIndex + 1,
                    Status = delivered ? ShipmentStatus.Delivered : ShipmentStatus.Queued,
                    DueHour = null, DeliveryHour = delivered ? CurrentHour : null };
            }
            foreach (var s in Ordered().ToArray())
            {
                if (s.Status != ShipmentStatus.Queued) continue;
                var e = links[s.Route[s.LegIndex]];
                var inFlight = Sum(shipments.Values.Where(x => x.Status == ShipmentStatus.InTransit &&
                    x.Route[x.LegIndex] == e.Id).Select(x => x.CargoGrams));
                if (e.Closed || !e.MaintenanceAvailable || fuel[e.CarrierId] < e.FuelUnitsPerDeparture ||
                    inFlight + s.CargoGrams > e.CapacityGrams ||
                    edgeUsed[e.Id] + s.CargoGrams > e.ThroughputGramsPerHour ||
                    nodeUsed[e.From] + s.CargoGrams > nodes[e.From].ThroughputGramsPerHour ||
                    Occupied(e.To) + s.CargoGrams > nodes[e.To].StorageGrams) continue;
                // Calculate before consuming resources, so timestamp overflow cannot consume fuel.
                var due = checked(CurrentHour + e.DurationHours + e.ExtraDelayHours);
                fuel[e.CarrierId] -= e.FuelUnitsPerDeparture;
                edgeUsed[e.Id] = checked(edgeUsed[e.Id] + s.CargoGrams);
                nodeUsed[e.From] = checked(nodeUsed[e.From] + s.CargoGrams);
                shipments[s.Request.Id] = s with { Status = ShipmentStatus.InTransit,
                    DepartureHour = s.DepartureHour ?? CurrentHour, DueHour = due };
            }
        }
    }

    public void DelayShipment(string requestId, int hours)
    {
        var s = shipments[requestId];
        if (hours <= 0 || s.Status != ShipmentStatus.InTransit) throw new ArgumentException("A positive in-transit delay is required.");
        shipments[requestId] = s with { DueHour = checked(Math.Max(s.DueHour!.Value, CurrentHour) + hours) };
    }

    public void ReportLoss(string requestId, long grams, string reason)
    {
        ValidId(reason);
        var s = shipments[requestId];
        if (s.Status is ShipmentStatus.Released or ShipmentStatus.Lost || grams <= 0 || grams > s.CargoGrams)
            throw new ArgumentException("Invalid cargo loss.");
        var all = grams == s.CargoGrams;
        shipments[requestId] = s with { CargoGrams = s.CargoGrams - grams, LostGrams = checked(s.LostGrams + grams),
            Status = all ? ShipmentStatus.Lost : s.Status, DueHour = all ? null : s.DueHour,
            Losses = s.Losses.Add(new CargoLoss(CurrentHour, grams, reason)) };
    }

    public CargoReceipt ReleaseDelivery(string requestId)
    {
        var s = shipments[requestId];
        if (s.Status != ShipmentStatus.Delivered) throw new InvalidOperationException("Cargo is not awaiting collection.");
        shipments[requestId] = s with { Status = ShipmentStatus.Released };
        return new CargoReceipt(s.Request.Id, s.Request.ExternalLotId, s.Request.ContractId, s.Request.OwnerId,
            s.Request.CommodityId, s.CurrentNode, s.CargoGrams, s.DeliveryHour!.Value);
    }

    public FreightState ExportState() => new(CurrentHour, nodes.Values.ToImmutableArray(), links.Values.ToImmutableArray(),
        fuel.Select(f => new CarrierFuel(f.Key, f.Value)).ToImmutableArray(), shipments.Values.ToImmutableArray());

    public static FreightNetwork Restore(FreightState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.CurrentHour < 0 || state.Nodes.IsDefault || state.Links.IsDefault || state.Fuel.IsDefault || state.Shipments.IsDefault)
            throw new ArgumentException("Invalid freight state.");
        var result = new FreightNetwork(state.Nodes, state.Links) { CurrentHour = state.CurrentHour };
        var carriers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in state.Fuel)
        {
            ArgumentNullException.ThrowIfNull(f);
            if (!result.fuel.ContainsKey(f.CarrierId) || f.Units < 0 || !carriers.Add(f.CarrierId)) throw new ArgumentException("Invalid carrier fuel.");
            result.fuel[f.CarrierId] = f.Units;
        }
        if (carriers.Count != result.fuel.Count) throw new ArgumentException("Missing carrier fuel.");
        foreach (var s in state.Shipments)
        {
            ArgumentNullException.ThrowIfNull(s);
            result.ValidateRequest(s.Request);
            if (!Enum.IsDefined(s.Status) || s.Route.IsDefaultOrEmpty || s.Losses.IsDefault ||
                s.CargoGrams < 0 || s.LostGrams < 0 || checked((Int128)s.CargoGrams + s.LostGrams) != s.Request.Grams ||
                s.QueuedHour < 0 || s.QueuedHour > state.CurrentHour || s.LegIndex < 0 || s.LegIndex > s.Route.Length ||
                !result.nodes.ContainsKey(s.CurrentNode) || !result.shipments.TryAdd(s.Request.Id, s))
                throw new ArgumentException("Invalid shipment accounting.");
            var at = s.Request.Origin;
            var visited = new HashSet<string>(StringComparer.Ordinal) { at };
            for (var i = 0; i < s.Route.Length; i++)
            {
                if (!result.links.TryGetValue(s.Route[i], out var edge) || edge.From != at || !visited.Add(edge.To) ||
                    s.Request.Grams > edge.CapacityGrams || s.Request.Grams > edge.ThroughputGramsPerHour ||
                    s.Request.Grams > result.nodes[edge.From].ThroughputGramsPerHour ||
                    s.Request.Grams > result.nodes[edge.To].ThroughputGramsPerHour ||
                    s.Request.Grams > result.nodes[edge.From].StorageGrams || s.Request.Grams > result.nodes[edge.To].StorageGrams)
                    throw new ArgumentException("Invalid shipment route.");
                at = edge.To;
            }
            var expectedNode = s.LegIndex == 0 ? s.Request.Origin : result.links[s.Route[s.LegIndex - 1]].To;
            var completedDuration = Sum(s.Route.Take(s.LegIndex).Select(id => (long)result.links[id].DurationHours));
            var minimumCompletedHour = checked((Int128)(s.DepartureHour ?? 0) + completedDuration);
            var minimumDueHour = s.LegIndex < s.Route.Length
                ? checked(minimumCompletedHour + result.links[s.Route[s.LegIndex]].DurationHours) : minimumCompletedHour;
            if ((s.DepartureHour.HasValue && minimumCompletedHour > state.CurrentHour) ||
                (s.DueHour.HasValue && s.DueHour.Value < minimumDueHour) ||
                (s.DeliveryHour.HasValue && s.DeliveryHour.Value < minimumCompletedHour))
                throw new ArgumentException("Shipment timestamps violate minimum travel duration.");
            if (at != s.Request.Destination || s.CurrentNode != expectedNode ||
                (s.DepartureHour.HasValue && (s.DepartureHour <= s.QueuedHour || s.DepartureHour > state.CurrentHour)) ||
                (s.LegIndex > 0 && !s.DepartureHour.HasValue) ||
                (s.DeliveryHour.HasValue && (!s.DepartureHour.HasValue || s.DeliveryHour <= s.DepartureHour || s.DeliveryHour > state.CurrentHour)) ||
                (s.Status == ShipmentStatus.InTransit && (s.LegIndex >= s.Route.Length || !s.DepartureHour.HasValue || !s.DueHour.HasValue || s.DueHour <= s.DepartureHour)) ||
                (s.Status != ShipmentStatus.InTransit && s.DueHour.HasValue) ||
                (s.Status == ShipmentStatus.Queued && (s.LegIndex >= s.Route.Length || s.DeliveryHour.HasValue ||
                    (s.LegIndex == 0 && s.DepartureHour.HasValue))) ||
                (s.DeliveryHour.HasValue && s.LegIndex != s.Route.Length) ||
                (s.LegIndex == s.Route.Length && !s.DeliveryHour.HasValue) ||
                (s.Status is ShipmentStatus.Delivered or ShipmentStatus.Released && (s.LegIndex != s.Route.Length || !s.DeliveryHour.HasValue)) ||
                (s.Status == ShipmentStatus.Lost ? s.CargoGrams != 0 : s.CargoGrams <= 0))
                throw new ArgumentException("Invalid shipment progression.");
            Int128 lost = 0;
            long lastHour = s.QueuedHour;
            foreach (var loss in s.Losses)
            {
                ArgumentNullException.ThrowIfNull(loss);
                ValidId(loss.Reason);
                if (loss.Grams <= 0 || loss.Hour < lastHour || loss.Hour > state.CurrentHour) throw new ArgumentException("Invalid loss history.");
                lost = checked(lost + loss.Grams); lastHour = loss.Hour;
            }
            if (lost != s.LostGrams) throw new ArgumentException("Loss history does not balance.");
            // The final loss removes all cargo immediately; it cannot subsequently depart or arrive.
            if (s.Status == ShipmentStatus.Lost &&
                ((s.DepartureHour.HasValue && minimumCompletedHour > lastHour) ||
                 (s.DeliveryHour.HasValue && s.DeliveryHour.Value > lastHour)))
                throw new ArgumentException("Destroyed cargo cannot travel after its final loss.");
        }
        foreach (var node in result.nodes.Values)
            if (result.Occupied(node.Id) > node.StorageGrams) throw new ArgumentException("Storage over capacity.");
        foreach (var edge in result.links.Values)
            if (Sum(result.shipments.Values.Where(s => s.Status == ShipmentStatus.InTransit && s.Route[s.LegIndex] == edge.Id)
                .Select(s => s.CargoGrams)) > edge.CapacityGrams) throw new ArgumentException("Link over capacity.");
        return result;
    }
}
