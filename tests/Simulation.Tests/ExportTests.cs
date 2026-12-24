using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class ExportTests
{
    /// <summary>A plant of the given type with far more stock than customers at home can take, at a set price.</summary>
    private static Enterprise Stocked(ColonyWorld world, string type, long price)
    {
        var e = world.State.Enterprises.First(x => x.Type == type);
        int g = world.Config.GoodIndex(world.TypeOf(e).Outputs[0].Good);
        world.Inflow(e.Stock, e.Lots, g, 2_000_000_000);
        e.Price[g] = price;
        return e;
    }

    private static long Exported(ColonyWorld world, string good) => world.State.Journal.SelectMany(d => d.Lines).Concat(world.State.JournalToday)
        .Where(l => l.Reason == MoneyReason.Export && l.Good == ColonyWorlds.Good(world, good)).Sum(l => l.Amount);

    [Fact]
    public void NeighboursBuyOnlyWhileTradeIsOpenAndWithinTheirBudget()
    {
        var world = ColonyWorlds.New();
        Stocked(world, "steel-mill", 60);
        ColonyWorlds.Run(world, 24);
        Assert.Equal(0, Exported(world, "steel"));
        Assert.True(world.SetTrade(0, true).Ok);
        for (int day = 0; day < 10; day++)
        {
            ColonyWorlds.Run(world, 24);
            var n = world.State.Neighbors[0];
            Assert.InRange(n.PaidYesterday, 0, n.Population * world.Config.Neighbors.ImportBudgetPerHead + 1000);
        }
        Assert.True(Exported(world, "steel") > 0);
        Assert.True(world.State.Neighbors[0].Imported[ColonyWorlds.Good(world, "steel")] > 0);
        Assert.Equal(0, world.State.Neighbors[1].PaidYesterday);
        Assert.Equal(world.State.Neighbors[0].ImportedKg, world.State.Neighbors[0].Imported.Sum() / 1000);
    }

    [Fact]
    public void ADearGoodIsNotExported()
    {
        var world = ColonyWorlds.New();
        world.SetTrade(0, true);
        Stocked(world, "steel-mill", 5000);
        ColonyWorlds.Run(world, 24);
        Assert.Equal(0, Exported(world, "steel"));
        Assert.Equal(0, world.State.Neighbors[0].PaidYesterday);
    }

    [Fact]
    public void ARoadMakesCheapRawMaterialsWorthExporting()
    {
        long Coal(bool road)
        {
            var world = ColonyWorlds.New();
            world.SetTrade(0, true);
            Dir from = world.Capital.Position, to = world.State.Neighbors[0].Center;
            if (road)
            {
                // The network reaches the neighbour itself; the player's own road would stop at the border.
                world.State.RoadNodes.Add(new RoadNode { Id = world.State.NextId++, Position = from });
                world.State.RoadNodes.Add(new RoadNode { Id = world.State.NextId++, Position = to });
                world.State.Roads.Add(new Road { Id = world.State.NextId++, A = world.State.RoadNodes[0].Id, B = world.State.RoadNodes[1].Id, LengthKm = world.DistanceKm(from, to) });
            }
            Stocked(world, "coal-mine", 10);
            ColonyWorlds.Run(world, 24);
            return Exported(world, "coal");
        }
        Assert.Equal(0, Coal(false));
        Assert.True(Coal(true) > 0);
    }

    [Fact]
    public void OlderSavesCountEarlierDeliveriesAsSteel()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(5);
        var state = JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!;
        state.SchemaVersion = 9;
        state.Neighbors[0].ImportedKg = 1234;
        foreach (var n in state.Neighbors) n.Imported = [];
        var restored = ColonyWorld.Restore(ColonyWorlds.Config, state);
        Assert.Equal(1_234_000, restored.State.Neighbors[0].Imported[ColonyWorlds.Good(restored, "steel")]);
        restored.AdvanceHours(48);
        restored.CheckInvariants();
    }
}
