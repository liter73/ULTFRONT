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
