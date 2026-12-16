using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;

namespace Ultfront.Simulation.Infrastructure;

public enum UtilityKind { Electricity, Water }
/// <summary>Electricity uses watt-hours, water uses millilitres. Values cannot cross utility networks.</summary>
public sealed record UtilityNode(string Id);
public sealed record UtilityLink(string Id, string From, string To, long CapacityUnitsPerHour,
    int LossBasisPoints, bool Available = true);
/// <summary>Finite lifetime supply, additionally capped by generation/extraction rate each hour.</summary>
public sealed record UtilitySource(string Id, string NodeId, long SupplyUnits, long GenerationUnitsPerHour);
public sealed record UtilityDemand(string Id, string NodeId, long Units, int Priority = 0);
public sealed record SourceRemaining(string SourceId, long Units);
public sealed record SourceDispatch(string SourceId, long DrawnUnits, long RemainingSupplyUnits);
public sealed record UtilityDelivery(string DemandId, long RequestedUnits, long DeliveredUnits, long UnmetUnits);
public sealed record UtilityEdgeFlow(string LinkId, long InputUnits, long OutputUnits, long LostUnits);
public sealed record UtilityDispatch(long Hour, UtilityKind Kind, ImmutableArray<SourceDispatch> Sources,
    ImmutableArray<UtilityDelivery> Deliveries, ImmutableArray<UtilityEdgeFlow> Flows,
    Int128 DrawnUnits, Int128 DeliveredUnits, Int128 LostUnits, Int128 UnmetUnits);
public sealed record UtilityState(long CurrentHour, UtilityKind Kind, ImmutableArray<UtilityNode> Nodes,
    ImmutableArray<UtilityLink> Links, ImmutableArray<UtilitySource> Sources,
    ImmutableArray<SourceRemaining> Remaining, Int128 TotalDrawnUnits, Int128 TotalDeliveredUnits, Int128 TotalLostUnits);

/// <summary>Lossy, finite-supply, hourly flow network; dispatch is not an inventory or electricity storage service.</summary>
public sealed class UtilityNetwork
{
    private readonly SortedDictionary<string, UtilityNode> nodes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, UtilityLink> links = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, UtilitySource> sources = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> remaining = new(StringComparer.Ordinal);
    private Int128 totalDrawn, totalDelivered, totalLost;
    public long CurrentHour { get; private set; }
    public UtilityKind Kind { get; }

    public UtilityNetwork(UtilityKind kind, IEnumerable<UtilityNode> nodes, IEnumerable<UtilityLink> links,
        IEnumerable<UtilitySource> sources)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentException("Unknown utility kind.");
        Kind = kind;
        ArgumentNullException.ThrowIfNull(nodes); ArgumentNullException.ThrowIfNull(links); ArgumentNullException.ThrowIfNull(sources);
        foreach (var n in nodes)
        {
            ArgumentNullException.ThrowIfNull(n);
            FreightNetwork.ValidId(n.Id);
            if (!this.nodes.TryAdd(n.Id, n)) throw new ArgumentException("Duplicate utility node.");
        }
        if (this.nodes.Count is < 1 or > 32) throw new ArgumentException("Expected 1..32 utility nodes.");
        foreach (var e in links)
        {
            ArgumentNullException.ThrowIfNull(e);
            FreightNetwork.ValidId(e.Id);
            if (!this.nodes.ContainsKey(e.From) || !this.nodes.ContainsKey(e.To) || e.From == e.To ||
                e.CapacityUnitsPerHour <= 0 || e.LossBasisPoints is < 0 or > 10000 || !this.links.TryAdd(e.Id, e))
                throw new ArgumentException("Invalid utility link.");
        }
        if (this.links.Count > 128) throw new ArgumentException("At most 128 utility links supported.");
        foreach (var s in sources)
        {
            ArgumentNullException.ThrowIfNull(s);
            FreightNetwork.ValidId(s.Id);
            if (!this.nodes.ContainsKey(s.NodeId) || s.SupplyUnits < 0 || s.GenerationUnitsPerHour <= 0 || !this.sources.TryAdd(s.Id, s))
                throw new ArgumentException("Invalid utility source.");
            remaining.Add(s.Id, s.SupplyUnits);
        }
    }

    public void SetLinkAvailability(string linkId, bool available) => links[linkId] = links[linkId] with { Available = available };

    private sealed record Path(string SourceId, ImmutableArray<string> Links);
    private List<Path> PathsTo(string destination)
    {
        var paths = new List<Path>();
        var budget = 100_000;
        foreach (var source in sources.Values)
        {
            if (remaining[source.Id] == 0) continue;
            var visited = new HashSet<string>(StringComparer.Ordinal) { source.NodeId };
            var path = new List<string>();
            void Search(string at)
            {
                if (at == destination) { paths.Add(new Path(source.Id, path.ToImmutableArray())); return; }
                foreach (var e in links.Values.Where(e => e.From == at && e.Available))
                {
                    if (--budget < 0) throw new InvalidOperationException("Utility routing budget exceeded.");
                    if (visited.Contains(e.To) || e.LossBasisPoints == 10000) continue;
                    path.Add(e.Id); visited.Add(e.To); Search(e.To);
                    path.RemoveAt(path.Count - 1); visited.Remove(e.To);
                }
            }
            Search(source.NodeId);
        }
        paths.Sort((a, b) =>
        {
            var c = a.Links.Length.CompareTo(b.Links.Length);
            if (c != 0) return c;
            for (var i = 0; i < a.Links.Length; i++)
            {
                c = StringComparer.Ordinal.Compare(a.Links[i], b.Links[i]);
                if (c != 0) return c;
            }
            return StringComparer.Ordinal.Compare(a.SourceId, b.SourceId);
        });
        return paths;
    }

    private static long Output(long input, int lossBasisPoints) => checked((long)(checked((Int128)input * (10000 - lossBasisPoints)) / 10000));

    /// <summary>Dispatch exactly one next game hour. Demand priority descends, IDs ascend. No production or demand is carried over.</summary>
    public UtilityDispatch Dispatch(long gameHour, IEnumerable<UtilityDemand> demands)
    {
        ArgumentNullException.ThrowIfNull(demands);
        if (gameHour != checked(CurrentHour + 1)) throw new ArgumentException("Dispatch must process the next hour.");
        var requests = demands.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in requests)
        {
            ArgumentNullException.ThrowIfNull(d);
            FreightNetwork.ValidId(d.Id);
            if (d.Units < 0 || !nodes.ContainsKey(d.NodeId) || !ids.Add(d.Id)) throw new ArgumentException("Invalid utility demand.");
        }
        requests = requests.OrderByDescending(d => d.Priority).ThenBy(d => d.Id, StringComparer.Ordinal).ToArray();
        // Plan all paths before mutating balances: an exhausted search budget does not partially dispatch.
        var paths = requests.ToDictionary(d => d.Id, d => PathsTo(d.NodeId), StringComparer.Ordinal);
        var drawn = sources.Keys.ToDictionary(id => id, _ => 0L, StringComparer.Ordinal);
        var input = links.Keys.ToDictionary(id => id, _ => 0L, StringComparer.Ordinal);
        var output = links.Keys.ToDictionary(id => id, _ => 0L, StringComparer.Ordinal);
        var deliveries = ImmutableArray.CreateBuilder<UtilityDelivery>();
        foreach (var demand in requests)
        {
            long delivered = 0;
            foreach (var path in paths[demand.Id])
            {
                var unmet = demand.Units - delivered;
                if (unmet == 0) break;
                var source = sources[path.SourceId];
                var available = Math.Min(remaining[source.Id] - drawn[source.Id], source.GenerationUnitsPerHour - drawn[source.Id]);
                if (available == 0) continue;
                (bool Fits, long Out) Evaluate(long amount)
                {
                    foreach (var id in path.Links)
                    {
                        var e = links[id];
                        if (amount > e.CapacityUnitsPerHour - input[id]) return (false, 0);
                        amount = Output(amount, e.LossBasisPoints);
                    }
                    return (true, amount);
                }
                // Greatest feasible input under residual edge capacity and unmet demand.
                long low = 0, high = available;
                while (low < high)
                {
                    var mid = checked((long)(((Int128)low + high + 1) / 2));
                    var value = Evaluate(mid);
                    if (value.Fits && value.Out <= unmet) low = mid; else high = mid - 1;
                }
                var target = Evaluate(low).Out;
                if (target == 0) continue;
                // Remove input that would only be lost due to integer rounding plateaus.
                high = low; low = 1;
                while (low < high)
                {
                    var mid = low + (high - low) / 2;
                    if (Evaluate(mid).Out >= target) high = mid; else low = mid + 1;
                }
                var amount = low;
                drawn[source.Id] = checked(drawn[source.Id] + amount);
                foreach (var id in path.Links)
                {
                    input[id] = checked(input[id] + amount);
                    amount = Output(amount, links[id].LossBasisPoints);
                    output[id] = checked(output[id] + amount);
                }
                delivered = checked(delivered + amount);
            }
            deliveries.Add(new UtilityDelivery(demand.Id, demand.Units, delivered, demand.Units - delivered));
        }
        var drawnTotal = FreightNetwork.Sum(drawn.Values);
        var deliveredTotal = FreightNetwork.Sum(deliveries.Select(d => d.DeliveredUnits));
        var lostTotal = checked(drawnTotal - deliveredTotal);
        var nextDrawn = checked(totalDrawn + drawnTotal);
        var nextDelivered = checked(totalDelivered + deliveredTotal);
        var nextLost = checked(totalLost + lostTotal);
        foreach (var id in sources.Keys) remaining[id] -= drawn[id];
        totalDrawn = nextDrawn; totalDelivered = nextDelivered; totalLost = nextLost; CurrentHour = gameHour;
        return new UtilityDispatch(gameHour, Kind,
            sources.Keys.Select(id => new SourceDispatch(id, drawn[id], remaining[id])).ToImmutableArray(),
            deliveries.ToImmutable(), links.Keys.Select(id => new UtilityEdgeFlow(id, input[id], output[id], input[id] - output[id])).ToImmutableArray(),
            drawnTotal, deliveredTotal, lostTotal, FreightNetwork.Sum(deliveries.Select(d => d.UnmetUnits)));
    }

    public UtilityState ExportState() => new(CurrentHour, Kind, nodes.Values.ToImmutableArray(), links.Values.ToImmutableArray(),
        sources.Values.ToImmutableArray(), remaining.Select(r => new SourceRemaining(r.Key, r.Value)).ToImmutableArray(),
        totalDrawn, totalDelivered, totalLost);

    public static UtilityNetwork Restore(UtilityState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.CurrentHour < 0 || state.Nodes.IsDefault || state.Links.IsDefault || state.Sources.IsDefault || state.Remaining.IsDefault ||
            state.TotalDrawnUnits < 0 || state.TotalDeliveredUnits < 0 || state.TotalLostUnits < 0 ||
            state.TotalDeliveredUnits > state.TotalDrawnUnits ||
            state.TotalLostUnits != state.TotalDrawnUnits - state.TotalDeliveredUnits)
            throw new ArgumentException("Invalid utility accounting.");
        var result = new UtilityNetwork(state.Kind, state.Nodes, state.Links, state.Sources);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Int128 consumed = 0;
        foreach (var r in state.Remaining)
        {
            ArgumentNullException.ThrowIfNull(r);
            if (!result.sources.TryGetValue(r.SourceId, out var source) || !seen.Add(r.SourceId) || r.Units < 0 || r.Units > source.SupplyUnits)
                throw new ArgumentException("Invalid source remainder.");
            var used = source.SupplyUnits - r.Units;
            if ((Int128)used > checked((Int128)state.CurrentHour * source.GenerationUnitsPerHour)) throw new ArgumentException("Source generation exceeded.");
            consumed = checked(consumed + used); result.remaining[r.SourceId] = r.Units;
        }
        if (seen.Count != result.sources.Count || consumed != state.TotalDrawnUnits) throw new ArgumentException("Unbalanced source supply.");
        result.CurrentHour = state.CurrentHour;
        result.totalDrawn = state.TotalDrawnUnits; result.totalDelivered = state.TotalDeliveredUnits; result.totalLost = state.TotalLostUnits;
        return result;
    }
}
