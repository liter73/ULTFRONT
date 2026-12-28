using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class SupplyTests
{
    private static ColonyWorld Reload(ColonyWorld w) =>
        ColonyWorld.Restore(w.Config, JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);

    private static Project Site(ColonyWorld w, double bearing = 0)
    {
        var result = w.FoundCity(ColonyWorlds.Near(w, w.Capital.Position, 130, bearing), $"Порт {bearing}");
        Assert.True(result.Ok, result.Message);
        return w.State.Projects[^1];
    }

    private static Enterprise Stock(ColonyWorld w, long grams)
    {
        var mill = w.State.Enterprises.Single(e => e.Type == "steel-mill");
        Assert.True(w.SetEnterpriseActive(mill.Id, false).Ok);
        int steel = w.Config.GoodIndex("steel");
        Assert.Equal(0, mill.Stock[steel]);
        w.Inflow(mill.Stock, mill.Lots, steel, grams);
        w.Capital.Planned[steel] = 0;
        return mill;
    }

    [Fact]
    public void TwoOrdersCannotClaimTheSameGramsOrPayWhileOnHold()
    {
        var w = ColonyWorlds.New(7);
        var a = Site(w);
        var b = Site(w, 3);
        a.SteelRequired = b.SteelRequired = 8_000_000;
        Assert.True(w.HoldSteel(a.Id, true).Ok);
        Assert.True(w.HoldSteel(b.Id, true).Ok);
        var mill = Stock(w, 12_000_000);
        long balance = w.State.Ledger.Balance(Ledger.ProjectAccount(a.Id));
        ColonyWorlds.Run(w, 1);
        Assert.Equal(12_000_000, a.Order!.ReservedGrams + b.Order!.ReservedGrams);
        Assert.Equal(a.Order.Pending.Single().Lots.Single().Id, b.Order.Pending.Single().Lots.Single().Id);
        Assert.Equal(balance, w.State.Ledger.Balance(Ledger.ProjectAccount(a.Id)));
        Assert.Equal(0, mill.Stock[w.Config.GoodIndex("steel")]);
        Assert.Equal(w.StateHash(), Reload(w).StateHash());
        Assert.True(w.CancelProject(a.Id).Ok);
        Assert.True(w.CancelProject(b.Id).Ok);
        Assert.False(w.CancelProject(a.Id).Ok);
        Assert.Equal(12_000_000, mill.Stock[w.Config.GoodIndex("steel")]);
        w.CheckInvariants();
    }

    [Fact]
    public void CancelReturnsSevenTonnesAndLeavesFiveInFlight()
    {
        var w = ColonyWorlds.New(7);
        var p = Site(w);
        var mill = Stock(w, 5_000_000);
        ColonyWorlds.Run(w, 1);
        var line = Assert.Single(p.Order!.Lines);
        Assert.Equal(LineState.Shipped, line.State);
        Assert.Contains(w.State.PaymentHistory!.Entries, x => x.Id == line.PaymentId && x.Amount == line.PricePaid);
        Assert.Contains(w.State.Shipments, x => x.Id == line.ShipmentId && x.OrderLine == 1);
        Assert.True(w.HoldSteel(p.Id, true).Ok);
        int steel = w.Config.GoodIndex("steel");
        w.Inflow(mill.Stock, mill.Lots, steel, 7_000_000);
        ColonyWorlds.Run(w, 1);
        Assert.Equal(7_000_000, p.Order.ReservedGrams);
        Assert.True(w.CancelProject(p.Id).Ok);
        Assert.Equal(7_000_000, mill.Stock[steel]);
        Assert.Equal(5_000_000, p.SteelInTransit);
        var copy = Reload(w);
        ColonyWorlds.Run(copy, 24);
        ColonyWorlds.Run(w, 24);
        Assert.Equal(LineState.Received, line.State);
        Assert.Equal(w.StateHash(), copy.StateHash());
    }

    [Fact]
    public void OneTruckIsBusyUntilItsEmptyReturnAndHaulageIsPaidOnce()
    {
        var w = ColonyWorlds.New(7);
        var a = Site(w);
        var b = Site(w, 3);
        a.SteelRequired = b.SteelRequired = 5_000_000;
        Stock(w, 12_000_000);
        Assert.True(w.BuyTruck().Ok);
        ColonyWorlds.Run(w, 1);
        var depot = w.State.Fleet!;
        var t = Assert.Single(depot.Trips);
        var first = t.ProjectId == a.Id ? a : b;
        var second = t.ProjectId == a.Id ? b : a;
        Assert.Equal(SupplyWait.Truck, second.Order!.Wait);
        Assert.Equal(0, first.SteelInTransit);
        ColonyWorlds.Run(w, (int)(t.Depart - w.Hour));
        var line = Assert.Single(first.Order!.Lines);
        Assert.Equal(5_000_000, first.SteelInTransit);
        var payment = Assert.Single(w.State.PaymentHistory!.Entries, x =>
            x.From == Ledger.ProjectAccount(first.Id) && x.Reason == MoneyReason.Haulage);
        Assert.Equal(Ledger.Carrier, payment.To);
        Assert.Equal(line.Fee, payment.Amount);
        var copy = Reload(w);
        ColonyWorlds.Run(w, (int)(t.Arrival - w.Hour));
        Assert.Equal(5_000_000, first.SteelDelivered);
        Assert.Empty(second.Order.Lines);
        long atDelivery = depot.UsedFuel;
        ColonyWorlds.Run(w, (int)(t.Free - w.Hour));
        Assert.True(depot.UsedFuel > atDelivery);
        Assert.Equal(second.Id, Assert.Single(depot.Trips).ProjectId);
        ColonyWorlds.Run(copy, (int)(w.Hour - copy.Hour));
        Assert.Equal(w.StateHash(), copy.StateHash());
    }

    [Fact]
    public void EmptyDepotWaitsForPhysicalRefillAndCanCancelPickup()
    {
        var w = ColonyWorlds.New(7);
        var p = Site(w);
        Stock(w, 10_000_000);
        Assert.True(w.BuyTruck().Ok);
        var depot = w.State.Fleet!;
        int fuel = w.Config.GoodIndex("fuel");
        long stock = depot.Stock[fuel];
        w.TakeStock(depot.Stock, depot.Lots, fuel, stock);
        w.State.Consumed[fuel] += stock;
        ColonyWorlds.Run(w, 2);
        Assert.Equal(SupplyWait.Fuel, p.Order!.Wait);
        Assert.Empty(depot.Trips);
        Assert.True(w.ImportDepotFuel().Ok);
        Assert.False(w.ImportDepotFuel().Ok);
        ColonyWorlds.Run(w, w.Config.Galactic.DeliveryHours);
        Assert.Empty(depot.Trips);
        Assert.Equal(stock, depot.InTransit);
        ColonyWorlds.Run(w, 1);
        var t = Assert.Single(depot.Trips);
        Assert.Equal(0, depot.InTransit);
        Assert.True(w.CancelProject(p.Id).Ok);
        Assert.True(t.Aborted);
        Assert.Equal(0, p.SteelInTransit);
        ColonyWorlds.Run(w, (int)(t.Free - w.Hour + 1));
        Assert.Empty(depot.Trips);
        Assert.Equal(t.EmptyFuel * 2, depot.UsedFuel);
    }

    [Fact]
    public void RealMillCanSupplyANewCityUsingOnlyOneTruck()
    {
        var w = ColonyWorlds.New(7);
        var p = Site(w);
        Assert.True(w.BuyTruck().Ok);
        for (int h = 0; h < 720 && w.State.Cities.Count == 1; h++)
        {
            if (p.Order!.Wait == SupplyWait.Fuel && w.State.Fleet!.InTransit == 0)
                Assert.True(w.ImportDepotFuel().Ok);
            ColonyWorlds.Run(w, 1);
        }
        Assert.Equal(2, w.State.Cities.Count);
        Assert.All(p.Order!.Lines.Where(l => l.State == LineState.Received), l => Assert.True(l.TripId > 0));
        Assert.True(w.State.Fleet!.UsedFuel > 0);
        Assert.Equal(w.StateHash(), Reload(w).StateHash());
    }

    [Fact]
    public void ClosureDrainsPaidTrafficAndRepairsConsumeSteelWithoutDuplicatingTheRoad()
    {
        var w = ColonyWorlds.New();
        var a = w.Capital.Position;
        var b = ColonyWorlds.Near(w, a, 100, 1);
        var c = ColonyWorlds.Near(w, a, 200, 1);
        Assert.True(w.BuildRoad(a, b).Ok);
        Assert.True(w.BuildRoad(b, c).Ok);
        ColonyWorlds.Run(w, 240);
        var direct = w.RouteFor(a, c);
        Assert.Equal(2, direct.Roads.Length);
        Assert.True(w.FoundCity(c, "Порт").Ok);
        var road = w.State.Roads.Single(r => r.Id == direct.Roads[1]);
        for (int h = 0; h < 48 && road.Entries.Count == 0; h++) ColonyWorlds.Run(w, 1);
        Assert.NotEmpty(road.Entries);
        var bookings = road.Entries.ToArray();
        Assert.True(w.SetRoadOpen(road.Id, false).Ok);
        Assert.False(w.RepairRoad(road.Id).Ok);
        var detour = w.RouteFor(a, c);
        Assert.DoesNotContain(road.Id, detour.Roads);
        Assert.True(detour.Hours > direct.Hours && detour.CostPerKg > direct.CostPerKg);
        Assert.Equal(bookings, road.Entries.ToArray());
        var view = w.Snapshot().Roads.Single(r => r.Id == road.Id).Access;
        Assert.True(view.ClearAt > w.Hour);
        long start = w.Hour;
        var copy = Reload(w);
        ColonyWorlds.Run(w, (int)(view.ClearAt - start));
        ColonyWorlds.Run(copy, (int)(view.ClearAt - start));
        Assert.Equal(w.StateHash(), copy.StateHash());
        Assert.True(road.WearGrams > 0);
        Assert.Empty(road.Entries);
        long cash = w.State.Ledger.Balance(Ledger.Treasury);
        var quote = w.Snapshot().Roads.Single(r => r.Id == road.Id).Access.Repair;
        Assert.True(w.RepairRoad(road.Id).Ok);
        Assert.Equal(quote.Escrow, cash - w.State.Ledger.Balance(Ledger.Treasury));
        var repair = w.State.Projects.Single(p => p.RepairRoadId == road.Id);
        Assert.False(w.SetRoadOpen(road.Id, true).Ok);
        Assert.False(w.RepairRoad(road.Id).Ok);
        for (int h = 0; h < 480 && road.Closed; h++) ColonyWorlds.Run(w, 1);
        Assert.False(road.Closed);
        Assert.Equal(quote.SteelKg * 1000, repair.SteelDelivered);
        Assert.Equal(quote.WorkCost, repair.WorkPaid);
        Assert.Equal(2, w.State.Roads.Count);
        Assert.Equal(direct.Roads, w.RouteFor(a, c).Roads);
    }

    [Fact]
    public void WornRoadCannotReopenAfterCancellingRepairs()
    {
        var w = ColonyWorlds.New(7);
        var a = w.Capital.Position;
        var b = ColonyWorlds.Near(w, a, 100, 1);
        Assert.True(w.BuildRoad(a, b).Ok);
        ColonyWorlds.Run(w, 144);
        var road = Assert.Single(w.State.Roads);
        road.WearGrams = w.Config.Transport.RoadCapacityKgPerHour * 1000 * w.Config.Transport.ServiceFullHours - 1;
        road.Entries[w.Hour + 1] = 1;
        ColonyWorlds.Run(w, 1);
        Assert.True(road.Closed);
        Assert.False(w.SetRoadOpen(road.Id, true).Ok);
        Assert.True(w.RepairRoad(road.Id).Ok);
        Assert.True(w.CancelProject(w.State.Projects.Single(p => p.RepairRoadId == road.Id).Id).Ok);
        Assert.True(road.Closed);
        Assert.Empty(w.RouteFor(a, b).Roads);
        Assert.Equal(w.StateHash(), Reload(w).StateHash());
    }

    [Fact]
    public void Version13CargoGetsAnOrderButNoSecondInvoice()
    {
        var w = ColonyWorlds.New(7);
        var p = Site(w);
        Stock(w, 1_000_000);
        ColonyWorlds.Run(w, 1);
        p.Order = null;
        w.State.SchemaVersion = 13;
        foreach (var s in w.State.Shipments) s.OrderLine = 0;
        var migrated = Reload(w);
        var order = migrated.State.Projects.Single().Order!;
        Assert.Null(order.PlacedHour);
        Assert.Equal(0, Assert.Single(order.Lines).PaymentId);
        Assert.Equal(w.State.PaymentHistory!.NextId, migrated.State.PaymentHistory!.NextId);
        ColonyWorlds.Run(migrated, 24);
        Assert.Equal(LineState.Received, order.Lines[0].State);
    }
}
