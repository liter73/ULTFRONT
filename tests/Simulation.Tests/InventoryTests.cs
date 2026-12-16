using Ultfront.Simulation.Application;
using Ultfront.Simulation.Core;
using Ultfront.Simulation.Inventory;
using Ultfront.Simulation.Primitives;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class InventoryTests
{
    private static SimulationSession Demo() => new(42, InventoryDemo.Create());
    private static CommandEnvelope C(long id, InventoryOperation op) => new(new(id), new InventoryCommand(op));
    private static void Accept(SimulationSession sim, long id, InventoryOperation op) => Assert.Equal(CommandStatus.Accepted, sim.Execute(C(id, op)).Status);
    private static void Balance(InventorySnapshot stock)
    {
        foreach (var product in stock.Products)
        {
            long initial = stock.History.Where(e => e.Kind == "stock.initial" && stock.Lots.Single(l => l.Id == e.Lot).Product == product.Id).Sum(e => e.Quantity);
            long lost = stock.History.Where(e => e.Kind == "stock.written_off" && stock.Lots.Single(l => l.Id == e.Lot).Product == product.Id).Sum(e => e.Quantity);
            Assert.Equal(initial, stock.Lots.Where(l => l.Product == product.Id).Sum(l => l.Quantity) + lost);
        }
        Assert.All(stock.Lots, l => { Assert.True(l.Quantity >= 0); Assert.InRange(stock.Reserved(l.Id), 0, l.Quantity); });
        Assert.All(stock.Warehouses, w => Assert.InRange(w.UsedGrams, 0, w.Definition.CapacityGrams));
    }
    [Fact] public void InitialStocksHaveExplicitOriginAndCannotBeMintedAtRuntime()
    {
        var stock = Demo().Snapshot().Inventory;
        var lot = Assert.Single(stock.Lots);
        Assert.Equal(1_200_000, lot.Quantity);
        Assert.Equal("inventory-demo-1:opening-stock", lot.Origin);
        Assert.Null(lot.Parent);
        Assert.Equal("stock.initial", Assert.Single(stock.History).Kind);
        Balance(stock);
        Assert.Empty(new SimulationSession(42).Snapshot().Inventory.Lots);
    }
    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(2_000_001)] [InlineData(long.MaxValue)]
    public void InvalidInitialQuantitiesFailBeforeSessionIsCreated(long grams)
    {
        var setup = InventoryDemo.Create();
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Stock = [setup.Stock[0] with { Quantity = grams }] }));
    }
    [Fact] public void InvalidCatalogCapacityAndDuplicateDefinitionsAreRejected()
    {
        var setup = InventoryDemo.Create();
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Products = [setup.Products[0] with { Unit = "piece" }] }));
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Warehouses = [setup.Warehouses[0] with { CapacityGrams = 0 }] }));
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Products = [setup.Products[0], setup.Products[0]] }));
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Stock = [setup.Stock[0] with { Source = "" }] }));
        Assert.Throws<ArgumentException>(() => new SimulationSession(1, setup with { Stock = [setup.Stock[0], setup.Stock[0]] }));
    }
    [Fact] public void ReserveReleaseAndRetryNeverDuplicatePhysicalStock()
    {
        var sim = Demo();
        var command = C(1, new ReserveStock(new(1), new(1), 700_000, "test"));
        var receipt = sim.Execute(command);
        Assert.Equal(CommandStatus.Accepted, receipt.Status);
        var before = sim.Snapshot();
        Assert.Equal(receipt, sim.Execute(command));
        Assert.Equal(before.StateHash, sim.Snapshot().StateHash);
        Assert.Equal(CommandStatus.Conflict, sim.Execute(C(1, new ReserveStock(new(1), new(1), 1, "test"))).Status);
        Assert.Equal(before.StateHash, sim.Snapshot().StateHash);
        Assert.Equal(CommandStatus.InsufficientStock, sim.Execute(C(2, new ReserveStock(new(2), new(1), 600_000, "test"))).Status);
        Accept(sim, 3, new ReleaseStock(new(1)));
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(4, new ReleaseStock(new(1)))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(5, new DispatchStock(new(1)))).Status);
        Assert.Equal(0, sim.Snapshot().Inventory.Reserved(new(1)));
        Balance(sim.Snapshot().Inventory);
    }
    [Theory] [InlineData(0)] [InlineData(-1)] [InlineData(long.MaxValue)]
    public void InvalidReserveAndWriteOffLeavePhysicalStateUnchanged(long quantity)
    {
        var sim = Demo();
        Assert.NotEqual(CommandStatus.Accepted, sim.Execute(C(1, new ReserveStock(new(1), new(1), quantity, "test"))).Status);
        Assert.NotEqual(CommandStatus.Accepted, sim.Execute(C(2, new WriteOffStock(new(1), quantity, "test"))).Status);
        Assert.Single(sim.Snapshot().Inventory.History);
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void DispatchCreatesChildInCustodyAndReceiptIsNotMinting()
    {
        var sim = Demo();
        Accept(sim, 1, new ReserveStock(new(1), new(1), 100_000, "local handling"));
        var dispatch = C(2, new DispatchStock(new(1)));
        Assert.Equal(CommandStatus.Accepted, sim.Execute(dispatch).Status);
        var snapshot = sim.Snapshot();
        Assert.Equal(CommandStatus.Accepted, sim.Execute(dispatch).Status);
        Assert.Equal(snapshot.StateHash, sim.Snapshot().StateHash);
        var child = Assert.Single(snapshot.Inventory.Lots, l => l.Location == LotLocation.Issued);
        Assert.Equal(new Id<LotTag>(1), child.Parent);
        Assert.Equal(100_000, child.Quantity);
        Assert.Null(child.Warehouse);
        Assert.Equal("inventory-demo-1:opening-stock", child.Origin);
        Assert.Equal(1_100_000, snapshot.Inventory.Warehouses[0].UsedGrams);
        Accept(sim, 3, new ReceiveStock(child.Id, new(2)));
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(4, new ReceiveStock(child.Id, new(2)))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(5, new DispatchStock(new(1)))).Status);
        Assert.Equal(100_000, sim.Snapshot().Inventory.Warehouses[1].UsedGrams);
        Assert.Equal(4, sim.Snapshot().Inventory.History.Count);
        Assert.Contains(sim.Snapshot().Inventory.History, e => e.Command == new Id<CommandTag>(2) && e.Parent == child.Parent && e.Reservation == new Id<ReservationTag>(1));
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void ReceiptChecksCapacitySiteAndOwnershipWithoutLosingIssuedStock()
    {
        var setup = InventoryDemo.Create();
        setup = setup with { Warehouses = [.. setup.Warehouses,
            new(new(3), "Other site", new(2), new(1), 2_000_000),
            new(new(4), "Other owner", new(1), new(2), 2_000_000)] };
        var sim = new SimulationSession(42, setup);
        Accept(sim, 1, new ReserveStock(new(1), new(1), 600_000, "capacity"));
        Accept(sim, 2, new DispatchStock(new(1)));
        Assert.Equal(CommandStatus.CapacityExceeded, sim.Execute(C(3, new ReceiveStock(new(2), new(2)))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(4, new ReceiveStock(new(2), new(3)))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(5, new ReceiveStock(new(2), new(4)))).Status);
        Assert.Equal(600_000, Assert.Single(sim.Snapshot().Inventory.Lots, l => l.Location == LotLocation.Issued).Quantity);
        Accept(sim, 6, new ReceiveStock(new(2), new(1)));
        Assert.Equal(1_200_000, sim.Snapshot().Inventory.Warehouses[0].UsedGrams);
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void WriteOffIsExplicitAndCannotConsumeReservedStock()
    {
        var sim = Demo();
        Accept(sim, 1, new ReserveStock(new(1), new(1), 1_000_000, "protected"));
        Assert.Equal(CommandStatus.InsufficientStock, sim.Execute(C(2, new WriteOffStock(new(1), 200_001, "loss"))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(3, new WriteOffStock(new(1), 1, ""))).Status);
        Accept(sim, 4, new WriteOffStock(new(1), 200_000, "Declared damage"));
        Accept(sim, 5, new DispatchStock(new(1)));
        Accept(sim, 6, new WriteOffStock(new(2), 1_000_000, "Declared total loss"));
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(7, new ReceiveStock(new(2), new(1)))).Status);
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void SnapshotsAndScenarioInputsDoNotExposeMutableState()
    {
        var setup = InventoryDemo.Create();
        setup = setup with { Products = setup.Products.ToArray() };
        var sim = new SimulationSession(42, setup);
        var before = sim.Snapshot();
        ((IList<StockProduct>)setup.Products)[0] = new("other", "Other", "g", 1);
        Assert.Equal(before.StateHash, sim.Snapshot().StateHash);
        Assert.Throws<NotSupportedException>(() => ((IList<StockLot>)before.Inventory.Lots).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<InventoryEntry>)before.Inventory.History).Clear());
        Accept(sim, 1, new ReserveStock(new(1), new(1), 1, "test"));
        Assert.Empty(before.Inventory.Reservations);
        Assert.Single(before.Inventory.History);
    }
    [Fact] public void ShortMixedSequencePreservesBalanceAndDeterministicReplay()
    {
        var a = Demo(); var b = Demo();
        var rng = new DeterministicRandom(17);
        for (int i = 1; i <= 120; i++)
        {
            var stock = a.Snapshot().Inventory;
            long lotId = rng.NextInt(stock.Lots.Count) + 1;
            InventoryOperation op = rng.NextInt(5) switch
            {
                0 => new ReserveStock(new(i), new(lotId), rng.NextInt(200_000) + 1, "mixed"),
                1 => new ReleaseStock(new(rng.NextInt(i) + 1)),
                2 => new DispatchStock(new(rng.NextInt(i) + 1)),
                3 => new ReceiveStock(new(lotId), new(rng.NextInt(2) + 1)),
                _ => new WriteOffStock(new(lotId), rng.NextInt(10_000) + 1, "mixed loss")
            };
            Assert.Equal(a.Execute(C(i, op)), b.Execute(C(i, op)));
            Balance(a.Snapshot().Inventory);
        }
        Assert.Equal(a.Snapshot().StateHash, b.Snapshot().StateHash);
    }
    [Fact] public void InventoryDefinitionsAndOriginsAffectHash()
    {
        var setup = InventoryDemo.Create();
        var baseline = new SimulationSession(42, setup).Snapshot().StateHash;
        Assert.NotEqual(baseline, new SimulationSession(42, setup with { Warehouses = [setup.Warehouses[0] with { CapacityGrams = 2_000_001 }, setup.Warehouses[1]] }).Snapshot().StateHash);
        Assert.NotEqual(baseline, new SimulationSession(42, setup with { Stock = [setup.Stock[0] with { Source = "other-source" }] }).Snapshot().StateHash);
    }
    private sealed record UnsupportedOperation : InventoryOperation;
    [Fact] public void UnsupportedAndNullOperationsDoNotPoisonHashOrCommandId()
    {
        var sim = Demo(); var hash = sim.Snapshot().StateHash;
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(1, new UnsupportedOperation())).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(1, null!)).Status);
        Assert.Equal(hash, sim.Snapshot().StateHash);
        Accept(sim, 1, new ReserveStock(new(1), new(1), 1, "valid"));
    }
    [Fact] public void UnknownReferencesAndDefaultIdsAreRejected()
    {
        var sim = Demo();
        Assert.Equal(CommandStatus.NotFound, sim.Execute(C(1, new ReserveStock(new(1), new(99), 1, "unknown"))).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(C(2, new ReserveStock(default, new(1), 1, "invalid"))).Status);
        Assert.Equal(CommandStatus.NotFound, sim.Execute(C(3, new ReceiveStock(new(1), default))).Status);
        Assert.Single(sim.Snapshot().Inventory.History);
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void InventoryScenarioMatchesPinnedGoldenHash()
    {
        var sim = Demo();
        var reserve = C(1, new ReserveStock(new(1), new(1), 100_000, "CLI local handling"));
        sim.Execute(reserve); sim.Execute(reserve);
        Accept(sim, 2, new DispatchStock(new(1)));
        Accept(sim, 3, new ReceiveStock(new(2), new(2)));
        Accept(sim, 4, new WriteOffStock(new(2), 5_000, "Declared handling loss"));
        Assert.Equal("6EBCB17B69D2BE1EF32390CC6EC8C6EADA33E61A1BACF777C3A4996719FB7DC1", sim.Snapshot().StateHash);
    }
    [Fact] public void ExactCapacityAndMaximumGramArithmeticAreSafe()
    {
        var setup = new InventorySetup([new("test.ore", "Ore", "g", 1)],
            [new(new(1), "Store", new(1), new(1), long.MaxValue)],
            [new(new(1), "test.ore", long.MaxValue, "maximum fixture")]);
        var sim = new SimulationSession(42, setup);
        Accept(sim, 1, new ReserveStock(new(1), new(1), long.MaxValue, "full"));
        Accept(sim, 2, new DispatchStock(new(1)));
        Accept(sim, 3, new ReceiveStock(new(2), new(1)));
        Assert.Equal(long.MaxValue, sim.Snapshot().Inventory.Warehouses[0].UsedGrams);
        Balance(sim.Snapshot().Inventory);
    }
    [Fact] public void WorkerPublishesInventoryOperationsWithoutAdvancingTime()
    {
        using var host = new SimulationHost(42, InventoryDemo.Create());
        var before = host.Latest;
        host.Send(C(1, new ReserveStock(new(1), new(1), 100_000, "worker")));
        host.Send(C(2, new DispatchStock(new(1))));
        host.Send(C(3, new ReceiveStock(new(2), new(2))));
        Assert.True(SpinWait.SpinUntil(() => host.Latest.Simulation.Inventory.History.Count == 4, TimeSpan.FromSeconds(3)));
        Assert.Equal(0, host.Latest.Simulation.Time.Hour);
        Assert.Equal(100_000, host.Latest.Simulation.Inventory.Warehouses[1].UsedGrams);
        Assert.Single(before.Simulation.Inventory.Lots);
        Balance(host.Latest.Simulation.Inventory);
    }
}
