using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class RoadToOilTests(ITestOutputHelper log)
{
    private static ColonyWorld Reload(ColonyWorld w) =>
        ColonyWorld.Restore(w.Config, JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);

    private static void Accept(CommandResult result) => Assert.True(result.Ok, result.Message);

    [Fact]
    public void OilCorridorVersusImportFromSameStart()
    {
        var w = ColonyWorlds.New(7);
        var hash = w.StateHash();
        var site = Assert.IsType<OilSite>(w.ScoutOil());
        Assert.Equal(hash, w.StateHash());
        log.WriteLine($"Площадка {site.Cell}, {site.Road}");
        Accept(w.FoundCity(site.Town, "Нефтяной"));
        Accept(w.BuildRoad(w.Capital.Position, site.Town));
        ColonyWorlds.Run(w, 480);
        var road = Assert.Single(w.State.Roads);
        Assert.Equal(2, w.State.Cities.Count);
        Assert.True(road.Bridges > 0);
        Assert.Equal(site.Road.Bridges, road.Bridges);
        Assert.Equal(0, w.State.Oil.Import.Ordered);
        Accept(w.BuildEnterprise("oil-well", site.Well));
        Accept(w.BuildEnterprise("refinery", site.Refinery));
        for (int i = 0; i < 3; i++) Accept(w.BuyTruck());
        var other = Reload(w);
        Assert.Equal(w.StateHash(), other.StateHash());
        Accept(w.SetOilSource(Procurement.DomesticOil));
        Accept(other.SetOilSource(Procurement.ImportOnly));
        bool incident = false, repair = false;
        int oil = ColonyWorlds.Good(w, "oil");
        for (int h = 0; h < 1200; h++)
        {
            foreach (var run in new[] { w, other })
            {
                run.AdvanceOneHour();
                if (h % 24 == 0) run.CheckInvariants();
                var d = run.State.Fleet!;
                if (d.InTransit == 0 && d.Stock[ColonyWorlds.Good(run, "fuel")] - d.Trips.Sum(t => t.CommittedFuel()) < 400000)
                    Accept(run.ImportDepotFuel());
            }
            if (!incident && w.State.Oil.Local.Received > 0 && w.State.Shipments.Any(s => s.Good == oil && s.ViaRoad))
            {
                var old = w.RouteFor(site.Well, site.Refinery);
                Accept(w.EmergencyCloseRoad(road.Id));
                Assert.False(w.SetRoadOpen(road.Id, true).Ok);
                Assert.True(w.RouteFor(site.Well, site.Refinery).CostPerKg > old.CostPerKg);
                incident = true;
            }
            if (incident && !repair && w.RepairRoad(road.Id).Ok) repair = true;
            if (h % 200 == 0) log.WriteLine($"{h}: {w.Snapshot().Oil}, {string.Join(" ", w.State.Projects.Select(p => $"{p.Type}/{p.Order?.Wait}"))} " +
                string.Join(" ", w.State.Enterprises.Where(e => e.Type is "oil-well" or "refinery").Select(e => $"{e.Type}/{e.Workers}/{e.Status}/{e.Stock[oil]}")));
        }
        var local = w.Snapshot().Oil;
        var foreign = other.Snapshot().Oil;
        log.WriteLine($"Скважина {local}");
        log.WriteLine($"Импорт {foreign}");
        Assert.True(incident && repair && !road.Closed);
        Assert.True(local.Local.Received > 0 && local.Refined > 0 && local.ToDepot > 0 && local.Burned > 0);
        Assert.Equal(0, local.Import.Ordered);
        Assert.Equal(0, foreign.Local.Ordered);
        Assert.True(foreign.Import.Received > 0 && foreign.TotalFuel > 0);
        Assert.Equal(0, foreign.Burned);
        Assert.True(local.Local.Hours < foreign.Import.Hours);
        foreach (var run in new[] { w, other })
        {
            run.CheckInvariants();
            run.CheckAccountingHistory();
            Assert.Equal(run.StateHash(), Reload(run).StateHash());
        }
    }
}
