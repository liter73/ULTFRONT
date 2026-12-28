using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class MarketOrderTests
{
    [Fact]
    public void SupplierDeadlineAndQualityAreBindingBeforeAnyMoneyMoves()
    {
        var w = ColonyWorlds.New(7);
        Assert.True(w.FoundCity(ColonyWorlds.Near(w, w.Capital.Position, 130), "Порт").Ok);
        var p = w.State.Projects.Single();
        var e = w.State.Enterprises.Single(e => e.Type == "steel-mill");
        Assert.True(w.SetEnterpriseActive(e.Id, false).Ok);
        int g = w.Config.GoodIndex("steel");
        w.Inflow(e.Stock, e.Lots, g, 4_000_000);
        e.Lots[^1] = e.Lots[^1] with { QualityPermille = 400 };
        w.Inflow(e.Stock, e.Lots, g, 2_000_000);
        long high = e.Lots[^1].Id;
        Assert.True(w.SetSteelTerms(p.Id, e.Id, 1, 900).Ok);
        ColonyWorlds.Run(w, 1);
        Assert.Equal(SupplyWait.Deadline, p.Order!.Wait);
        Assert.Empty(p.Order.Lines);
        Assert.True(w.SetSteelTerms(p.Id, e.Id, 100, 900).Ok);
        ColonyWorlds.Run(w, 1);
        var line = Assert.Single(p.Order.Lines);
        Assert.Equal([high], line.LotIds);
        Assert.Equal(2_000_000, line.Grams);
        Assert.Equal(SupplyWait.Quality, p.Order.Wait);
        Assert.True(w.Snapshot().Markets[0].Quotes.Single(q => q.Good == g).Shortage > 0);
    }

    [Fact]
    public void HouseholdSubstituteRetainsTheOriginalExpiryAndFamilyClaims()
    {
        var w = ColonyWorlds.New(7);
        var c = w.Capital;
        var farm = w.State.Enterprises.Single(e => e.Type == "farm");
        Assert.True(w.SetEnterpriseActive(farm.Id, false).Ok);
        int food = w.Config.GoodIndex("food"), bread = w.Config.GoodIndex("bread");
        w.Inflow(farm.Stock, farm.Lots, bread, 400_000);
        farm.Price[bread] = 100;
        c.Planned[food] = c.Families[0].Planned[food] = 200_000;
        for (int i = 1; i < c.Families.Length; i++) c.Families[i].Planned[food] = 0;
        ColonyWorlds.Run(w, 1);
        Assert.DoesNotContain(w.State.Shipments, x => x.Good == bread && x.Need == food);
        Assert.True(w.SetProcurement(c.RegionId, Procurement.Substitutes).Ok);
        ColonyWorlds.Run(w, 1);
        var s = Assert.Single(w.State.Shipments, x => x.Good == bread && x.Need == food);
        Assert.Equal(s.Grams, s.FamilyShares[0]);
        var order = w.State.Orders.Single(o => o.Id == s.OrderId);
        ColonyWorlds.Run(w, (int)(s.ArriveHour - w.Hour));
        Assert.Equal(LineState.Received, order.Lines[0].State);
        Assert.Equal(s.Grams, w.State.Reclassified[food]);
        Assert.Equal(-s.Grams, w.State.Reclassified[bread]);
        Assert.Contains(c.Lots, l => l.Id == s.Lots[0].Id && l.Expires == w.Config.Goods[bread].ShelfLifeHours);
    }

    [Fact]
    public void ShortDatedLotsAreSkippedAndPricesIdentifyEstimates()
    {
        var w = ColonyWorlds.New(7);
        var farm = w.State.Enterprises.Single(e => e.Type == "farm");
        int food = w.Config.GoodIndex("food");
        Assert.Null(w.Snapshot().Markets[0].Quotes.Single(q => q.Good == food).Age);
        Assert.True(w.SetEnterpriseActive(farm.Id, false).Ok);
        w.Inflow(farm.Stock, farm.Lots, food, 600_000);
        farm.Lots[^1] = farm.Lots[^1] with { Expires = 2 };
        w.Capital.Planned[food] = 200_000;
        ColonyWorlds.Run(w, 1);
        Assert.DoesNotContain(w.State.Shipments, x => x.Good == food);
        Assert.Equal(SupplyWait.Expiry, w.Snapshot().Markets[0].Quotes.Single(q => q.Good == food).Wait);
        w.Inflow(farm.Stock, farm.Lots, food, 600_000);
        ColonyWorlds.Run(w, 1);
        Assert.Equal(0, w.Snapshot().Markets[0].Quotes.Single(q => q.Good == food).Age);
    }
}
