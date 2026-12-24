using System.Diagnostics;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

internal static class ColonyWorlds
{
    private static readonly Lazy<string> Json = new(() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "colony.json")));
    private static readonly Lazy<string> Catalog = new(() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "economy-catalog.json")));
    public static string ConfigJson => Json.Value;
    public static string CatalogJson => Catalog.Value;
    public static ColonyConfig Config => ColonyConfig.Parse(Json.Value, Catalog.Value);
    public static ColonyWorld New(ulong? seed = null) => ColonyWorld.Create(Config with { NaturalLandscape = false }, seed); // Fixed dry starting scenario for economy fixtures.

    public static void Run(ColonyWorld world, int hours)
    {
        for (int i = 0; i < hours; i++) { world.AdvanceOneHour(); world.CheckInvariants(); }
    }
    public static int Good(ColonyWorld world, string id) => world.Config.GoodIndex(id);
    public static Dir Near(ColonyWorld world, Dir at, double km, double bearing = 0) => at.Offset(bearing, km / world.RadiusKm);
    /// <summary>Free state plots of a resource, nearest to the given point first.</summary>
    public static List<PlotRef> FreePlots(ColonyWorld world, string good, Dir near) =>
        world.Plots.Where(p => p.Basin.Good == Good(world, good) && p.Owner == Owner.State && world.State.Enterprises.All(e => e.Cell != p.Cell) &&
            world.State.Projects.All(x => x.Cell != p.Cell))
            .OrderBy(p => world.Grid.Center(p.Cell).AngleTo(near)).ThenBy(p => p.Cell).ToList();
    public static double Km(ColonyWorld world, PlotRef plot, Dir to) => world.DistanceKm(world.Grid.Center(plot.Cell), to);
    /// <summary>Makes the next daily review see coal selling at five times its opening price, with spare hands in the capital.</summary>
    public static void TemptWithCoal(ColonyWorld world)
    {
        world.Capital.Population = 4500;
        world.AdvanceHours(23 - (int)(world.Hour % 24));
        int coal = Good(world, "coal");
        world.State.TradedToday[coal] = 1_000_000;
        world.State.TradedValueToday[coal] = ColonyWorld.OpeningPrices(world.Config)[coal] * 5 * 1000;
        Run(world, 1);
    }
}

public sealed class ColonyConfigTests
{
    private static void Rejects(Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(ColonyWorlds.ConfigJson)!.AsObject();
        edit(root);
        Assert.Throws<ArgumentException>(() => ColonyConfig.Parse(root.ToJsonString(), ColonyWorlds.CatalogJson));
    }

    [Fact] public void ShippedConfigIsValid() => Assert.Equal(20, ColonyWorlds.Config.Goods.Length);
    [Fact] public void SixMineableResources() => Assert.Equal(6, ColonyWorlds.Config.Basins.Length);
    [Fact] public void GuaranteesCannotExceedTheBasinCount() => Rejects(o => o["basins"]![4]!["guaranteeCount"] = 2);
    [Fact] public void MinesNeedRoomForTheStartLevel() => Rejects(o => o["enterprises"]![1]!["maxLevel"] = 1);
    [Fact] public void FactoriesNeedPositiveLevels() => Rejects(o => o["enterprises"]![0]!["maxLevel"] = 0);
    [Fact] public void BasinsSpanSeveralPlots() => Rejects(o => o["land"]!["sizes"]![0]!["minKm"] = 15);
    [Fact] public void MissingSectionIsRejected() => Rejects(o => o.Remove("market"));
    [Fact] public void UnknownFieldIsRejected() => Rejects(o => o["planetRadiusKmm"] = 5);
    [Fact] public void NumericEnumIsRejected() => Rejects(o => o["goods"]![0]!["kind"] = 0);
    [Fact] public void UnknownGoodInRecipeIsRejected() => Rejects(o => o["enterprises"]![7]!["inputs"]![0]!["good"] = "unobtainium");
    [Fact] public void RoadsMustBeCheaperThanOffroad() => Rejects(o => o["transport"]!["roadPerTonneKm"] = 1000);
    [Fact] public void InvalidFactoryCycleIsRejected() => Rejects(o => o["enterprises"]![7]!["cycleHours"] = 0);
    [Fact] public void NormsNeedOneValuePerTier() => Rejects(o => o["needs"]![0]!["gramsPerCapitaDay"] = new JsonArray(1500, 1600));
}

public sealed class ColonyGenerationTests
{
    [Fact]
    public void SameSeedGivesSameWorldAndDifferentSeedsDiffer()
    {
        Assert.Equal(ColonyWorlds.New(7).StateHash(), ColonyWorlds.New(7).StateHash());
        Assert.NotEqual(ColonyWorlds.New(7).StateHash(), ColonyWorlds.New(8).StateHash());
    }

    [Theory]
    [InlineData(1UL)] [InlineData(2UL)] [InlineData(99UL)] [InlineData(20261215UL)]
    public void FewBasinsPerResourceWithBasicOnesNearTheFirstColony(ulong seed)
    {
        var world = ColonyWorlds.New(seed);
        var capital = world.Capital.Position;
        var centers = world.Grid.Centers;
        foreach (var rule in world.Config.Basins)
        {
            int good = ColonyWorlds.Good(world, rule.Good);
            var basins = world.State.Basins.Where(b => b.Good == good).ToList();
            Assert.InRange(basins.Count, rule.MinCount, rule.MaxCount);
            for (int i = 0; i < basins.Count; i++)
            {
                double nearest = basins[i].Cells.Min(c => world.DistanceKm(centers[c], capital));
                if (i < rule.GuaranteeCount) Assert.InRange(nearest, rule.GuaranteeMinKm, rule.GuaranteeMaxKm);
                else Assert.True(nearest >= rule.OthersMinKm, $"{rule.Good} basin {i} comes {nearest:0} km from the start.");
                Assert.True(basins[i].Cells.Length >= 4, "A basin spans several plots.");
            }
        }
        Assert.Equal(world.State.Basins.Sum(b => b.Cells.Length), world.State.Basins.SelectMany(b => b.Cells).Distinct().Count());
    }

    [Fact]
    public void BasinsDifferInSizeAndShapeAndAreRichestInTheMiddle()
    {
        var basins = new[] { 1UL, 2UL, 3UL, 4UL, 5UL, 6UL }.SelectMany(s => ColonyWorlds.New(s).State.Basins).ToList();
        var plotCounts = basins.Select(b => b.Cells.Length).ToList();
        Assert.True(plotCounts.Distinct().Count() > basins.Count / 3, "Sizes are not drawn from a few fixed values.");
        Assert.True(plotCounts.Max() >= 4 * plotCounts.Min(), "Small and large basins both occur.");
        // Bigger size bands are rarer.
        Assert.True(basins.Count(b => b.SizeKm >= 250) < basins.Count(b => b.SizeKm < 70));
        var world = ColonyWorlds.New(1);
        Assert.Contains(world.State.Basins, b => b.Cells.Length >= 40);
        foreach (var b in world.State.Basins.Where(b => b.Cells.Length >= 12))
        {
            var byDistance = b.Cells.Select((c, i) => (Km: world.DistanceKm(world.Grid.Center(c), b.Center), Tonnes: b.InitialGrams[i]))
                .OrderBy(x => x.Km).ToList();
            int half = byDistance.Count / 2;
            Assert.True(byDistance.Take(half).Average(x => x.Tonnes) > byDistance.Skip(half).Average(x => x.Tonnes), "Plots near the centre hold more.");
            // An irregular outline: the plots do not fill the disc out to the farthest one.
            double far = byDistance[^1].Km;
            int disc = world.Grid.Centers.Count(c => world.DistanceKm(c, b.Center) <= far);
            if (b.Cells.Length >= 40) Assert.True(b.Cells.Length < disc * 0.9, $"Basin outline is not a plain disc ({b.Cells.Length} of {disc} plots).");
        }
    }

    [Fact]
    public void GridMapsPointsToCellsConsistently()
    {
        var world = ColonyWorlds.New();
        var grid = world.Grid;
        foreach (int cell in new[] { 0, 1, grid.CellCount / 3, grid.CellCount / 2 + 17, grid.CellCount - 1 })
        {
            Assert.Equal(cell, grid.CellOf(grid.Center(cell)));
            var neighbors = grid.Neighbors(cell);
            Assert.Equal(4, neighbors.Distinct().Count());
            foreach (int n in neighbors) Assert.InRange(world.DistanceKm(grid.Center(n), grid.Center(cell)), 5, 15);
        }
    }

    [Fact]
    public void StartHasOneColonyWithStateEnterprisesAndOpeningMoney()
    {
        var world = ColonyWorlds.New();
        Assert.Single(world.State.Cities);
        Assert.Equal(3000, world.Capital.Population);
        Assert.Equal(["farm", "coal-mine", "iron-mine", "steel-mill"], world.State.Enterprises.Select(e => e.Type));
        Assert.All(world.State.Enterprises, e => Assert.Equal(Owner.State, e.Owner));
        foreach (var mine in world.State.Enterprises.Where(e => e.Cell is not null))
        {
            Assert.Equal(world.Config.Land.StartMineLevel, mine.Level);
            Assert.Equal(Owner.State, world.PlotAt(mine.Cell!.Value)!.Value.Owner);
            Assert.True(world.DistanceKm(mine.Position, world.Capital.Position) <= world.Config.City.CommuteKm);
        }
        Assert.True(world.State.Ledger.Balance(Ledger.Treasury) > 0);
        Assert.Equal(0, world.State.Ledger.Sum());
    }
}

public sealed class ColonyEconomyTests
{
    [Fact]
    public void MonthOfPlayKeepsMoneyAndGoodsBalancedAndIsDeterministic()
    {
        var a = ColonyWorlds.New(); var b = ColonyWorlds.New();
        ColonyWorlds.Run(a, 30 * 24);
        b.AdvanceHours(30 * 24);
        Assert.Equal(a.StateHash(), b.StateHash());
        Assert.True(a.Capital.Population > 3000, "Fed and heated colonists should grow slowly.");
        Assert.True(a.State.Produced[ColonyWorlds.Good(a, "food")] > 0);
    }

    [Fact]
    public void OneGameHourIsCheap()
    {
        var world = ColonyWorlds.New();
        var watch = Stopwatch.StartNew();
        world.AdvanceHours(90 * 24);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"90 days took {watch.Elapsed}.");
    }

    [Fact]
    public void ColonyWithoutMoneyStarvesAndShrinks()
    {
        var world = ColonyWorlds.New();
        var city = world.Capital;
        long account = Ledger.CityAccount(city.Id);
        world.Pay(account, Ledger.Treasury, world.State.Ledger.Balance(account), MoneyReason.IncomeTax);
        int food = ColonyWorlds.Good(world, "food");
        // Remove household food from the economy as recorded consumption, keeping the goods balance exact.
        world.State.Consumed[food] += city.Stock[food];
        world.TakeStock(city.Stock, city.Lots, food, city.Stock[food]);
        // Nobody works, and even the living minimum is taxed away for the test as soon as it arrives.
        foreach (var e in world.State.Enterprises.ToArray()) Assert.True(world.SetEnterpriseActive(e.Id, false).Ok);
        for (int h = 0; h < 6 * 24; h++)
        {
            world.AdvanceOneHour();
            world.Pay(account, Ledger.Treasury, world.State.Ledger.Balance(account), MoneyReason.IncomeTax);
            world.State.Consumed[food] += city.Stock[food];
            world.TakeStock(city.Stock, city.Lots, food, city.Stock[food]);
            world.CheckInvariants();
        }
        Assert.True(city.Population < 3000);
        Assert.True(city.WellbeingPermille < world.Config.City.GrowthThresholdPermille);
    }

    [Fact]
    public void LargerSettlementUnlocksNewNeeds()
    {
        var world = ColonyWorlds.New();
        world.Capital.Population = 5200;
        ColonyWorlds.Run(world, 24);
        Assert.Equal(1, world.Capital.Tier);
        int goods = ColonyWorlds.Good(world, "goods");
        ColonyWorlds.Run(world, 24);
        Assert.True(world.Capital.RequiredYesterday[goods] > 0, "Consumer goods become a need of a settlement.");
    }

    [Fact]
    public void RawResourceWithoutLocalSupplyIsImportedFromTheGalaxyAtItsPrice()
    {
        var world = ColonyWorlds.New();
        var result = world.BuildEnterprise("refinery", ColonyWorlds.Near(world, world.Capital.Position, 10, 2));
        Assert.True(result.Ok, result.Message);
        ColonyWorlds.Run(world, 14 * 24);
        int oil = ColonyWorlds.Good(world, "oil"), fuel = ColonyWorlds.Good(world, "fuel");
        var refinery = world.State.Enterprises.Single(e => e.Type == "refinery");
        Assert.True(world.State.ExternalInflow[oil] > 0, "Oil came from outside the system.");
        Assert.True(world.State.Ledger.Balance(Ledger.Galaxy) > -world.Config.Start.Treasury * 1000 * 10);
        Assert.True(world.State.Produced[fuel] > 0, "Imported oil was refined.");
        Assert.True(refinery.LastInputPrice[oil] >= world.Config.Goods[oil].GalacticPrice);
    }

    [Fact]
    public void BuyersPreferTheCheaperDeliveredOffer()
    {
        var world = ColonyWorlds.New();
        int coal = ColonyWorlds.Good(world, "coal");
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        ColonyWorlds.Run(world, 24);
        mine.Price[coal] = world.Config.Goods[coal].GalacticPrice!.Value * 5;
        var city = world.Capital;
        world.State.Consumed[coal] += city.Stock[coal];
        world.TakeStock(city.Stock, city.Lots, coal, city.Stock[coal]);
        long before = world.State.ExternalInflow[coal];
        ColonyWorlds.Run(world, 2);
        Assert.True(world.State.ExternalInflow[coal] > before, "An urgent buyer took the cheaper galactic coal over the overpriced mine.");
    }
}

public sealed class ColonyConstructionTests
{
    [Fact]
    public void EnterpriseIsBuiltFromSteelBoughtOnTheMarket()
    {
        var world = ColonyWorlds.New();
        long treasury = world.State.Ledger.Balance(Ledger.Treasury);
        var result = world.BuildEnterprise("farm", ColonyWorlds.Near(world, world.Capital.Position, 12, 3));
        Assert.True(result.Ok, result.Message);
        Assert.True(world.State.Ledger.Balance(Ledger.Treasury) < treasury);
        ColonyWorlds.Run(world, 6 * 24);
        Assert.Equal(2, world.State.Enterprises.Count(e => e.Type == "farm"));
        Assert.DoesNotContain(world.State.Projects, p => p.Type == "farm");
    }

    [Fact]
    public void MinesGoOnFreeStatePlotsOfTheirResourceNearACity()
    {
        var world = ColonyWorlds.New();
        var capital = world.Capital.Position;
        var usedIron = world.State.Enterprises.Single(e => e.Type == "iron-mine");
        Assert.False(world.BuildEnterprise("iron-mine", usedIron.Position).Ok, "One mine per plot.");
        Assert.False(world.BuildEnterprise("coal-mine", usedIron.Position).Ok, "Coal is not mined on an iron plot.");
        var farCopper = ColonyWorlds.FreePlots(world, "copper", capital).Last();
        Assert.False(world.BuildEnterprise("copper-mine", world.Grid.Center(farCopper.Cell)).Ok, "No city to staff it.");
        var outside = Enumerable.Range(1, 60).Select(k => ColonyWorlds.Near(world, capital, 2 * k, k)).First(p => world.PlotAt(p) is null);
        Assert.False(world.BuildEnterprise("coal-mine", outside).Ok, "A mine needs a basin plot.");
        Assert.False(world.BuildEnterprise("farm", ColonyWorlds.Near(world, capital, 500)).Ok);
        // The same basin takes a second mine on another plot.
        var secondCoal = ColonyWorlds.FreePlots(world, "coal", capital).First();
        var result = world.BuildEnterprise("coal-mine", world.Grid.Center(secondCoal.Cell));
        Assert.True(result.Ok, result.Message);
        Assert.Equal(secondCoal.Cell, world.State.Projects[^1].Cell);
    }

    [Fact]
    public void MineLevelAddsWorkerPlacesAndOutputFollowsTheWorkers()
    {
        var world = ColonyWorlds.New();
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        var type = world.TypeOf(mine);
        world.Capital.Population = 5000;
        Assert.True(world.UpgradeEnterprise(mine.Id).Ok);
        Assert.False(world.UpgradeEnterprise(mine.Id).Ok, "One expansion at a time.");
        ColonyWorlds.Run(world, 8 * 24);
        Assert.Equal(world.Config.Land.StartMineLevel + 1, mine.Level);
        Assert.Equal(type.Workers * mine.Level, world.Snapshot().Enterprises.Single(e => e.Id == mine.Id).RequiredWorkers);
        Assert.True(mine.Workers > type.Workers * world.Config.Land.StartMineLevel, "The new places were filled.");
        // Output per worker is fixed: a full day at full staff yields exactly level × output × 24 (unless idle or full).
        ColonyWorlds.Run(world, 24);
        long expectedPerDay = mine.Workers * type.Outputs[0].Kg * 1000 / type.Workers * 24;
        if (mine.Status == EnterpriseStatus.Working) Assert.InRange(mine.ProducedYesterday, expectedPerDay * 9 / 10, expectedPerDay * 11 / 10);
        mine.Level = type.MaxLevel;
        Assert.False(world.UpgradeEnterprise(mine.Id).Ok, "No level above the maximum.");
    }

    [Fact]
    public void ExhaustedPlotStopsItsMine()
    {
        var world = ColonyWorlds.New();
        var mine = world.State.Enterprises.Single(e => e.Type == "iron-mine");
        var plot = world.PlotAt(mine.Cell!.Value)!.Value;
        // Leave three hours of ore; the rest counts as already mined out of the ground (not into the economy).
        plot.Basin.RemainingGrams[plot.Index] = 3 * 300_000;
        ColonyWorlds.Run(world, 2 * 24);
        Assert.Equal(0, plot.Basin.RemainingGrams[plot.Index]);
        Assert.Equal(EnterpriseStatus.Depleted, mine.Status);
        Assert.Equal(0, mine.Workers);
    }

    [Fact]
    public void NewColonyIsFoundedFarEnoughAwayAndReceivesColonists()
    {
        var world = ColonyWorlds.New();
        Assert.False(world.FoundCity(ColonyWorlds.Near(world, world.Capital.Position, 20), "Слишком близко").Ok);
        var result = world.FoundCity(ColonyWorlds.Near(world, world.Capital.Position, 200, 1), "Вторая");
        Assert.True(result.Ok, result.Message);
        ColonyWorlds.Run(world, 15 * 24);
        var second = Assert.Single(world.State.Cities, c => c.Name == "Вторая");
        Assert.InRange(second.Population, world.Config.City.Colonists * 9 / 10, world.Config.City.Colonists * 2);
    }

    [Fact]
    public void MagistralMakesHaulageCheaperAndFasterAndHasCapacity()
    {
        var world = ColonyWorlds.New();
        Dir a = world.Capital.Position, b = ColonyWorlds.Near(world, a, 300, 1);
        var offroad = world.RouteFor(a, b);
        Dir nearA = ColonyWorlds.Near(world, a, 15, 4), nearB = ColonyWorlds.Near(world, b, 15, 4);
        var besideBefore = world.RouteFor(nearA, nearB);
        Assert.True(world.BuildRoad(a, b).Ok);
        Assert.False(world.BuildRoad(a, b).Ok);
        ColonyWorlds.Run(world, 12 * 24);
        Assert.Single(world.State.Roads);
        var road = world.RouteFor(a, b);
        Assert.True(road.CostPerKg < offroad.CostPerKg / 5);
        Assert.True(road.Hours < offroad.Hours);
        Assert.NotEmpty(road.Roads);
        // A point beside the road still benefits: short off-road legs onto the magistral.
        var beside = world.RouteFor(nearA, nearB);
        Assert.True(beside.CostPerKg < besideBefore.CostPerKg / 2);
        Assert.True(beside.RoadKm > 0);
    }
}

public sealed class ColonyLandTests
{
    [Fact]
    public void StatePlotIsSoldToPrivateCapitalForItsExpectedProfit()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.TemptWithCoal(world);
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position).First();
        var quote = world.QuotePlot(plot.Cell);
        Assert.True(quote.Offer > 0, quote.Reason);
        long treasury = world.State.Ledger.Balance(Ledger.Treasury), investors = world.State.Ledger.Balance(Ledger.Investors);
        Assert.True(world.SellPlot(plot.Cell).Ok);
        Assert.Equal(treasury + quote.Offer, world.State.Ledger.Balance(Ledger.Treasury));
        Assert.Equal(investors - quote.Offer, world.State.Ledger.Balance(Ledger.Investors));
        Assert.Equal(Owner.Private, world.PlotAt(plot.Cell)!.Value.Owner);
        Assert.False(world.SellPlot(plot.Cell).Ok, "Sold land is no longer the state's.");
        Assert.False(world.BuildEnterprise("coal-mine", world.Grid.Center(plot.Cell)).Ok, "The state cannot build on private land.");
        world.CheckInvariants();
    }

    [Fact]
    public void LandWithoutWorkersOrWithAMineIsNotForSale()
    {
        var world = ColonyWorlds.New();
        var far = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position).Last();
        Assert.Equal(0, world.QuotePlot(far.Cell).Offer);
        Assert.False(world.SellPlot(far.Cell).Ok);
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        Assert.False(world.SellPlot(mine.Cell!.Value).Ok);
    }

    [Fact]
    public void PrivateOwnerBuildsOnItsPlotAndExpandsAFullyStaffedMine()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.TemptWithCoal(world);
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position).First();
        Assert.True(world.SellPlot(plot.Cell).Ok);
        ColonyWorlds.TemptWithCoal(world);
        var project = Assert.Single(world.State.Projects, p => p.Owner == Owner.Private && p.Cell != null);
        Assert.Equal(plot.Cell, project.Cell);
        for (int day = 0; day < 8 && !world.State.Enterprises.Any(e => e.Owner == Owner.Private && e.Cell != null); day++) ColonyWorlds.Run(world, 24);
        var mine = Assert.Single(world.State.Enterprises, e => e.Owner == Owner.Private && e.Cell != null);
        Assert.Equal(plot.Cell, mine.Cell);
        // A lucrative market: the owner expands its own mine, taking people from services if need be.
        Project? Upgrade() => world.State.Projects.SingleOrDefault(p => p.Kind == ProjectKind.Upgrade && p.EnterpriseId == mine.Id);
        for (int day = 0; day < 14 && Upgrade() is null; day++) ColonyWorlds.TemptWithCoal(world);
        var upgrade = Upgrade();
        Assert.NotNull(upgrade);
        Assert.Equal(Owner.Private, upgrade.Owner);
        Assert.False(world.UpgradeEnterprise(mine.Id).Ok, "The player does not expand private mines.");
    }

    [Fact]
    public void WithoutLandPrivateCapitalBuildsNoMines()
    {
        var world = ColonyWorlds.New();
        for (int day = 0; day < 3; day++) ColonyWorlds.TemptWithCoal(world);
        Assert.DoesNotContain(world.State.Projects, p => p.Owner == Owner.Private && p.Cell != null);
    }
}

public sealed class ColonySaveTests
{
    [Fact]
    public void SaveAndLoadContinueIdentically()
    {
        var world = ColonyWorlds.New();
        world.BuildRoad(world.Capital.Position, ColonyWorlds.Near(world, world.Capital.Position, 120, 2));
        ColonyWorlds.TemptWithCoal(world);
        Assert.True(world.SellPlot(ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)[0].Cell).Ok);
        ColonyWorlds.Run(world, 5 * 24 + 7);
        string json = world.ExportJson();
        var restored = ColonyWorld.Restore(world.Config, System.Text.Json.JsonSerializer.Deserialize<ColonyState>(json, ColonyWorld.SaveOptions())!);
        Assert.Equal(world.StateHash(), restored.StateHash());
        world.AdvanceHours(72); restored.AdvanceHours(72);
        Assert.Equal(world.StateHash(), restored.StateHash());
    }

    [Fact]
    public async Task SaveOfAnOlderVersionIsSetAsideInsteadOfBlockingSaving()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ultfront-colony-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"formatVersion":1,"modelVersion":"colony-1","contentVersion":"colony-config-1","sha256":"00","payload":{}}""");
            using var host = new Ultfront.Simulation.Application.ColonyHost(ColonyWorlds.Config);
            await host.SaveAsync(path);
            Assert.True(File.Exists(path + ".old"), "The old save is kept aside.");
            await host.LoadAsync(path);
            // A corrupt file of the current kind still blocks the save, as the store guards against.
            File.WriteAllText(path, "not json at all");
            await Assert.ThrowsAnyAsync<Exception>(() => host.SaveAsync(path));
        }
        finally
        {
            foreach (var suffix in new[] { "", ".bak", ".old" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public async Task HostSavesThroughTheChecksummedStore()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ultfront-colony-{Guid.NewGuid():N}.json");
        try
        {
            using var host = new Ultfront.Simulation.Application.ColonyHost(ColonyWorlds.Config);
            await host.Step(30);
            await host.SaveAsync(path);
            long hour = host.Latest.World.Hour;
            await host.Step(10);
            await host.LoadAsync(path);
            Assert.Equal(hour, host.Latest.World.Hour);
            long mine = host.Latest.World.Enterprises.First(e => e.Cell is not null).Id;
            Assert.True((await host.Send(w => w.UpgradeEnterprise(mine))).Ok);
            Assert.Contains(host.Latest.World.Enterprises, e => e.Id == mine && e.Upgrading);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }
}
