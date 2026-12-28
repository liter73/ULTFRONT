using System.Diagnostics;
using System.Text.Json;
using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class SupplyBaselineTests
{
    private static CommandResult Start(ColonyWorld w) =>
        w.FoundCity(ColonyWorlds.Near(w, w.Capital.Position, 130), "Порт");

    [Theory]
    [InlineData("idle", 7UL)]
    [InlineData("export", 7UL)]
    [InlineData("factories", 7UL)]
    [InlineData("empty", 99UL)]
    [InlineData("city", 7UL)]
    [InlineData("cancel", 7UL)]
    [InlineData("stop", 7UL)]
    public void ThirtyDays(string scenario, ulong seed)
    {
        var w = ColonyWorlds.New(seed);
        var s = w.State;
        if (scenario == "export") Assert.True(w.SetTrade(0, true).Ok);
        if (scenario == "factories")
        {
            Assert.True(w.BuildEnterprise("refinery", ColonyWorlds.Near(w, w.Capital.Position, 10, 2)).Ok);
            Assert.True(w.BuildEnterprise("goods-factory", ColonyWorlds.Near(w, w.Capital.Position, 15, 4)).Ok);
        }
        if (scenario == "empty")
        {
            w.Pay(Ledger.Treasury, Ledger.Galaxy, s.Ledger.Balance(Ledger.Treasury), MoneyReason.ColonyFounding);
            Assert.False(Start(w).Ok);
        }
        Project? site = null;
        if (scenario is "city" or "cancel" or "stop")
        {
            Assert.True(Start(w).Ok);
            site = s.Projects.Single(p => p.Kind == ProjectKind.City);
        }
        var mill = s.Enterprises.Single(e => e.Type == "steel-mill");
        if (scenario == "stop") Assert.True(w.SetEnterpriseActive(mill.Id, false).Ok);
        long? dispatch = null, arrival = null, work = null, finished = null;
        var days = new List<object>();
        long memory = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        for (int h = 1; h <= 720; h++)
        {
            if (h == 73 && scenario == "stop") Assert.True(w.SetEnterpriseActive(mill.Id, true).Ok);
            w.AdvanceOneHour();
            if (site is not null)
            {
                if (site.SteelInTransit > 0 && dispatch is null)
                {
                    dispatch = h;
                    if (scenario == "cancel") Assert.True(w.CancelProject(site.Id).Ok);
                }
                if (site.SteelDelivered > 0) arrival ??= h;
                if (!site.Cancelled && site.HoursLeft < site.HoursTotal) work ??= h;
                if (s.Cities.Count > 1) finished ??= h;
            }
            if (h % 24 != 0) continue;
            w.CheckInvariants();
            days.Add(new
            {
                h, shortageG = s.Shortage.ToArray(), prices = w.Capital.LastPrice.ToArray(),
                jobs = s.Cities.Sum(c => c.Employed), labor = s.Cities.Sum(c => c.LaborForce),
                treasury = s.Ledger.Balance(Ledger.Treasury), importsG = s.ImportedYesterday.ToArray(),
                s.ImportSpendYesterday, spoiledG = s.Spoiled.ToArray()
            });
        }
        clock.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - memory;
        if (Environment.GetEnvironmentVariable("ULTFRONT_BASELINE") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, scenario + ".json"), JsonSerializer.Serialize(new
            {
                scenario, seed, s.GoodIds, dispatch, arrival, work, finished, clock.ElapsedMilliseconds,
                allocated, bytes = JsonSerializer.SerializeToUtf8Bytes(s, ColonyWorld.SaveOptions()).Length, days
            }));
        }
        if (scenario is "city" or "stop")
        {
            Assert.True(dispatch < arrival && arrival <= work && work <= finished);
            Assert.Equal(site!.HoursTotal, finished - work + 1);
        }
        if (scenario == "cancel") { Assert.NotNull(dispatch); Assert.Single(s.Cities); Assert.DoesNotContain(site!, s.Projects); }
        if (scenario == "stop") Assert.True(dispatch > 72);
        if (scenario == "factories") Assert.True(s.Produced[w.Config.GoodIndex("fuel")] > 0);
    }

    [Fact]
    public async Task ReloadOnTheWayPreservesEveryDeliveryAndTheOpeningDay()
    {
        using var host = new ColonyHost(ColonyWorlds.Config with { NaturalLandscape = false }, 7);
        Assert.True((await host.Send(Start)).Ok);
        for (int i = 0; i < 72 && !await host.Ask(w => w.State.Projects.Any(p => p.SteelInTransit > 0)); i++)
            await host.Step();
        Assert.True(await host.Ask(w => w.State.Projects.Any(p => p.Kind == ProjectKind.City && p.SteelInTransit > 0)));
        string file = Path.Combine(Path.GetTempPath(), $"ultfront-supply-{Guid.NewGuid():N}.json");
        try
        {
            await host.SaveAsync(file);
            var checkpoints = new List<(long Hour, string Hash)>();
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) await host.LoadAsync(file);
                for (int i = 0; ; i++)
                {
                    var point = await host.Ask(w => (w.Hour, Hash: w.StateHash()));
                    if (pass == 0) checkpoints.Add(point);
                    else Assert.True(checkpoints[i] == point, $"First divergent checkpoint at hour {point.Hour}");
                    if (point.Hour == 720) break;
                    await host.Step((int)Math.Min(i < 12 ? 1 : 24, 720 - point.Hour));
                }
                Assert.Equal(2, await host.Ask(w => w.State.Cities.Count));
            }
        }
        finally { File.Delete(file); }
    }
}
