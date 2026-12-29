using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class LineTests
{
    private static ColonyWorld Reload(ColonyWorld w) =>
        ColonyWorld.Restore(w.Config, JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);

    private static void Accept(CommandResult result) => Assert.True(result.Ok, result.Message);

    [Fact]
    public void DefaultMapBuildsASecondRegionEvenWhenTheStartingMineCloses()
    {
        var w = ColonyWorld.Create(ColonyWorlds.Config);
        var a = w.Capital.Position;
        var b = ColonyWorlds.Near(w, a, 80, 2.2);
        Accept(w.FoundCity(b, "Поселение"));
        Accept(w.BuildRoad(a, b));
        ColonyWorlds.Run(w, 1);
        var mine = w.State.Enterprises.First(e => e.Cell != null);
        Accept(w.UpgradeEnterprise(mine.Id));
        Accept(w.CancelProject(w.State.Projects.Single(p => p.Kind == ProjectKind.Upgrade).Id));
        Accept(w.Demolish(mine.Id));
        ColonyWorlds.Run(w, 392);
        if (w.State.Projects.FirstOrDefault(p => p.Kind == ProjectKind.City) is { } site)
        {
            Assert.Equal(site.SteelRequired, site.SteelDelivered);
            Assert.InRange(site.HoursLeft, 1, w.Config.City.FoundBuildHours);
            ColonyWorlds.Run(w, site.HoursLeft);
        }
        Assert.Equal(2, w.State.Regions.Count);
    }

    [Fact]
    public void DefaultMapSurveyIsPlayableAndSurvivesLoad()
    {
        var w = ColonyWorld.Create(ColonyWorlds.Config);
        Accept(w.SurveyOilRoute());
        var site = Assert.IsType<OilSite>(w.Snapshot().Oil.Site);
        Assert.Equal(site, Reload(w).Snapshot().Oil.Site);
        Accept(w.FoundCity(site.Town, "Нефтяной"));
        Accept(w.BuildRoad(w.Capital.Position, site.Town));
        ColonyWorlds.Run(w, 600);
        Assert.Equal(2, w.State.Cities.Count);
        Accept(w.BuildEnterprise("oil-well", site.Well));
        Accept(w.BuildEnterprise("refinery", site.Refinery));
    }

    [Fact]
    public void StreetsUseRealMoneyAndHousingWhileTheAdministrativeBorderStaysPut()
    {
        var w = ColonyWorlds.New(7);
        ColonyWorlds.Run(w, 24);
        var initial = w.Snapshot();
        var reach = initial.Access.Single();
        var newSite = ColonyWorlds.Near(w, w.Capital.Position, reach.ReachKm + 1, 1);
        Assert.False(w.BuildEnterprise("refinery", newSite).Ok);
        Accept(w.ImproveStreets(w.Capital.Id));
        var after = w.Snapshot();
        Assert.True(after.Access.Single().ReachKm > reach.ReachKm);
        Assert.True(after.Access.Single().SpeedPermille > reach.SpeedPermille);
        Assert.Equal(initial.Atlas.Districts.Single(), after.Atlas.Districts.Single());
        Assert.Equal(initial.Treasury - w.Config.Transport.StreetCost * 1000L, after.Treasury);
        Accept(w.BuildEnterprise("refinery", newSite));
        w.CheckAccountingHistory();
        Assert.Equal(w.StateHash(), Reload(w).StateHash());
    }

    [Theory]
    [InlineData(LineKind.Monorail)]
    [InlineData(LineKind.Ferry)]
    public void TerminalReservesRealCapacityAndFuelAcrossSave(LineKind kind)
    {
        var w = ColonyWorlds.New(7);
        var a = w.Capital.Position;
        if (kind == LineKind.Monorail) Accept(w.FoundCity(ColonyWorlds.Near(w, a, 200, 1), "Восточный"));
        else
        {
            for (int km = 100; km <= 1800 && w.State.Projects.Count == 0; km += 50)
                for (int i = 0; i < 80; i++)
                {
                    var to = ColonyWorlds.Near(w, a, km, Math.Tau * i / 80);
                    if (!w.Terrain.At(to).Water && w.CrossesWater(a, to) && w.FoundCity(to, "Порт").Ok) break;
                }
        }
        var site = Assert.Single(w.State.Projects);
        if (kind == LineKind.Ferry)
        {
            ColonyWorlds.Run(w, 6);
            Assert.Equal(0, site.SteelInTransit);
            Assert.False(w.BuildRoad(a, site.Position).Ok);
        }
        Accept(w.HoldSteel(site.Id, true));
        Assert.False(w.BuildLine(w.Capital.Id, site.Id, kind == LineKind.Ferry ? LineKind.Monorail : LineKind.Ferry).Ok);
        Accept(w.BuildLine(w.Capital.Id, site.Id, kind));
        for (int h = 0; h < 1400 && w.State.Lines.Count == 0; h++) ColonyWorlds.Run(w, 1);
        var line = Assert.Single(w.State.Lines);
        Accept(w.HoldSteel(site.Id, false));
        for (int h = 0; h < 72 && line.Runs.Count == 0; h++) ColonyWorlds.Run(w, 1);
        Assert.NotEmpty(line.Runs);
        var trip = line.Runs[0];
        var rule = kind == LineKind.Ferry ? w.Config.Transport.Ferry : w.Config.Transport.Monorail;
        Assert.Equal(0, trip.Depart % rule.PeriodHours);
        Assert.InRange(trip.Grams, 1, rule.CapacityKg * 1000L);
        Assert.Equal(trip.Grams, w.State.Shipments.Where(s => s.TripId == trip.Id).Sum(s => s.Grams));
        Assert.True(w.Snapshot().Lines.Single().WaitingKg > 0);
        Assert.Contains(w.State.Shipments, s => s.LineId == line.Id && s.Path.Any(l => l.Road == -line.Id));
        Accept(w.SetLineOpen(line.Id, false));
        var copy = Reload(w);
        int wait = (int)(line.Runs.Last().Free - w.Hour);
        ColonyWorlds.Run(w, wait);
        ColonyWorlds.Run(copy, wait);
        Assert.Equal(w.StateHash(), copy.StateHash());
        Assert.Empty(line.Runs);
        Assert.True(line.FuelSpent > 0 && line.GramsMoved >= trip.Grams);
        Accept(w.SetLineOpen(line.Id, true));
        for (int h = 0; h < 1100 && w.State.Cities.Count < 2; h++) ColonyWorlds.Run(w, 1);
        Assert.Equal(2, w.State.Cities.Count);
        w.CheckAccountingHistory();
    }

    [Fact]
    public void AccidentReleasesOnlyUnenteredSectionsAndPreservesPaidCargo()
    {
        var w = ColonyWorlds.New();
        var a = w.Capital.Position;
        var b = ColonyWorlds.Near(w, a, 100, 1);
        var c = ColonyWorlds.Near(w, a, 200, 1);
        Accept(w.BuildRoad(a, b));
        Accept(w.BuildRoad(b, c));
        ColonyWorlds.Run(w, 240);
        var road = w.State.Roads.Single(r => r.Id == w.RouteFor(a, c).Roads[1]);
        Accept(w.FoundCity(c, "Порт"));
        var p = Assert.Single(w.State.Projects, x => x.Kind == ProjectKind.City);
        for (int h = 0; h < 48 && road.Entries.Count == 0; h++) ColonyWorlds.Run(w, 1);
        var s = w.State.Shipments.First(s => s.BuyerId == p.Id && s.Path.Any(l => l.Road == road.Id));
        long due = s.ArriveHour;
        var line = p.Order!.Lines[s.OrderLine - 1];
        long payment = line.PaymentId, fee = line.FreightPaymentId;
        Assert.False(w.RemoveRoad(road.Id).Ok);
        Accept(w.EmergencyCloseRoad(road.Id));
        Assert.Empty(road.Entries);
        Assert.NotNull(s.DivertAt);
        Assert.DoesNotContain(s.Path, l => l.Road == road.Id);
        Assert.False(w.RemoveRoad(road.Id).Ok);
        var copy = Reload(w);
        ColonyWorlds.Run(w, 48);
        ColonyWorlds.Run(copy, 48);
        Assert.Equal(w.StateHash(), copy.StateHash());
        Assert.True(s.ArriveHour > due);
        Assert.Null(s.DivertAt);
        Assert.Equal(payment, line.PaymentId);
        Assert.Equal(fee, line.FreightPaymentId);
        Assert.Equal(line.Grams, line.ReceivedGrams);
        Accept(w.RemoveRoad(road.Id));
        Assert.Single(w.State.Roads);
        w.CheckInvariants();
        w.CheckAccountingHistory();
    }
}
