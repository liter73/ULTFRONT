using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

// Families, ages, homes, laws, moods and situations (docs/rules/population.md).
public sealed class PopulationTests
{
    private const int Proletariat = (int)SocialCategory.Proletariat, Precariat = (int)SocialCategory.Precariat;

    private static void Days(ColonyWorld world, int days) => ColonyWorlds.Run(world, days * 24 - (int)(world.Hour % 24));

    private static Situation Put(ColonyWorld world, SituationKind kind, int days = 10, long people = 0)
    {
        var s = new Situation { Id = world.State.NextId++, Kind = kind, CityId = world.Capital.Id, StartHour = world.Hour, Deadline = world.Hour + days * 24, People = people };
        world.State.Situations.Add(s);
        return s;
    }

    private static void CheckPeople(ColonyWorld world)
    {
        foreach (var c in world.State.Cities)
        {
            Assert.Equal(c.Population, c.Children + ColonyWorld.Adults(c) + c.Elders);
            Assert.Equal(c.Population, c.Families.Sum(f => f.People));
            Assert.Equal(world.State.Ledger.Balance(Ledger.CityAccount(c.Id)), c.Families.Sum(f => f.Cash));
            for (int g = 0; g < c.Stock.Length; g++) Assert.Equal(c.Stock[g], c.Families.Sum(f => f.Stock[g]));
            Assert.All(c.Families, f => Assert.True(f.Cash >= 0 && f.People >= 0 && f.Stock.All(s => s >= 0)));
        }
    }

    [Fact]
    public void FamiliesTogetherHoldExactlyTheMoneyFoodAndPeopleOfTheCity()
    {
        var world = ColonyWorlds.New();
        var families = world.Capital.Families;
        var each = new long[families.Length];
        for (int d = 0; d < 40; d++)
        {
            Days(world, 1); CheckPeople(world);
            for (int f = 0; f < each.Length; f++) each[f] += families[f].IncomeYesterday / Math.Max(1, families[f].People);
        }
        Assert.All(families, f => Assert.True(f.People > 0));
        long Each(FamilyGroup g) => each[(int)g];
        Assert.True(Each(FamilyGroup.Wealthy) > Each(FamilyGroup.Working) && Each(FamilyGroup.Working) > Each(FamilyGroup.Poor), "Groups live on different incomes.");
    }

    [Fact]
    public void EveryChangeOfPopulationIsABirthADeathOrAMove()
    {
        var world = ColonyWorlds.New();
        long before = world.Capital.Population, born = 0, died = 0;
        for (int d = 0; d < 60; d++)
        {
            Days(world, 1);
            var v = world.Capital.Vitals;
            Assert.Equal(before + v.Born - v.Died + v.Arrived - v.Left, world.Capital.Population);
            before = world.Capital.Population; born += v.Born; died += v.Died;
        }
        Assert.True(born > 0 && died > 0);
    }

    [Fact]
    public void NobodyMovesInWithoutAFreeHomeAndClosedBordersStopArrivals()
    {
        var open = ColonyWorlds.New(); var full = ColonyWorlds.New(); var closed = ColonyWorlds.New();
        full.Capital.StateHomes = full.Capital.Population - 100;
        Assert.True(closed.SetPolicy(PolicyKind.Migration, 0).Ok);
        long Arrivals(ColonyWorld w) { long n = 0; for (int d = 0; d < 8; d++) { Days(w, 1); n += w.Capital.Vitals.Arrived; } return n; }
        Assert.True(Arrivals(open) > 0);
        Assert.Equal(0, Arrivals(full));
        Assert.Equal(0, Arrivals(closed));
    }

    [Fact]
    public void AStateHousingQuarterAddsHomesAndItsRentGoesToTheTreasury()
    {
        var world = ColonyWorlds.New();
        long homes = world.Capital.StateHomes, cash = world.State.Ledger.Balance(Ledger.Treasury);
        Assert.True(world.BuildHousing(world.Capital.Id).Ok);
        Assert.True(world.State.Ledger.Balance(Ledger.Treasury) < cash);
        Days(world, 25);
        Assert.Equal(homes + world.Config.Population.Housing.Places, world.Capital.StateHomes);
        Assert.True(world.Capital.RentPaidYesterday > 0);
        Assert.False(world.BuildHousing(999_999).Ok);
    }

    [Fact]
    public void ALawActsAtOnceAndCannotBeChangedAgainForAWhile()
    {
        var world = ColonyWorlds.New();
        int level = world.PolicyLevel(PolicyKind.Education);
        long teachers = world.Capital.Teachers;
        Assert.True(world.SetPolicy(PolicyKind.Education, level + 1).Ok);
        Assert.True(world.Capital.Teachers > teachers);
        Assert.False(world.SetPolicy(PolicyKind.Education, level).Ok);
        Assert.True(world.SetPolicy(PolicyKind.Health, 0).Ok, "Every law waits on its own.");
        Assert.False(world.SetPolicy(PolicyKind.Order, 99).Ok);
        Days(world, world.Config.Population.PolicyCooldownDays);
        Assert.True(world.SetPolicy(PolicyKind.Education, level).Ok);
    }

    [Fact]
    public void AShortDayPleasesWorkersAndLowersOutputWhileALongOneDoesTheOpposite()
    {
        ColonyWorld With(int level) { var w = ColonyWorlds.New(); if (level != 1) Assert.True(w.SetPolicy(PolicyKind.WorkDay, level).Ok); Days(w, 10); return w; }
        var shortDay = With(0); var longDay = With(2);
        Assert.True(shortDay.Capital.Mood[Proletariat] > longDay.Capital.Mood[Proletariat]);
        Assert.True(shortDay.Snapshot().People.Cities[0].ProductivityPermille < longDay.Snapshot().People.Cities[0].ProductivityPermille);
        // The interface names the reason, and a mood moves towards the sum of its reasons.
        Assert.Contains(longDay.MoodParts(longDay.Capital, SocialCategory.Proletariat), p => p.Factor == MoodFactor.Laws && p.Value < 0);
    }

    [Fact]
    public void ALastingAngerOfWorkersEndsInAStrike()
    {
        var world = ColonyWorlds.New();
        world.State.Hour = world.Config.Population.Situations.QuietDays * 24;
        world.Capital.AngryDays[Proletariat] = world.Config.Population.Situations.AngryDays;
        world.Capital.Mood[Proletariat] = 100;
        Days(world, 1);
        var strike = Assert.Single(world.State.Situations, s => s.Kind == SituationKind.Strike);
        Assert.Equal(world.Capital.Id, strike.CityId);
        Days(world, 1);
        Assert.Single(world.State.Situations, s => s.Kind == SituationKind.Strike);
    }

    [Fact]
    public void AStrikeStopsIndustryButNotFoodAndHeating()
    {
        var world = ColonyWorlds.New();
        Days(world, 2);
        Put(world, SituationKind.Strike);
        ColonyWorlds.Run(world, 3);
        EnterpriseStatus Of(string type) => world.State.Enterprises.First(e => e.Type == type).Status;
        Assert.Equal(EnterpriseStatus.Strike, Of("iron-mine"));
        Assert.NotEqual(EnterpriseStatus.Strike, Of("farm"));
        Assert.NotEqual(EnterpriseStatus.Strike, Of("coal-mine"));
    }

    [Fact]
    public void AnswersCostMoneyChangeMemoryAndCloseTheSituation()
    {
        var world = ColonyWorlds.New();
        Days(world, 1);
        var s = Put(world, SituationKind.Strike);
        var view = world.Snapshot().People.Situations.Single(x => x.Id == s.Id);
        int bonus = Array.FindIndex(view.Choices, c => c.Cost > 0);
        long treasury = world.State.Ledger.Balance(Ledger.Treasury), workers = world.Capital.Families[(int)FamilyGroup.Working].Cash;
        Assert.False(world.Decide(s.Id, 99).Ok);
        Assert.True(world.Decide(s.Id, bonus).Ok);
        Assert.Equal(treasury - view.Choices[bonus].Cost, world.State.Ledger.Balance(Ledger.Treasury));
        Assert.True(world.Capital.Families[(int)FamilyGroup.Working].Cash > workers);
        Assert.True(world.Capital.Memory[Proletariat] > 0);
        Assert.DoesNotContain(world.State.Situations, x => x.Id == s.Id);
        Assert.False(world.Decide(s.Id, bonus).Ok);
        world.CheckInvariants();
    }

    [Fact]
    public void ForceNeedsEnoughPoliceAndWaitingLeavesTheSituationToItsDeadline()
    {
        var world = ColonyWorlds.New();
        Days(world, 1);
        var s = Put(world, SituationKind.Riot, days: 3);
        ChoiceView[] Now() => world.Snapshot().People.Situations.Single(x => x.Id == s.Id).Choices;
        int force = Array.FindIndex(Now(), c => c.Blocked is not null);
        Assert.True(force >= 0);
        Assert.False(world.Decide(s.Id, force).Ok);
        Assert.True(world.SetPolicy(PolicyKind.Order, world.Config.Population.Policies[(int)PolicyKind.Order].Values.Length - 1).Ok);
        Assert.Null(Now()[force].Blocked);
        Assert.True(world.Decide(s.Id, Now().Length - 1).Ok);
        Assert.True(world.State.Situations.Single(x => x.Id == s.Id).LeftAlone);
        Days(world, 4);
        Assert.DoesNotContain(world.State.Situations, x => x.Id == s.Id);
    }

    [Theory]
    [InlineData(SituationKind.Strike)] [InlineData(SituationKind.Riot)] [InlineData(SituationKind.CapitalFlight)] [InlineData(SituationKind.Intrigue)]
    [InlineData(SituationKind.Epidemic)] [InlineData(SituationKind.MigrantShip)] [InlineData(SituationKind.BrainDrain)] [InlineData(SituationKind.Upswing)]
    public void EveryAnswerOfEverySituationKeepsTheBooksInOrder(SituationKind kind)
    {
        var world = ColonyWorlds.New();
        world.SetPolicy(PolicyKind.Order, world.Config.Population.Policies[(int)PolicyKind.Order].Values.Length - 1);
        Days(world, 1);
        string start = world.ExportJson();
        int answers = 0;
        for (int i = 0; ; i++)
        {
            var copy = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, JsonSerializer.Deserialize<ColonyState>(start, ColonyWorld.SaveOptions())!);
            var s = Put(copy, kind, people: 90);
            var view = copy.Snapshot().People.Situations.Single(x => x.Id == s.Id);
            if (i == view.Choices.Length) break;
            Assert.False(string.IsNullOrWhiteSpace(view.Choices[i].Label) || string.IsNullOrWhiteSpace(view.Choices[i].Effect));
            Assert.True(copy.Decide(s.Id, i).Ok, $"{kind}: {view.Choices[i].Label}: {view.Choices[i].Blocked}");
            copy.CheckInvariants();
            Days(copy, 12);
            CheckPeople(copy);
            answers++;
        }
        Assert.True(answers >= 2);
    }

    [Fact]
    public void TheSameSeedGivesTheSameLivesAndASaveContinuesThem()
    {
        var a = ColonyWorlds.New(7); var b = ColonyWorlds.New(7);
        Days(a, 30); Days(b, 30);
        Assert.Equal(a.ExportJson(), b.ExportJson());
        var c = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, JsonSerializer.Deserialize<ColonyState>(a.ExportJson(), ColonyWorld.SaveOptions())!);
        Days(a, 15); Days(c, 15);
        Assert.Equal(a.ExportJson(), c.ExportJson());
    }

    [Fact]
    public void SavesOfVersionTenGetAgesFamiliesAndHomes()
    {
        var world = ColonyWorlds.New();
        Days(world, 3);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 10;
        foreach (var gone in new[] { "Policies", "PolicyHour", "Situations", "CapitalFrozenUntil", "CleanUntil", "CorruptionYesterday" }) Assert.True(node.Remove(gone), gone);
        foreach (var city in node["Cities"]!.AsArray())
            foreach (var gone in new[] { "Children", "Elders", "LifeCarry", "Families", "Mood", "Memory", "AngryDays", "NextSituation", "Vitals", "StateHomes", "PrivateHomes", "RentPerDay",
                "SkillPermille", "HealthPermille", "OrderPermille", "Teachers", "Medics", "Police" }) Assert.True(city!.AsObject().Remove(gone), gone);
        var restored = ColonyWorld.Restore(ColonyWorlds.Config with { NaturalLandscape = false }, node.Deserialize<ColonyState>(ColonyWorld.SaveOptions())!);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.Equal(world.Capital.Population, restored.Capital.Population);
        CheckPeople(restored);
        Days(restored, 10);
        CheckPeople(restored);
    }

    [Fact]
    public async Task TheHostPausesWhenSomethingNewNeedsADecision()
    {
        using var host = new ColonyHost(ColonyWorlds.Config with { NaturalLandscape = false });
        host.PauseOnSituations(true);
        await host.Send(w => { Put(w, SituationKind.MigrantShip, people: 60); return new CommandResult(true, ""); });
        host.SetSpeed(64);
        for (int i = 0; i < 200 && (host.Latest.World.Hour == 0 || host.Latest.Speed != 0); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.Equal(0, host.Latest.Speed);
        Assert.True(host.Latest.World.Hour is > 0 and < 24 * 9, "Paused before the deadline.");
    }
}
