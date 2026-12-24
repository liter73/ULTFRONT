using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class ProductionPhaseTests
{
    [Fact]
    public void CompleteChainsProduceValuedBatchesAndKeepStocksBalanced()
    {
        var config = ColonyWorlds.Config;
        var world = ColonyWorld.Create(config with
        {
            NaturalLandscape = false,
            Start = config.Start with { Population = 6500, Enterprises = ["farm", "coal-mine", "wheat-farm", "flour-mill", "bakery", "forestry", "sawmill", "furniture-works"] }
        });
        ColonyWorlds.Run(world, 72);
        foreach (string id in new[] { "wheat", "flour", "bread", "timber", "planks", "furniture" })
            Assert.True(world.State.Produced[config.GoodIndex(id)] > 0, id);
        Assert.All(world.State.Enterprises, e => Assert.InRange(e.ConditionPermille, 0, 1000));
        Assert.Contains(world.State.Enterprises, e => e.ProductionCostYesterday > 0);
        Assert.Contains(world.State.Enterprises.SelectMany(e => e.Lots), l => l.OriginId > 0 && l.Cost > 0);
        var farm = world.State.Enterprises.Single(e => e.Type == "wheat-farm");
        var mill = world.State.Enterprises.Single(e => e.Type == "flour-mill");
        Assert.Contains(world.State.PaymentHistory!.Entries, p => p.From == Ledger.EnterpriseAccount(mill.Id) &&
            p.To == Ledger.EnterpriseAccount(farm.Id) && p.GoodId == "wheat");
        world.CheckAccountingHistory();
        var restored = ColonyWorld.Restore(world.Config, JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!);
        Assert.Equal(world.StateHash(), restored.StateHash());
    }

    [Fact]
    public void FiniteOreAndRenewableBiomassAreDifferentStocks()
    {
        var world = ColonyWorlds.New();
        var farm = world.State.Enterprises.Single(e => e.Type == "farm");
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        var plot = world.PlotAt(mine.Cell!.Value)!.Value;
        long ore = plot.Basin.RemainingGrams[plot.Index];
        farm.RenewableGrams = 0;
        world.AdvanceHours(2);
        Assert.True(farm.RenewableGrams > 0 || world.State.Produced[world.Config.GoodIndex("food")] > 0);
        Assert.True(plot.Basin.RemainingGrams[plot.Index] < ore);
        Assert.True(farm.RenewableGrams <= farm.RenewableCapacity);
        world.CheckInvariants();
    }

    [Fact]
    public void SuspendedEnterpriseKeepsInventoryAndReleasesWorkers()
    {
        var world = ColonyWorlds.New();
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        ColonyWorlds.Run(world, 5);
        Assert.True(world.SetEnterpriseActive(mine.Id, false).Ok);
        Assert.Equal(0, mine.Workers);
        long output = world.State.Produced[world.Config.GoodIndex("coal")];
        ColonyWorlds.Run(world, 4);
        Assert.Equal(output, world.State.Produced[world.Config.GoodIndex("coal")]);
        Assert.True(world.SetEnterpriseActive(mine.Id, true).Ok);
        Assert.False(mine.Suspended);
    }

    [Fact]
    public void PartialWithdrawalPreservesBatchIdentityAndExactCost()
    {
        var world = ColonyWorlds.New();
        var city = world.Capital;
        int g = world.Config.GoodIndex("food");
        var lot = city.Lots.Single(l => l.GoodId == "food");
        var taken = Assert.Single(world.TakeStock(city.Stock, city.Lots, g, lot.Grams / 3));
        var remaining = city.Lots.Single(l => l.Id == lot.Id);
        Assert.Equal(lot.Id, taken.Id);
        Assert.Equal(lot.Grams, taken.Grams + remaining.Grams);
        Assert.Equal(lot.Cost, taken.Cost + remaining.Cost);
        world.State.Consumed[g] += taken.Grams;
        world.CheckInvariants();
    }

    [Fact]
    public void SpoilageAndMaintenanceConsumeRealInventory()
    {
        var config = ColonyWorlds.Config;
        var world = ColonyWorld.Create(config with
        {
            NaturalLandscape = false,
            Goods = config.Goods.Select(g => g.Id == "food" ? g with { ShelfLifeHours = 1 } : g).ToArray()
        });
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        int steel = config.GoodIndex("steel");
        mine.ConditionPermille = 900;
        world.Inflow(mine.Stock, mine.Lots, steel, 20_000);
        ColonyWorlds.Run(world, 24);
        Assert.True(world.State.Spoiled[config.GoodIndex("food")] > 0);
        Assert.True(mine.ConditionPermille > 900);
        Assert.True(mine.MaintenanceYesterday > 0);
        world.CheckInvariants();
    }

    [Fact]
    public void VersionSixInventoryExpandsByStableIdWithoutLosingOldGoods()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 5);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 6;
        static void Trim(JsonObject obj, params string[] fields)
        {
            foreach (string field in fields)
            {
                var array = obj[field]!.AsArray();
                while (array.Count > 11) array.RemoveAt(array.Count - 1);
            }
        }
        Trim(node, "GoodIds", "MarketPrice", "TradedToday", "TradedValueToday", "TradedYesterday",
            "ImportedToday", "ImportedYesterday", "ExternalInflow", "Consumed", "Produced");
        foreach (var city in node["Cities"]!.AsArray())
            Trim(city!.AsObject(), "Stock", "InTransit", "Planned", "ConsumeCarry", "RequiredToday",
                "ConsumedToday", "RequiredYesterday", "ConsumedYesterday", "LastPrice");
        foreach (var enterprise in node["Enterprises"]!.AsArray())
            Trim(enterprise!.AsObject(), "Stock", "InTransit", "Price", "LastInputPrice", "UnmetToday", "UnmetYesterday");
        var restored = ColonyWorld.Restore(world.Config, JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!);
        Assert.Equal(17, restored.Capital.Stock.Length);
        Assert.Equal(world.Capital.Stock.Take(11), restored.Capital.Stock.Take(11));
        Assert.Equal(world.State.Ledger.Balances.ToArray(), restored.State.Ledger.Balances.ToArray());
        restored.CheckInvariants();
        restored.CheckAccountingHistory();
    }
}
