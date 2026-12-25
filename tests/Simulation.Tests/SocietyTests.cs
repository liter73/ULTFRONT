using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Ultfront.Simulation.Persistence;
using Xunit;

namespace Ultfront.Simulation.Tests;

// Social groups and the eight categories (docs/rules/society.md).
public sealed class SocietyTests
{
    private const int Elite = (int)SocialCategory.Elite, Bourgeoisie = (int)SocialCategory.Bourgeoisie,
        Proletariat = (int)SocialCategory.Proletariat, Precariat = (int)SocialCategory.Precariat, SocialClass = (int)SocialCategory.SocialClass;

    private static ColonyWorld With(Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(ColonyWorlds.ConfigJson)!.AsObject();
        edit(root);
        return ColonyWorld.Create(ColonyConfig.Parse(root.ToJsonString(), ColonyWorlds.CatalogJson));
    }

    /// <summary>
    /// A colony whose population neither grows nor shrinks and whose enterprises never revise their staff on their own (they count
    /// on twice the sales they can serve and hardly look at their stock), so the only job changes are the ones a test causes.
    /// </summary>
    private static ColonyWorld Still()
    {
        var world = With(o =>
        {
            o["city"]!["maxGrowthBpPerDay"] = 0; o["city"]!["maxDeclineBpPerDay"] = 0;
            o["population"]!["lifePacePermille"] = 0; o["population"]!["situations"]!["quietDays"] = 10_000;
            o["market"]!["stockCorrectionDays"] = 100_000; o["market"]!["salesMemoryDays"] = 100_000; o["market"]!["maxStockHours"] = 20_000;
            // No service firms, which would take on everyone the plants lay off.
            foreach (var type in o["enterprises"]!.AsArray()) if ((string?)type!["site"] == "inCity") type["privateAllowed"] = false;
        });
        foreach (var e in world.State.Enterprises) for (int g = 0; g < e.UsualSales.Length; g++) e.UsualSales[g] *= 2;
        return world;
    }

    private static void RunDays(ColonyWorld world, int days) => ColonyWorlds.Run(world, days * 24 - (int)(world.Hour % 24));

    [Fact]
    public void StartPopulationSplitsIntoCategoriesThatAddUp()
    {
        var world = ColonyWorlds.New();
        var m = world.MeasureSociety();
        var capital = world.Capital;
        var rules = world.Config.Society;
        Assert.Equal(capital.Population, m.Population.Sum());
        Assert.Equal(1000, m.PopulationPermille.Sum());
        Assert.Equal(rules.CapitalLeaders + rules.StateEnterpriseDirectors * 4, m.Population[Elite]);
        Assert.Equal(0, m.Population[Bourgeoisie]);
        Assert.Equal(capital.Population - capital.LaborForce, m.Population[SocialClass]);
        Assert.Equal(capital.Employed, m.Population[Proletariat]);
        Assert.Equal(capital.Teachers + capital.Medics, m.Population[(int)SocialCategory.CreativeClass]);
        Assert.Equal(capital.Police, m.Population[(int)SocialCategory.SecurityApparatus]);
        Assert.True(capital.Teachers > 0 && capital.Medics > 0 && capital.Police > 0);
        Assert.Equal(0, m.Population[(int)SocialCategory.Army]);
        Assert.Single(world.State.SocietyHistory);
    }

    [Fact]
    public void LeadershipAndOwnersComeOutOfTheWorkforce()
    {
        var world = ColonyWorlds.New();
        var c = world.Capital;
        Assert.Equal(world.State.Enterprises.Sum(e => e.Workers), c.Employed);
        Assert.True(c.Leaders > 0 && c.Employed <= c.LaborForce - c.Leaders - c.Owners, "Leaders and owners do not hold enterprise jobs.");
    }

    [Fact]
    public void InfluenceFollowsTheMeasuredChannelsNotFixedShares()
    {
        var world = ColonyWorlds.New();
        // Before the first private firm opens, all property belongs to the state.
        RunDays(world, 2);
        var m = world.MeasureSociety();
        Assert.Equal(1000, m.InfluencePermille.Sum());
        // Administration and state property are held by the leadership; wage earners have only their own income.
        Assert.Equal(m.ChannelTotals[(int)InfluenceChannel.Administration], m.Channels[(int)InfluenceChannel.Administration][Elite]);
        Assert.Equal(m.ChannelTotals[(int)InfluenceChannel.Property], m.Channels[(int)InfluenceChannel.Property][Elite]);
        Assert.True(m.Channels[(int)InfluenceChannel.Income][Proletariat] > m.Channels[(int)InfluenceChannel.Income][Elite]);
        Assert.Equal(0, m.Channels[(int)InfluenceChannel.Income][SocialClass]);
        Assert.Equal(0, m.InfluencePermille[SocialClass]);
        Assert.True(m.InfluencePermille[Elite] > 10 * m.PopulationPermille[Elite], "A small leadership holds far more influence than its numbers.");
        // The overall share is the mean of the channel shares: with income alone it is exactly the income share.
        var incomeOnly = With(o => o["society"]!["influenceWeights"] = new JsonObject { ["income"] = 1, ["property"] = 0, ["administration"] = 0 });
        RunDays(incomeOnly, 3);
        var mi = incomeOnly.MeasureSociety();
        Assert.Equal(ColonyWorld.Permille(mi.Channels[(int)InfluenceChannel.Income]), mi.InfluencePermille);
    }

    [Fact]
    public void AttributedIncomeIsExactlyTheHouseholdIncome()
    {
        var world = ColonyWorlds.New();
        world.FoundCity(ColonyWorlds.Near(world, world.Capital.Position, 90, 1.2), "Вторая");
        long sum = 0;
        for (int day = 0; day < 12; day++)
        {
            RunDays(world, 1);
            sum += world.State.Cities.Sum(c => c.IncomeYesterday);
        }
        var m = world.MeasureSociety();
        Assert.True(world.State.Cities.Count == 2);
        Assert.Equal(sum, m.IncomeBySource.Sum());
        Assert.True(m.IncomeBySource[Elite * ColonyWorld.SourceCount + (int)IncomeSource.Salary] > 0, "The treasury pays the leadership.");
        Assert.True(m.IncomeBySource[SocialClass * ColonyWorld.SourceCount + (int)IncomeSource.Transfer] > 0, "Dependants live on public spending.");
    }

    [Fact]
    public void ColonyFiguresAreTheSumOfItsCities()
    {
        var world = ColonyWorlds.New();
        world.FoundCity(ColonyWorlds.Near(world, world.Capital.Position, 90, 1.2), "Вторая");
        RunDays(world, 10);
        var m = world.MeasureSociety();
        Assert.Equal(2, m.CityPopulation.Length);
        for (int k = 0; k < ColonyWorld.CategoryCount; k++) Assert.Equal(m.Population[k], m.CityPopulation.Sum(c => c[k]));
        Assert.Equal(world.State.Cities.Sum(c => c.Population), m.Population.Sum());
        Assert.Equal(world.Config.Society.CityLeaders, m.CityPopulation[1][Elite]);
        Assert.All(world.State.SocietyHistory, d => Assert.Equal(1000, d.InfluencePermille.Sum()));
    }

    [Fact]
    public void SellingLandMakesOwnersAndShiftsInfluenceToThem()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.TemptWithCoal(world);
        int before = world.MeasureSociety().InfluencePermille[Bourgeoisie];
        Assert.True(world.SellPlot(ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)[0].Cell).Ok);
        ColonyWorlds.TemptWithCoal(world);
        ColonyWorlds.Run(world, 8 * 24);
        Assert.Single(world.State.Enterprises, e => e.Owner == Owner.Private && e.Cell != null);
        long owners = world.State.Enterprises.Where(e => e.Owner == Owner.Private)
            .Sum(e => (world.TypeOf(e).OwnersPerLevel ?? world.Config.Society.OwnersPerPrivateLevel) * e.Level);
        var m = world.MeasureSociety();
        Assert.Equal(0, before);
        Assert.Equal(owners, m.Population[Bourgeoisie]);
        Assert.True(m.Channels[(int)InfluenceChannel.Property][Bourgeoisie] > 0);
        Assert.True(m.InfluencePermille[Bourgeoisie] > 0, "Private property gives its owners influence.");
    }

    [Fact]
    public void LayoffsPushWorkersIntoPrecariatAndRehiredWorkersStabilizeAfterThirtyDays()
    {
        var world = Still();
        int coal = ColonyWorlds.Good(world, "coal");
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        // The mill has its own reserve, so writing off the mine's coal does not stop it for lack of materials.
        var mill = world.State.Enterprises.Single(e => e.Type == "steel-mill");
        foreach (string id in new[] { "coal", "iron" }) world.Inflow(mill.Stock, mill.Lots, ColonyWorlds.Good(world, id), 1_000_000_000);
        RunDays(world, 1);
        var start = world.MeasureSociety();
        // Unsold coal piles up: the mine lays its staff off at the next daily review.
        var coalMine = world.Config.Enterprises.Single(t => t.Id == "coal-mine");
        long extra = coalMine.Outputs.Single().Kg * ColonyConfig.GramsPerKg * mine.Level * 24 * world.Config.Market.StockCorrectionDays * 4;
        world.Inflow(mine.Stock, mine.Lots, coal, extra);
        RunDays(world, 1);
        var laidOff = world.MeasureSociety();
        var day = world.State.SocietyHistory[^1];
        Assert.Equal(0, mine.Workers);
        Assert.True(day.LostStable > 0 && day.Hired == 0, "Everyone was stable, so every lost job is a stable one.");
        Assert.Equal(start.Population[Proletariat] - day.LostStable, laidOff.Population[Proletariat]);
        Assert.Equal(start.Population[Precariat] + day.LostStable, laidOff.Population[Precariat]);
        // The coal is written off; the mine hires again and the new hires stay precarious for the stable period.
        long left = mine.Stock[coal];
        world.TakeStock(mine.Stock, mine.Lots, coal, left); world.State.ExternalInflow[coal] -= left;
        RunDays(world, 1);
        long rehired = world.State.SocietyHistory[^1].Hired;
        Assert.Equal(day.LostStable, rehired);
        Assert.Equal(laidOff.Population[Precariat], world.MeasureSociety().Population[Precariat]);
        int stableAfter = world.Config.Society.StableAfterDays, rehireRecord = world.State.SocietyHistory.Count - 1;
        // The hiring day counts as the first: the recent hires become stable at the close of the last day of the period.
        RunDays(world, stableAfter - 2);
        var waiting = world.State.SocietyHistory.Skip(rehireRecord + 1).ToList();
        Assert.Equal(stableAfter - 2, waiting.Count);
        Assert.All(waiting, d => Assert.Equal(0, d.Stabilized));
        Assert.Equal(laidOff.Population[Proletariat], world.MeasureSociety().Population[Proletariat]);
        RunDays(world, 1);
        Assert.Equal(rehired, world.State.SocietyHistory[^1].Stabilized);
        Assert.Equal(start.Population[Proletariat], world.MeasureSociety().Population[Proletariat]);
        Assert.Equal(start.Population[Precariat], world.MeasureSociety().Population[Precariat]);
        // Every change of the proletariat is explained by workers who stabilized and stable workers who lost their jobs.
        var days = world.State.SocietyHistory;
        for (int i = 1; i < days.Count; i++)
            Assert.Equal(days[i - 1].Population[Proletariat] + days[i].Stabilized - days[i].LostStable, days[i].Population[Proletariat]);
    }

    [Fact]
    public void StaffFollowsSalesAndTheStockOnHand()
    {
        var world = ColonyWorlds.New();
        int coal = ColonyWorlds.Good(world, "coal");
        var mine = world.State.Enterprises.Single(e => e.Type == "coal-mine");
        var type = world.Config.Enterprises.Single(t => t.Id == "coal-mine");
        long places = type.Workers * mine.Level, perDay = type.Outputs.Single().Kg * ColonyConfig.GramsPerKg * mine.Level * 24;
        RunDays(world, 1);
        // A warehouse full of coal: nobody digs more until it is nearly sold.
        world.Inflow(mine.Stock, mine.Lots, coal, perDay * 12);
        RunDays(world, 1);
        Assert.Equal(0, mine.Workers);
        Assert.Equal(EnterpriseStatus.Overstocked, mine.Status);
        for (int day = 0; day < 60 && mine.Workers == 0; day++) RunDays(world, 1);
        Assert.InRange(mine.Workers, 1, places);
        // Once the stock has settled the mine keeps the people its usual sales need, within the drift of a few days.
        RunDays(world, 60);
        double needed = (double)places * mine.UsualSales[coal] / perDay;
        Assert.InRange(mine.Workers, needed * 0.6, needed * 1.4 + 1);
    }

    [Fact]
    public void OldHistoryIsThinnedToEveryThirtiethDay()
    {
        var world = With(o => o["society"]!["historyDays"] = 30);
        RunDays(world, 75);
        long today = world.Hour / 24;
        var history = world.State.SocietyHistory;
        Assert.All(history.Where(d => d.Day < today - 30), d => Assert.Equal(0, d.Day % 30));
        Assert.Equal(31, history.Count(d => d.Day >= today - 30));
    }

    [Fact]
    public void SplitAndPermilleAreExact()
    {
        Assert.Equal(new long[] { 3, 2, 5 }, ColonyWorld.Split(10, [1, 1, 2]));
        Assert.Equal(100, ColonyWorld.Split(100, [0, 7, 0, 3]).Sum());
        Assert.Equal(new[] { 334, 333, 333 }, ColonyWorld.Permille([1, 1, 1]));
        Assert.Equal(1000, ColonyWorld.Permille([5, 0, 999_999, 17]).Sum());
        Assert.Equal(new int[3], ColonyWorld.Permille([0, 0, 0]));
    }

    [Fact]
    public void SocietyRulesAreValidated()
    {
        var root = JsonNode.Parse(ColonyWorlds.ConfigJson)!.AsObject();
        root["society"]!["stableAfterDays"] = 0;
        Assert.Throws<ArgumentException>(() => ColonyConfig.Parse(root.ToJsonString(), ColonyWorlds.CatalogJson));
        root = JsonNode.Parse(ColonyWorlds.ConfigJson)!.AsObject();
        root["society"]!["influenceWeights"] = new JsonObject { ["income"] = 0, ["property"] = 0, ["administration"] = 0 };
        Assert.Throws<ArgumentException>(() => ColonyConfig.Parse(root.ToJsonString(), ColonyWorlds.CatalogJson));
    }

    /// <summary>The same world written the way version 2 wrote it: no social groups, no history.</summary>
    private static ColonyState AsVersion2(ColonyWorld world)
    {
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 2;
        foreach (var field in new[] { "StateIncomeLog", "HiredToday", "StabilizedToday", "LostStableToday", "SocietyHistory" }) node.Remove(field);
        foreach (var city in node["Cities"]!.AsArray())
            foreach (var field in new[] { "Leaders", "Owners", "StableWorkers", "RecentByDay", "CategoryIncomeToday", "IncomeLog" }) city!.AsObject().Remove(field);
        return System.Text.Json.JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!;
    }

    [Fact]
    public void VersionTwoSavesMigrateWithStableWorkersAndAnEmptyHistory()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 5 * 24 + 7);
        var restored = ColonyWorld.Restore(world.Config, AsVersion2(world));
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        var m = restored.MeasureSociety();
        Assert.Equal(restored.State.Cities.Sum(c => c.Population), m.Population.Sum());
        Assert.Equal(restored.Capital.Employed, restored.Capital.StableWorkers);
        Assert.Empty(restored.State.SocietyHistory);
        ColonyWorlds.Run(restored, 48);
        Assert.Equal(2, restored.State.SocietyHistory.Count);
    }

    [Fact]
    public async Task HostLoadsASaveOfThePreviousVersion()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ultfront-colony-{Guid.NewGuid():N}.json");
        try
        {
            var world = ColonyWorlds.New();
            ColonyWorlds.Run(world, 30);
            new SaveStore<ColonyState>(new SaveVersions(2, "colony-2", "colony-config-2"), options: ColonyWorld.SaveOptions()).Save(path, AsVersion2(world));
            using var host = new Ultfront.Simulation.Application.ColonyHost(ColonyWorlds.Config);
            await host.LoadAsync(path);
            Assert.Equal(30, host.Latest.World.Hour);
            Assert.Equal(host.Latest.World.Population, host.Latest.World.Society.Categories.Sum(c => c.Population));
            await host.SaveAsync(path);
            Assert.True(File.Exists(path + ".old"), "The previous-version file is kept aside when saving over it.");
            await host.LoadAsync(path);
        }
        finally
        {
            foreach (var suffix in new[] { "", ".bak", ".old" }) File.Delete(path + suffix);
        }
    }
}
