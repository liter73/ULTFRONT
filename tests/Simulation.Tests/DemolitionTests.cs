using System.Text.Json;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class DemolitionTests
{
    private const long Milli = ColonyConfig.MilliPerCredit, Gram = ColonyConfig.GramsPerKg;

    private static (ColonyWorld World, Project Site, EnterpriseType Type) Mine()
    {
        var world = ColonyWorlds.New();
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)[0];
        Assert.True(world.BuildEnterprise("coal-mine", world.Grid.Survey(plot.Cell)).Ok);
        var site = world.State.Projects.Single(p => p.Owner == Owner.State);
        return (world, site, world.Config.EnterpriseTypeById("coal-mine"));
    }

    /// <summary>Puts all the steel a site needs on it, so that building starts with the next hour.</summary>
    private static void Supply(ColonyWorld world, Project site)
    {
        var stock = new long[world.Config.Goods.Length];
        world.Inflow(stock, site.Lots, ColonyWorlds.Good(world, "steel"), site.SteelRequired);
        site.SteelDelivered = site.SteelRequired;
    }

    private static long Paid(ColonyWorld world, long from, MoneyReason reason) => world.State.Journal.SelectMany(d => d.Lines).Concat(world.State.JournalToday)
        .Where(l => l.From == from && l.Reason == reason).Sum(l => l.Amount);

    [Fact]
    public void BuildersArePaidAsTheyWork()
    {
        var (world, site, type) = Mine();
        long account = Ledger.ProjectAccount(site.Id);
        Assert.Equal(0, Paid(world, account, MoneyReason.ConstructionWork));
        Supply(world, site);
        ColonyWorlds.Run(world, type.BuildHours / 2);
        Assert.Equal(type.BuildCost * Milli / 2, Paid(world, account, MoneyReason.ConstructionWork));
        ColonyWorlds.Run(world, type.BuildHours - type.BuildHours / 2);
        Assert.Equal(type.BuildCost * Milli, Paid(world, account, MoneyReason.ConstructionWork));
        Assert.DoesNotContain(world.State.Projects, p => p.Id == site.Id);
        Assert.Equal(0, world.State.Ledger.Balance(account));
    }

    [Fact]
    public void AnUntouchedSiteReturnsAllItsMoneyAndTheLand()
    {
        var world = ColonyWorlds.New();
        long before = world.State.Ledger.Balance(Ledger.Treasury);
        var plot = ColonyWorlds.FreePlots(world, "coal", world.Capital.Position)[0];
        Dir at = world.Grid.Survey(plot.Cell);
        Assert.True(world.BuildEnterprise("coal-mine", at).Ok);
        long id = world.State.Projects[^1].Id;
        Assert.True(world.CancelProject(id).Ok);
        Assert.Equal(before, world.State.Ledger.Balance(Ledger.Treasury));
        Assert.False(world.CancelProject(id).Ok, "A site is given up once.");
        ColonyWorlds.Run(world, 1);
        Assert.DoesNotContain(world.State.Projects, p => p.Id == id);
        Assert.True(world.BuildEnterprise("coal-mine", at).Ok, "The land is free again.");
    }

    [Fact]
    public void AHalfBuiltSiteLosesPaidWorkAndPartOfTheSteelAndSellsTheRest()
    {
        var (world, site, type) = Mine();
        int steel = ColonyWorlds.Good(world, "steel");
        Supply(world, site);
        ColonyWorlds.Run(world, type.BuildHours / 2);
        long steelBefore = site.SteelDelivered, consumed = world.State.Consumed[steel];
        long treasury = world.State.Ledger.Balance(Ledger.Treasury), held = world.State.Ledger.Balance(Ledger.ProjectAccount(site.Id));
        Assert.True(world.CancelProject(site.Id).Ok);
        world.CheckInvariants();
        long lost = steelBefore / 2 * (1000 - world.Config.Demolition.SteelRecoveryPermille) / 1000;
        Assert.Equal(steelBefore - lost, site.SteelDelivered);
        Assert.Equal(consumed + lost, world.State.Consumed[steel]);
        long dismantling = type.BuildCost * Milli / 2 * world.Config.Demolition.CostPermille / 1000;
        Assert.Equal(treasury + held - dismantling, world.State.Ledger.Balance(Ledger.Treasury));
        int hours = 0, limit = (world.Config.Demolition.SaleDays + 2) * 24;
        while (world.State.Projects.Contains(site) && hours++ < limit) ColonyWorlds.Run(world, 1);
        Assert.True(world.Hour < site.SaleEnds, "The steel should sell out before the sale is over.");
        Assert.Equal(0, world.State.Ledger.Balance(Ledger.ProjectAccount(site.Id)));
        // What buyers paid went on to the treasury.
        Assert.True(Paid(world, Ledger.ProjectAccount(site.Id), MoneyReason.ConstructionRefund) > held - dismantling);
    }

    [Fact]
    public void SteelOnTheWayReachesACancelledSiteBeforeItIsCleared()
    {
        var (world, site, _) = Mine();
        for (int i = 0; i < 480 && site.SteelInTransit == 0; i++) ColonyWorlds.Run(world, 1);
        Assert.True(site.SteelInTransit > 0);
        long coming = site.SteelInTransit, there = site.SteelDelivered;
        Assert.True(world.CancelProject(site.Id).Ok);
        for (int i = 0; i < 480 && site.SteelInTransit > 0; i++) { Assert.Equal(0, site.SaleEnds); ColonyWorlds.Run(world, 1); }
        Assert.InRange(site.SteelDelivered, 0, coming + there);
        Assert.True(site.SaleEnds > 0);
        ColonyWorlds.Run(world, (world.Config.Demolition.SaleDays + 1) * 24);
        Assert.DoesNotContain(world.State.Projects, p => p.Id == site.Id);
    }

    [Fact]
    public void ADemolishedMineFreesPeopleSellsOutAndLeavesTheLandFree()
    {
        var world = ColonyWorlds.New();
        ColonyWorlds.Run(world, 48);
        var mine = world.State.Enterprises.First(e => e.Type == "coal-mine");
        int cell = mine.Cell!.Value, steel = ColonyWorlds.Good(world, "steel");
        Assert.True(mine.Workers > 0);
        Assert.True(world.Demolish(mine.Id).Ok);
        Assert.Equal(0, mine.Workers);
        Assert.False(world.Demolish(mine.Id).Ok);
        Assert.False(world.SetEnterpriseActive(mine.Id, true).Ok, "A plant being pulled down cannot be started again.");
        Assert.False(world.UpgradeEnterprise(mine.Id).Ok);
        var work = world.State.Projects.Single(p => p.Kind == ProjectKind.Demolition);
        Assert.False(world.CancelProject(work.Id).Ok);
        var (cost, steelKg, hours) = world.Config.DemolitionOf(world.TypeOf(mine), mine.Level);
        long produced = mine.Stock[steel];
        ColonyWorlds.Run(world, hours);
        Assert.Equal(cost * Milli, Paid(world, Ledger.ProjectAccount(work.Id), MoneyReason.ConstructionWork));
        Assert.InRange(mine.Stock[steel], 1, produced + steelKg * Gram);
        // The sale continues in a loaded game exactly as in the original one.
        var copy = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!);
        int rest = (world.Config.Demolition.SaleDays + 1) * 24;
        ColonyWorlds.Run(world, rest); ColonyWorlds.Run(copy, rest);
        Assert.Equal(world.StateHash(), copy.StateHash());
        Assert.DoesNotContain(world.State.Enterprises, e => e.Id == mine.Id);
        Assert.Equal(0, world.State.Ledger.Balance(Ledger.EnterpriseAccount(mine.Id)));
        Assert.True(world.BuildEnterprise("coal-mine", world.Grid.Survey(cell)).Ok);
    }

    [Fact]
    public void OnlyTheStateGivesUpItsOwnSitesAndPlants()
    {
        var world = ColonyWorlds.New();
        world.State.Enterprises[0].Owner = Owner.Private;
        Assert.False(world.Demolish(world.State.Enterprises[0].Id).Ok);
        Assert.False(world.Demolish(-1).Ok);
        Assert.False(world.CancelProject(-1).Ok);
        var mine = world.State.Enterprises.First(e => e.Type == "iron-mine");
        Assert.True(world.UpgradeEnterprise(mine.Id).Ok);
        Assert.False(world.Demolish(mine.Id).Ok, "An expansion has to be cancelled first.");
        Assert.True(world.CancelProject(world.State.Projects[^1].Id).Ok);
        Assert.True(world.Demolish(mine.Id).Ok);
        ColonyWorlds.Run(world, 24);
    }

    [Fact]
    public void SitesOfOlderSavesWerePaidForAlready()
    {
        var (world, site, type) = Mine();
        var state = JsonSerializer.Deserialize<ColonyState>(world.ExportJson(), ColonyWorld.SaveOptions())!;
        state.SchemaVersion = 12;
        var old = state.Projects.Single(p => p.Id == site.Id);
        // The former model paid the builders on the first day and knew neither the price nor the length of the work.
        old.HoursTotal = 0; old.WorkCost = 0; old.HoursLeft = type.BuildHours - 10;
        var restored = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, state);
        Assert.Equal(type.BuildHours, restored.State.Projects.Single(p => p.Id == site.Id).HoursTotal);
        Assert.True(restored.CancelProject(site.Id).Ok);
        ColonyWorlds.Run(restored, 24);
    }
}
