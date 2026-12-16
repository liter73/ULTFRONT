using System.Collections.Immutable;
using Ultfront.Simulation.Infrastructure;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class InfrastructureTests
{
    private static FreightNetwork Freight(long capacity = 100, long nodeThroughput = 1000, long destinationStorage = 1000) => new(
        [new RegionalNode("a", 1000, nodeThroughput), new RegionalNode("b", destinationStorage, nodeThroughput)],
        [new TransportLink("ab", "a", "b", "carrier", capacity, capacity, 2, 5, 1)]);
    private static CargoRequest Request(string id = "r", long grams = 60) => new(id, "lot-42", "contract-9", "owner", "ore", "a", "b", grams);
    private static ShipmentState Shipment(FreightNetwork network, string id = "r") => network.ExportState().Shipments.Single(s => s.Request.Id == id);

    [Fact]
    public void CompetingRoutesChooseCostThenDurationThenOrdinalIds()
    {
        var graph = new FreightNetwork([new("a", 1000, 1000), new("b", 1000, 1000), new("c", 1000, 1000)],
        [new("expensive", "a", "b", "fast", 100, 100, 1, 10, 0),
         new("slow", "a", "b", "slow", 100, 100, 9, 2, 0),
         new("z", "a", "b", "z", 100, 100, 2, 2, 0),
         new("a", "a", "c", "a", 100, 100, 1, 1, 0),
         new("b", "c", "b", "a", 100, 100, 1, 1, 0)]);
        Assert.Equal(new[] { "a", "b" }, graph.PlanRoute("a", "b", 50)!.LinkIds.ToArray());
        graph.SetLinkAvailability("a", true, true);
        Assert.Equal("z", graph.PlanRoute("a", "b", 50)!.LinkIds.Single());
        Assert.Null(graph.PlanRoute("b", "a", 50));
    }

    [Fact]
    public void FuelMaintenanceDelayAndClosurePreventEarlyArrival()
    {
        var n = Freight();
        n.Queue(Request());
        n.AdvanceTo(1);
        Assert.Equal(ShipmentStatus.Queued, Shipment(n).Status);
        n.SupplyFuel("carrier", 1);
        n.SetLinkAvailability("ab", false, false);
        n.AdvanceTo(2);
        Assert.Equal(ShipmentStatus.Queued, Shipment(n).Status);
        n.SetLinkAvailability("ab", false, true, 1);
        n.AdvanceTo(3);
        Assert.Equal(3L, Shipment(n).DepartureHour);
        Assert.Equal(6L, Shipment(n).DueHour);
        n.DelayShipment("r", 2);
        n.AdvanceTo(7);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n).Status);
        n.SetLinkAvailability("ab", true, true);
        n.AdvanceTo(9);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n).Status);
        n.SetLinkAvailability("ab", false, true);
        n.AdvanceTo(10);
        Assert.Equal(10L, Shipment(n).DeliveryHour);
        var receipt = n.ReleaseDelivery("r");
        Assert.Equal("lot-42", receipt.ExternalLotId);
        Assert.Equal("contract-9", receipt.ContractId);
        Assert.Equal("owner", receipt.OwnerId);
        Assert.Throws<InvalidOperationException>(() => n.ReleaseDelivery("r"));
        Assert.All(n.GetOccupancy(), x => Assert.Equal(0L, x.StoredGrams));
    }

    [Fact]
    public void InFlightCapacityQueuesByIdAndStorageRequiresCollection()
    {
        var n = Freight(destinationStorage: 100);
        n.Queue(Request("z")); n.Queue(Request("a")); n.SupplyFuel("carrier", 2);
        n.AdvanceTo(1);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n, "a").Status);
        Assert.Equal(ShipmentStatus.Queued, Shipment(n, "z").Status);
        Assert.Equal(60L, n.GetOccupancy().Single(x => x.NodeId == "b").ReservedIncomingGrams);
        n.AdvanceTo(4);
        Assert.Equal(ShipmentStatus.Delivered, Shipment(n, "a").Status);
        Assert.Equal(ShipmentStatus.Queued, Shipment(n, "z").Status);
        n.ReleaseDelivery("a"); n.AdvanceTo(5);
        Assert.Equal(5L, Shipment(n, "z").DepartureHour);
    }

    [Fact]
    public void NodeThroughputAndEdgeHourlyThroughputAreEnforced()
    {
        var n = Freight(capacity: 1000, nodeThroughput: 100);
        n.Queue(Request("a")); n.Queue(Request("b")); n.SupplyFuel("carrier", 2);
        n.AdvanceTo(1);
        Assert.Equal(ShipmentStatus.Queued, Shipment(n, "b").Status);
        n.AdvanceTo(2);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n, "b").Status);
        var edge = new FreightNetwork([new("a", 1000, 1000), new("b", 1000, 1000)],
            [new("ab", "a", "b", "carrier", 1000, 100, 2, 1, 0)]);
        edge.Queue(Request("a")); edge.Queue(Request("b")); edge.AdvanceTo(1);
        Assert.Equal(ShipmentStatus.Queued, Shipment(edge, "b").Status);
    }

    [Fact]
    public void LossesConserveMassAndSnapshotsContinueDeterministically()
    {
        var n = Freight(); n.Queue(Request()); n.SupplyFuel("carrier", 2); n.AdvanceTo(1);
        var snapshot = n.ExportState();
        n.ReportLoss("r", 7, "storm");
        Assert.Equal(60L, snapshot.Shipments.Single().CargoGrams);
        var restored = FreightNetwork.Restore(n.ExportState());
        n.AdvanceTo(4); restored.AdvanceTo(4);
        Assert.Equal(n.ReleaseDelivery("r"), restored.ReleaseDelivery("r"));
        var s = Shipment(n);
        Assert.Equal(s.Request.Grams, s.CargoGrams + s.LostGrams);
        Assert.Equal("storm", s.Losses.Single().Reason);
        var full = Freight(); full.Queue(Request()); full.ReportLoss("r", 60, "destroyed");
        Assert.Equal(ShipmentStatus.Lost, FreightNetwork.Restore(full.ExportState()).ExportState().Shipments.Single().Status);
        Assert.Equal(0L, full.GetOccupancy().Single(x => x.NodeId == "a").StoredGrams);
    }

    [Fact]
    public void InvalidFreightRestoreIsRejected()
    {
        var n = Freight(); n.Queue(Request()); n.SupplyFuel("carrier", 1); n.AdvanceTo(1);
        var state = n.ExportState(); var s = state.Shipments.Single();
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with { CurrentHour = -1 }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with { Shipments = [s with { CargoGrams = 61 }] }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with { Shipments = [s with { DueHour = 2 }] }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with { Fuel = [] }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with { Shipments = [s with { Route = ["missing"] }] }));
    }

    [Fact]
    public void MultiLegTransitChargesFuelOncePerDepartureAndNeverDuplicatesMass()
    {
        var n = new FreightNetwork([new("a", 1000, 1000), new("m", 1000, 100), new("b", 1000, 1000)],
            [new("am", "a", "m", "carrier", 100, 100, 2, 1, 2),
             new("mb", "m", "b", "carrier", 100, 100, 3, 1, 3)]);
        n.Queue(Request()); n.SupplyFuel("carrier", 5);
        n.AdvanceTo(1);
        Assert.Equal(3L, n.ExportState().Fuel.Single().Units);
        Assert.Equal(60L, n.GetOccupancy().Sum(x => x.StoredGrams + x.ReservedIncomingGrams));
        n.AdvanceTo(3);
        // Arrival and departure share the intermediate node's 100-gram handling budget.
        Assert.Equal(ShipmentStatus.Queued, Shipment(n).Status);
        Assert.Equal("m", Shipment(n).CurrentNode);
        Assert.Equal(3L, n.ExportState().Fuel.Single().Units);
        n = FreightNetwork.Restore(n.ExportState());
        n.AdvanceTo(4);
        Assert.Equal(0L, n.ExportState().Fuel.Single().Units);
        n.DelayShipment("r", 2);
        n.SetLinkAvailability("mb", true, true);
        n.AdvanceTo(10);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n).Status);
        Assert.Equal(60L, n.GetOccupancy().Sum(x => x.StoredGrams + x.ReservedIncomingGrams));
        n = FreightNetwork.Restore(n.ExportState());
        n.SetLinkAvailability("mb", false, true); n.AdvanceTo(11);
        Assert.Equal(11L, Shipment(n).DeliveryHour);
        Assert.Equal(1L, Shipment(n).DepartureHour);
        Assert.Equal(0L, n.ExportState().Fuel.Single().Units);
        Assert.Equal(60L, n.ReleaseDelivery("r").Grams);
        Assert.Equal(0L, n.GetOccupancy().Sum(x => x.StoredGrams + x.ReservedIncomingGrams));
    }

    [Theory]
    [InlineData(100, 1000)]
    [InlineData(1000, 100)]
    public void RestoreRejectsOverbookedTransitOrDestination(long capacity, long storage)
    {
        var n = Freight(capacity: capacity, destinationStorage: storage);
        n.Queue(Request("a")); n.Queue(Request("b")); n.SupplyFuel("carrier", 2); n.AdvanceTo(1);
        var state = n.ExportState();
        var active = state.Shipments.Single(x => x.Request.Id == "a");
        var waiting = state.Shipments.Single(x => x.Request.Id == "b");
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(state with
        {
            Shipments = [active, waiting with { Status = ShipmentStatus.InTransit, DepartureHour = 1, DueHour = 3 }]
        }));
    }

    [Fact]
    public void RestoreRejectsImpossibleQueuedAndDestroyedProgression()
    {
        var n = Freight(); n.Queue(Request()); n.AdvanceTo(1);
        var queued = n.ExportState();
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(queued with
        {
            Shipments = [queued.Shipments.Single() with { DepartureHour = 1 }]
        }));
        n.SupplyFuel("carrier", 1); n.AdvanceTo(4); n.ReportLoss("r", 60, "destroyed at destination");
        var lost = n.ExportState(); var s = lost.Shipments.Single();
        Assert.Equal(ShipmentStatus.Lost, FreightNetwork.Restore(lost).ExportState().Shipments.Single().Status);
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(lost with
        {
            Shipments = [s with { DeliveryHour = null }]
        }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(lost with
        {
            Shipments = [s with { LegIndex = 0, CurrentNode = "a" }]
        }));
        Assert.Throws<ArgumentException>(() => FreightNetwork.Restore(lost with
        {
            Shipments = [s with { Losses = [new CargoLoss(1, 60, "destroyed before departure")] }]
        }));
    }

    [Fact]
    public void CompleteTransitLossReleasesAllReservationsButDoesNotRefundFuel()
    {
        var n = Freight(destinationStorage: 100);
        n.Queue(Request("a")); n.Queue(Request("b")); n.SupplyFuel("carrier", 2); n.AdvanceTo(1);
        var snapshot = n.ExportState();
        n.ReportLoss("a", 60, "destroyed");
        Assert.Equal(0L, n.GetOccupancy().Single(x => x.NodeId == "b").ReservedIncomingGrams);
        n = FreightNetwork.Restore(n.ExportState()); n.AdvanceTo(2);
        Assert.Equal(ShipmentStatus.Lost, Shipment(n, "a").Status);
        Assert.Equal(ShipmentStatus.InTransit, Shipment(n, "b").Status);
        Assert.Equal(0L, n.ExportState().Fuel.Single().Units);
        Assert.Equal(ShipmentStatus.InTransit, snapshot.Shipments.Single(x => x.Request.Id == "a").Status);
        Assert.Empty(snapshot.Shipments.Single(x => x.Request.Id == "a").Losses);
        Assert.Throws<InvalidOperationException>(() => n.ReleaseDelivery("a"));
    }

    [Theory]
    [InlineData(UtilityKind.Electricity)]
    [InlineData(UtilityKind.Water)]
    public void RoundedUtilityAllocationsBalanceEveryNodeAndAvoidUselessLoss(UtilityKind kind)
    {
        UtilityNode[] nodes = [new("s"), new("m"), new("d")];
        UtilityLink[] links = [new("sm", "s", "m", 100, 3333), new("md", "m", "d", 100, 2500)];
        UtilitySource[] sources = [new("source", "s", 100, 100), new("local", "m", 10, 10)];
        UtilityDemand[] demands = [new("middle", "m", 3, 1), new("end", "d", 7)];
        var n = new UtilityNetwork(kind, nodes, links, sources);
        var dispatch = n.Dispatch(1, demands);
        foreach (var node in nodes)
        {
            var injected = dispatch.Sources.Where(x => sources.Single(s => s.Id == x.SourceId).NodeId == node.Id)
                .Aggregate((Int128)0, (sum, x) => sum + x.DrawnUnits);
            var incoming = dispatch.Flows.Where(x => links.Single(e => e.Id == x.LinkId).To == node.Id)
                .Aggregate((Int128)0, (sum, x) => sum + x.OutputUnits);
            var outgoing = dispatch.Flows.Where(x => links.Single(e => e.Id == x.LinkId).From == node.Id)
                .Aggregate((Int128)0, (sum, x) => sum + x.InputUnits);
            var delivered = dispatch.Deliveries.Where(x => demands.Single(d => d.Id == x.DemandId).NodeId == node.Id)
                .Aggregate((Int128)0, (sum, x) => sum + x.DeliveredUnits);
            Assert.Equal(injected + incoming, outgoing + delivered);
        }
        Assert.All(dispatch.Flows, x => Assert.Equal(x.InputUnits, x.OutputUnits + x.LostUnits));
        Assert.Equal(dispatch.DrawnUnits, dispatch.DeliveredUnits + dispatch.LostUnits);
        UtilityNetwork.Restore(n.ExportState());
        var plateau = new UtilityNetwork(kind, [new("a"), new("b")],
            [new("ab", "a", "b", 100, 5000)], [new("source", "a", 100, 100)]);
        var small = plateau.Dispatch(1, [new("need", "b", 1)]);
        Assert.Equal((Int128)2, small.DrawnUnits);
        Assert.Equal((Int128)1, small.DeliveredUnits);
        var blocked = new UtilityNetwork(kind, [new("a"), new("b")],
            [new("ab", "a", "b", 1, 5000)], [new("source", "a", 100, 100)]);
        Assert.Equal((Int128)0, blocked.Dispatch(1, [new("need", "b", 1)]).DrawnUnits);
        Assert.Equal(100L, blocked.ExportState().Remaining.Single().Units);
    }

    [Fact]
    public void MalformedSnapshotsAndDemandsRejectWithoutMutatingLiveNetwork()
    {
        var n = Freight(); n.Queue(Request());
        var freight = n.ExportState();
        Assert.Throws<ArgumentNullException>(() => FreightNetwork.Restore(freight with { Shipments = [null!] }));
        Assert.Throws<ArgumentNullException>(() => FreightNetwork.Restore(freight with { Nodes = [null!] }));
        var grid = Grid(); var state = grid.ExportState();
        Assert.Throws<ArgumentNullException>(() => UtilityNetwork.Restore(state with { Remaining = [null!] }));
        Assert.Throws<ArgumentNullException>(() => grid.Dispatch(1, [new("valid", "d", 10), null!]));
        Assert.Throws<ArgumentException>(() => grid.Dispatch(1, [new("same", "d", 10), new("same", "d", 10)]));
        Assert.Equal(0L, grid.CurrentHour);
        Assert.Equal(150L, grid.ExportState().Remaining.Single().Units);
        Assert.Throws<ArgumentException>(() => UtilityNetwork.Restore(state with
        {
            TotalDrawnUnits = Int128.MaxValue, TotalDeliveredUnits = Int128.MaxValue, TotalLostUnits = Int128.MaxValue
        }));
        Assert.Equal((Int128)10, grid.Dispatch(1, [new("valid", "s", 10)]).DrawnUnits);
    }

    private static UtilityNetwork Grid(UtilityKind kind = UtilityKind.Electricity) => new(kind,
        [new("s"), new("m"), new("d")],
        [new("sm", "s", "m", 100, 1000), new("md", "m", "d", 100, 1000)],
        [new("generator", "s", 150, 100)]);

    [Theory]
    [InlineData(UtilityKind.Electricity)]
    [InlineData(UtilityKind.Water)]
    public void FiniteUtilitySupplyAndLossesBalanceExactly(UtilityKind kind)
    {
        var n = Grid(kind);
        var result = n.Dispatch(1, [new("demand", "d", 100)]);
        Assert.Equal((Int128)100, result.DrawnUnits);
        Assert.Equal((Int128)81, result.DeliveredUnits);
        Assert.Equal((Int128)19, result.LostUnits);
        Assert.Equal((Int128)19, result.UnmetUnits);
        Assert.Equal(result.DrawnUnits, result.DeliveredUnits + result.LostUnits);
        Assert.Equal(result.LostUnits, result.Flows.Aggregate((Int128)0, (sum, x) => sum + x.LostUnits));
        var second = n.Dispatch(2, [new("demand", "d", 100)]);
        Assert.Equal((Int128)50, second.DrawnUnits);
        Assert.Equal((Int128)40, second.DeliveredUnits);
        Assert.Equal((Int128)0, n.Dispatch(3, [new("demand", "d", 100)]).DeliveredUnits);
    }

    [Fact]
    public void UtilityPriorityClosuresSaveAndInvalidRestore()
    {
        var n = Grid();
        n.SetLinkAvailability("sm", false);
        Assert.Equal((Int128)0, n.Dispatch(1, [new("a", "d", 50)]).DrawnUnits);
        n.SetLinkAvailability("sm", true);
        var snapshot = n.ExportState();
        var restored = UtilityNetwork.Restore(snapshot);
        UtilityDemand[] demands = [new("low", "d", 70), new("high", "d", 70, 1)];
        var a = n.Dispatch(2, demands); var b = restored.Dispatch(2, demands);
        Assert.Equal(a.Deliveries.ToArray(), b.Deliveries.ToArray());
        Assert.Equal(70L, a.Deliveries.Single(x => x.DemandId == "high").DeliveredUnits);
        Assert.True(a.Deliveries.Single(x => x.DemandId == "low").UnmetUnits > 0);
        Assert.Equal(150L, snapshot.Remaining.Single().Units);
        Assert.Throws<ArgumentException>(() => UtilityNetwork.Restore(snapshot with { TotalLostUnits = 1 }));
        Assert.Throws<ArgumentException>(() => UtilityNetwork.Restore(snapshot with { Remaining = [new("generator", 151)] }));
        Assert.Throws<ArgumentException>(() => n.Dispatch(4, demands));
    }

    [Fact]
    public void UtilityMultiplePathsAndLargeIntegerAccumulation()
    {
        var n = new UtilityNetwork(UtilityKind.Water, [new("s"), new("d")],
            [new("a", "s", "d", 30, 0), new("b", "s", "d", 30, 0)], [new("supply", "s", 100, 100)]);
        var result = n.Dispatch(1, [new("need", "d", 70)]);
        Assert.Equal((Int128)60, result.DeliveredUnits);
        Assert.Equal((Int128)10, result.UnmetUnits);
        var large = new UtilityNetwork(UtilityKind.Electricity, [new("a"), new("b")], [],
            [new("a", "a", long.MaxValue, long.MaxValue), new("b", "b", long.MaxValue, long.MaxValue)]);
        var dispatch = large.Dispatch(1, [new("a", "a", long.MaxValue), new("b", "b", long.MaxValue)]);
        Assert.Equal((Int128)long.MaxValue * 2, dispatch.DrawnUnits);
        Assert.Equal(dispatch.DrawnUnits, dispatch.DeliveredUnits);
        UtilityNetwork.Restore(large.ExportState());
    }
}
