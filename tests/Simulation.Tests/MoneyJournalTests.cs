using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Ultfront.Simulation.Persistence;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class MoneyJournalTests
{
    private static long[] Opening(ColonyWorld world, int day) =>
        day == 0 ? world.State.JournalBase : world.State.Journal[day - 1].SectorClosing;

    /// <summary>A busy world: a second colony, a magistral and a private mine on land bought from the state.</summary>
    private static ColonyWorld Busy()
    {
        var world = ColonyWorlds.New();
        Dir capital = world.Capital.Position;
        Assert.True(world.FoundCity(ColonyWorlds.Near(world, capital, 200, 1), "Вторая").Ok);
        Assert.True(world.BuildRoad(ColonyWorlds.Near(world, capital, 5, 2), ColonyWorlds.Near(world, capital, 120, 2)).Ok);
        ColonyWorlds.TemptWithCoal(world);
        Assert.True(world.SellPlot(ColonyWorlds.FreePlots(world, "coal", capital)[0].Cell).Ok);
        ColonyWorlds.TemptWithCoal(world);
        return world;
    }

    [Fact]
    public void EverySectorReconcilesEveryDay()
    {
        var world = Busy();
        ColonyWorlds.Run(world, 25 * 24);
        Assert.Contains(world.State.Enterprises, e => e.Owner == Owner.Private);
        var days = world.State.Journal;
        Assert.True(days.Count >= 20);
        for (int d = 0; d < days.Count; d++)
        {
            var change = new long[ColonyWorld.SectorCount];
            foreach (var l in days[d].Lines)
            {
                Assert.True(l.Amount > 0);
                change[(int)l.FromSector] -= l.Amount;
                change[(int)l.ToSector] += l.Amount;
            }
            for (int s = 0; s < ColonyWorld.SectorCount; s++)
                Assert.Equal(days[d].SectorClosing[s], Opening(world, d)[s] + change[s]);
            Assert.Equal(0, change.Sum());
            Assert.Equal(0, days[d].SectorClosing.Sum());
        }
        // The report of the whole window adds up the same way, with construction escrow left out as internal.
        foreach (var s in world.Finance().Window!.Sectors)
        {
            Assert.Equal(s.Closing, s.Opening + s.In - s.Out);
            Assert.Equal(s.In, s.Incoming.Sum(f => f.Amount));
            Assert.Equal(s.Out, s.Outgoing.Sum(f => f.Amount));
            Assert.DoesNotContain(s.Incoming.Concat(s.Outgoing), f => ColonyWorld.IsInternal(f.Reason));
        }
        var all = days.SelectMany(d => d.Lines).ToList();
        foreach (var reason in new[] { MoneyReason.Sale, MoneyReason.Import, MoneyReason.Haulage, MoneyReason.Wages, MoneyReason.IncomeTax,
                     MoneyReason.ProfitTax, MoneyReason.PublicSpending, MoneyReason.LeaderSalary, MoneyReason.ConstructionWork })
            Assert.Contains(all, l => l.Reason == reason);
        Assert.Contains(all, l => l.FromSector == MoneySector.PrivateEnterprises && l.Reason == MoneyReason.ProfitTax && l.ToSector == MoneySector.Government);
    }

    [Fact]
    public void EveryTransferIsJournaled()
    {
        var world = ColonyWorlds.New();
        world.State.Ledger.Transfer(Ledger.Treasury, Ledger.Investors, 1000);
        Assert.Throws<InvalidOperationException>(world.CheckInvariants);
    }

    [Fact]
    public void LandSaleIsJournaledAtExactlyTheOffer()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.TemptWithCoal(world);
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)[0];
        long offer = world.QuotePlot(plot.Cell).Offer;
        long Sold() => world.State.JournalToday.Where(l => l.Reason == MoneyReason.LandSale).Sum(l => l.Amount);
        long before = Sold();
        Assert.True(world.SellPlot(plot.Cell).Ok);
        Assert.Equal(offer, Sold() - before);
        var line = Assert.Single(world.State.JournalToday, l => l.Reason == MoneyReason.LandSale);
        Assert.Equal((Ledger.Investors, Ledger.Treasury, MoneySector.PrivateCapital, MoneySector.Government),
            (line.From, line.To, line.FromSector, line.ToSector));
        world.CheckInvariants();
    }

    [Fact]
    public void ImportsAreJournaledWithTheirGoodAndMass()
    {
        var world = ColonyWorlds.New();
        // The refinery has no oil well nearby: its oil comes from the galaxy.
        Assert.True(world.BuildEnterprise("refinery", ColonyWorlds.Near(world, world.Capital.Position, 10, 2)).Ok);
        bool seen = false;
        for (int day = 0; day < 15; day++)
        {
            ColonyWorlds.Run(world, 24);
            var imports = world.State.Journal[^1].Lines.Where(l => l.Reason == MoneyReason.Import).ToList();
            Assert.All(imports, l => Assert.True(l.Good >= 0 && l.Grams > 0 && l.ToSector == MoneySector.Galaxy));
            Assert.Equal(world.State.ImportSpendYesterday, imports.Sum(l => l.Amount));
            for (int g = 0; g < world.Config.Goods.Length; g++)
                Assert.Equal(world.State.ImportedYesterday[g], imports.Where(l => l.Good == g).Sum(l => l.Grams));
            seen |= imports.Count > 0;
        }
        Assert.True(seen, "Oil for the refinery is bought from the galaxy.");
    }

    [Fact]
    public void GrossWagesAreNetWagesPlusIncomeTax()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 3 * 24);
        int permille = world.PolicyValue(PolicyKind.IncomeTax);
        var day = world.State.Journal[^1].Lines;
        var employers = world.State.Enterprises.Where(e => day.Any(l => l.From == Ledger.EnterpriseAccount(e.Id) && l.Reason == MoneyReason.Wages)).ToArray();
        Assert.True(employers.Length >= 4);
        foreach (var e in employers)
        {
            long account = Ledger.EnterpriseAccount(e.Id);
            long net = day.Where(l => l.From == account && l.Reason == MoneyReason.Wages).Sum(l => l.Amount);
            long tax = day.Where(l => l.From == account && l.Reason == MoneyReason.IncomeTax).Sum(l => l.Amount);
            long gross = net + tax;
            Assert.True(gross > 0);
            // Tax is taken from each hour's payroll and rounded down, so it is at most one milli-credit short per hour.
            Assert.InRange(tax, gross * permille / 1000 - 24, gross * permille / 1000);
        }
    }

    [Fact]
    public void JournalKeepsTheConfiguredNumberOfDays()
    {
        var world = ColonyWorlds.New();
        int keep = world.Config.Finance.JournalDays;
        ColonyWorlds.Run(world, (keep + 5) * 24);
        Assert.Equal(keep, world.State.Journal.Count);
        var finance = world.Finance();
        Assert.Equal(world.State.Journal[0].Day, finance.Window!.FirstDay);
        Assert.Equal(finance.Window.LastDay, finance.Yesterday!.FirstDay);
        Assert.Equal(world.State.JournalBase, finance.Window.Sectors.Select(s => s.Opening).ToArray());
    }

    [Fact]
    public void SaveAndLoadKeepTheJournalAndStayDeterministic()
    {
        var world = Busy();
        ColonyWorlds.Run(world, 4 * 24 + 5);
        var restored = ColonyWorld.Restore(world.Config,
            System.Text.Json.JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!);
        Assert.Equal(world.StateHash(), restored.StateHash());
        ColonyWorlds.Run(world, 30);
        ColonyWorlds.Run(restored, 30);
        Assert.Equal(world.StateHash(), restored.StateHash());
        Assert.Equal(world.Finance().Yesterday!.Sectors.Select(s => s.In), restored.Finance().Yesterday!.Sectors.Select(s => s.In));
    }

    /// <summary>The same world written the way version 3 wrote it: no money journal.</summary>
    private static ColonyState AsVersion3(ColonyWorld world)
    {
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 3;
        foreach (var field in new[] { "JournalToday", "Journal", "JournalBase", "DayOpening" }) node.Remove(field);
        return System.Text.Json.JsonSerializer.Deserialize<ColonyState>(node.ToJsonString(), ColonyWorld.SaveOptions())!;
    }

    [Fact]
    public void VersionThreeSavesStartAnEmptyJournal()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 3 * 24 + 7);
        var restored = ColonyWorld.Restore(world.Config, AsVersion3(world));
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.Empty(restored.State.Journal);
        Assert.Null(restored.Finance().Yesterday);
        ColonyWorlds.Run(restored, 24);
        var day = Assert.Single(restored.State.Journal);
        Assert.Equal(restored.Finance().Yesterday!.Sectors.Select(s => s.Opening), restored.State.JournalBase);
        Assert.NotEmpty(day.Lines);
    }

    [Fact]
    public async Task HostLoadsASaveOfVersionThree()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ultfront-colony-{Guid.NewGuid():N}.json");
        try
        {
            var world = ColonyWorlds.New();
            ColonyWorlds.Run(world, 30);
            new SaveStore<ColonyState>(new SaveVersions(2, "colony-3", "colony-config-3"), options: ColonyWorld.SaveOptions()).Save(path, AsVersion3(world));
            using var host = new Ultfront.Simulation.Application.ColonyHost(ColonyWorlds.Config);
            await host.LoadAsync(path);
            Assert.Equal(30, host.Latest.World.Hour);
            Assert.Null(host.Latest.World.Finance.Yesterday);
            await host.SaveAsync(path);
            await host.LoadAsync(path);
            Assert.Equal(30, host.Latest.World.Hour);
        }
        finally
        {
            foreach (var suffix in new[] { "", ".bak", ".old" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public void JournalLengthIsValidated()
    {
        var root = JsonNode.Parse(ColonyWorlds.ConfigJson)!.AsObject();
        root["finance"]!["journalDays"] = 0;
        Assert.Throws<ArgumentException>(() => ColonyConfig.Parse(root.ToJsonString(), ColonyWorlds.CatalogJson));
    }
}
