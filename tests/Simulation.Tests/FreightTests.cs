using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class FreightTests
{
    internal static ColonyWorld Reload(ColonyWorld w) =>
        ColonyWorld.Restore(w.Config, JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);

    private static Project Start(ColonyWorld w, long kg)
    {
        var mill = w.State.Enterprises.Single(e => e.Type == "steel-mill");
        Assert.True(w.SetEnterpriseActive(mill.Id, false).Ok);
        w.Inflow(mill.Stock, mill.Lots, w.Config.GoodIndex("steel"), kg * 1000);
        Assert.True(w.FoundCity(ColonyWorlds.Near(w, w.Capital.Position, 130), "Порт").Ok);
        return w.State.Projects.Single();
    }

    [Fact]
    public void TwoSitesAtTheSameNodeCanShareOneTruckAndStillHaveSeparateInvoices()
    {
        var w = ColonyWorlds.New(7);
        var mill = w.State.Enterprises.Single(e => e.Type == "steel-mill");
        Assert.True(w.SetEnterpriseActive(mill.Id, false).Ok);
        w.Inflow(mill.Stock, mill.Lots, w.Config.GoodIndex("steel"), 5_000_000);
        var a = w.Capital.Position;
        Assert.True(w.BuildRoad(a, ColonyWorlds.Near(w, a, 20, 1)).Ok);
        Assert.True(w.BuildRoad(a, ColonyWorlds.Near(w, a, 20, 3)).Ok);
        ColonyWorlds.Run(w, 1);
        var deliveries = w.State.Shipments.Where(x => x.BuyerKind == BuyerKind.Project).ToArray();
        Assert.Equal(2, deliveries.Length);
        Assert.Equal(2, deliveries.Select(s => s.OrderId).Distinct().Count());
        long id = Assert.Single(deliveries.Select(s => s.TripId).Distinct());
        var trip = Assert.Single(w.Capital.Hub.Runs, t => t.Id == id);
        Assert.Equal(deliveries.Sum(s => s.Grams), trip.Load);
        Assert.Equal(2, trip.Manifest.Count);
        Assert.Equal(2, w.State.Projects.Select(p => p.Order!.Lines.Single().PaymentId).Distinct().Count());
        ColonyWorlds.Run(w, (int)(trip.Arrival - w.Hour));
        Assert.DoesNotContain(w.State.Shipments, s => s.TripId == id);
        Assert.Contains(trip, w.Capital.Hub.Runs);
        ColonyWorlds.Run(w, (int)(trip.Free - w.Hour));
        Assert.DoesNotContain(trip, w.Capital.Hub.Runs);
        w.CheckAccountingHistory();
    }

    [Fact]
    public void OnePaidAllocationCanUseTwoVehiclesWithoutDuplicatingTheLot()
    {
        var w = ColonyWorlds.New(7);
        var p = Start(w, 8000);
        ColonyWorlds.Run(w, 1);
        var row = Assert.Single(p.Order!.Lines);
        var loads = w.State.Shipments.Where(x => x.OrderId == p.Order.Id).ToArray();
        Assert.Equal(2, loads.Length);
        Assert.Equal(2, loads.Select(x => x.TripId).Distinct().Count());
        Assert.Equal(8_000_000, loads.Sum(x => x.Grams));
        Assert.Single(w.State.PaymentHistory!.Entries, x => x.From == Ledger.ProjectAccount(p.Id) && x.Reason == MoneyReason.Sale);
        var copy = Reload(w);
        ColonyWorlds.Run(w, 40);
        ColonyWorlds.Run(copy, 40);
        Assert.Equal(w.StateHash(), copy.StateHash());
        Assert.Equal(row.Grams, row.ReceivedGrams);
        Assert.Equal(LineState.Received, row.State);
    }

    [Fact]
    public void LoadingSlotsAreIndependentOfPayloadAndSurviveReload()
    {
        var c = ColonyWorlds.Config;
        var w = ColonyWorld.Create(c with { NaturalLandscape = false,
            Transport = c.Transport with { Fleet = c.Transport.Fleet with { RampKgPerHour = 1000 } } }, 7);
        var p = Start(w, 8000);
        ColonyWorlds.Run(w, 1);
        Assert.InRange(p.SteelInTransit, 0, 1_000_000);
        Assert.Equal(SupplyWait.Ramp, p.Order!.Wait);
        Assert.All(w.Capital.Hub.Ramp, x => Assert.InRange(x.Value, 1, 1_000_000));
        Assert.Equal(w.StateHash(), Reload(w).StateHash());
    }

    [Fact]
    public void WarehouseBuysRealLotsAndReleasesACostedLocalSale()
    {
        var w = ColonyWorlds.New(7);
        var city = w.Capital;
        int g = w.Config.GoodIndex("coal");
        Assert.True(w.BuildWarehouse(city.Id, g).Ok);
        Assert.False(w.BuildWarehouse(city.Id, g).Ok);
        ColonyWorlds.Run(w, 120);
        Assert.Contains(w.State.Journal.SelectMany(d => d.Lines), l => l.Reason == MoneyReason.Sale && l.From == Ledger.Transit && l.Good == g);
        Assert.True(city.Hub.Burned > 0);
        Assert.InRange(city.Hub.Stock[g] + city.Hub.Incoming[g], 0, w.Config.Transport.Fleet.WarehouseKg * 1000L);
        w.CheckAccountingHistory();
    }

    [Fact]
    public void ServicingUsesAnAccountAndTakesVehiclesOffDuty()
    {
        var w = ColonyWorlds.New(7);
        var h = w.Capital.Hub;
        h.MileageM = 1000L * w.Config.Transport.Fleet.ServiceKm;
        ColonyWorlds.Run(w, 1);
        Assert.Single(h.Workshop);
        Assert.Equal(1000L * w.Config.Transport.Fleet.ServiceCost, h.MaintenancePaid);
        Assert.Contains(w.State.PaymentHistory!.Entries, p => p.From == Ledger.Transit && p.Reason == MoneyReason.VehicleService);
        ColonyWorlds.Run(w, w.Config.Transport.Fleet.ServiceHours);
        Assert.Empty(h.Workshop);
    }
}
