using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class ResidentMarketTests
{
    private static void Drain(ColonyWorld world, long account)
    {
        long balance = world.State.Ledger.Balance(account);
        if (balance > 0) world.Pay(account, Ledger.Galaxy, balance, MoneyReason.Import, 0, 1);
    }

    [Fact]
    public void OpeningPricesFollowCostsThroughTheChain()
    {
        var config = ColonyWorlds.Config;
        long[] prices = ColonyWorld.OpeningPrices(config);
        Assert.All(prices, p => Assert.True(p > 0));
        foreach (var type in config.Enterprises)
        {
            double revenue = type.Outputs.Sum(o => (double)o.Kg * prices[config.GoodIndex(o.Good)]);
            double costs = type.Workers * config.Market.StartWagePerHour * type.CycleHours + type.Inputs.Sum(i => (double)i.Kg * prices[config.GoodIndex(i.Good)]);
            Assert.True(revenue > costs, type.Id);
        }
        long[] dearer = ColonyWorld.OpeningPrices(config with { Market = config.Market with { StartWagePerHour = config.Market.StartWagePerHour * 2 } });
        Assert.All(prices.Zip(dearer), p => Assert.True(p.Second > p.First));
    }

    [Fact]
    public void AnUnsoldGoodIsQuotedAtTheCostOfSupplyingIt()
    {
        var world = ColonyWorlds.New();
        int copper = ColonyWorlds.Good(world, "copper"), goods = ColonyWorlds.Good(world, "goods");
        long before = world.State.MarketPrice[goods];
        world.State.MarketPrice[copper] *= 20;
        world.AdvanceHours(24);
        Assert.True(world.State.MarketPrice[goods] > before);
    }

    [Fact]
    public void LargePurchasesRaiseTheOutsidePriceAndItEasesBack()
    {
        var world = ColonyWorlds.New();
        int oil = ColonyWorlds.Good(world, "oil");
        long opening = world.GalacticPrice(oil)!.Value;
        world.State.ImportedToday[oil] = 500_000_000;
        world.AdvanceHours(24);
        long raised = world.GalacticPrice(oil)!.Value;
        Assert.True(raised > opening);
        world.AdvanceHours(24 * 20);
        Assert.InRange(world.GalacticPrice(oil)!.Value, opening, raised - 1);
    }

    [Fact]
    public void LivingMinimumIsPaidWhenTheTreasuryIsEmptyAndDevaluesTheCredit()
    {
        var world = ColonyWorlds.New();
        foreach (var e in world.State.Enterprises.ToArray()) { Assert.True(world.SetEnterpriseActive(e.Id, false).Ok); Drain(world, Ledger.EnterpriseAccount(e.Id)); }
        Drain(world, Ledger.Treasury);
        long imported = world.GalacticPrice(ColonyWorlds.Good(world, "oil"))!.Value;
        ColonyWorlds.Run(world, 24);
        Assert.True(world.State.Emitted > 0);
        Assert.True(world.Capital.IncomeYesterday >= world.State.Emitted);
        Assert.Contains(world.State.Journal[^1].Lines, l => l.Reason == MoneyReason.UnemploymentBenefit);
        ColonyWorlds.Run(world, 24 * 30);
        Assert.True(world.GalacticPrice(ColonyWorlds.Good(world, "oil"))!.Value > imported);
        world.CheckAccountingHistory();
    }

    [Fact]
    public void AShrunkenTownReturnsToSimplerNeeds()
    {
        var world = ColonyWorlds.New();
        world.Capital.Population = 5200;
        ColonyWorlds.Run(world, 24);
        Assert.Equal(1, world.Capital.Tier);
        world.Capital.Population = 4500;
        ColonyWorlds.Run(world, 24);
        Assert.Equal(1, world.Capital.Tier);
        world.Capital.Population = 3900;
        ColonyWorlds.Run(world, 24);
        Assert.Equal(0, world.Capital.Tier);
    }

    [Fact]
    public void APlantWithoutMaterialsDoesNotKeepPeopleOnWages()
    {
        var world = ColonyWorlds.New();
        var mill = world.State.Enterprises.Single(e => e.Type == "steel-mill");
        int iron = ColonyWorlds.Good(world, "iron");
        world.State.Consumed[iron] += mill.Stock[iron];
        world.TakeStock(mill.Stock, mill.Lots, iron, mill.Stock[iron]);
        foreach (var mine in world.State.Enterprises.Where(e => e.Type == "iron-mine").ToArray()) world.SetEnterpriseActive(mine.Id, false);
        ColonyWorlds.Run(world, 24);
        Assert.Equal(EnterpriseStatus.NoInputs, mill.Status);
        Assert.Equal(0, mill.Workers);
    }

    [Fact]
    public void AnImportDependentColonySurvivesItsTreasury()
    {
        var world = ColonyWorlds.New();
        foreach (var (type, bearing) in new[] { ("farm", 1.0), ("refinery", 2.0), ("goods-factory", 4.0) })
            Assert.True(Enumerable.Range(0, 32).Any(k => world.BuildEnterprise(type, ColonyWorlds.Near(world, world.Capital.Position, 18 + k * .5, bearing + k * .4)).Ok), type);
        world.AdvanceHours(24 * 180);
        Drain(world, Ledger.Treasury);
        int lowest = int.MaxValue;
        for (int day = 0; day < 540; day++)
        {
            world.AdvanceHours(24);
            lowest = (int)Math.Min(lowest, world.Capital.Population);
        }
        Assert.True(lowest > 3000, $"Lowest population {lowest}.");
        world.CheckInvariants();
        world.CheckAccountingHistory();
    }

    [Fact]
    public void VersionSevenSavesReceiveMarketState()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 30);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 7;
        foreach (string field in new[] { "Shortage", "GalacticPressure", "Emitted" }) node.Remove(field);
        var restored = ColonyWorld.Restore(world.Config, JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.Equal(world.State.MarketPrice, restored.State.MarketPrice);
        ColonyWorlds.Run(restored, 48);
    }
}
