using System.Collections.Immutable;
using System.Text.Json;
using Ultfront.Simulation.Forces;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class ForcesTests
{
    private static ForcesState Seed() => ForcesState.Restore(new(0, 0,
        [new("command", "a", true), new("remote", "b", true)],
        [new("crew", 12, 2, 0), new("technician", 3, 1, 0)],
        [new("one", "a", "command", FormationMode.Garrison,
            [new("crew", 10), new("technician", 2)], new(10, 8, 2, 0), 0),
         new("two", "a", "command", FormationMode.Garrison, [], new(0, 0, 0, 0), 0)], []));
    private static MaterialEvidence Receipt(string allocation, MaterialKind kind, long units, string formation = "one", string location = "a") => new(allocation, formation, location, kind, units);
    private static Formation One(ForcesState s) => s.Snapshot().Formations.Single(f => f.Id == "one");
    private static ForcesState Supplied() => Seed().Supply("one", Receipt("supply-1", MaterialKind.Supply, 100), 100);
    private static ForcesState Deployed() => Supplied().Deploy("one", 3).AdvanceTo(3).State;
    private static Attrition Losses() => new("fictional scenario wear", 2, 1, [new("crew", 3)]);

    [Fact]
    public void DeploymentAndPackingTakePositiveTime()
    {
        var s = Supplied();
        Assert.Throws<ArgumentException>(() => s.Deploy("one", 0));
        var deploying = s.Deploy("one", 3);
        Assert.False(deploying.AdvanceTo(2).State.GetAvailability("one").Location);
        var deployed = deploying.AdvanceTo(3).State;
        Assert.True(deployed.GetAvailability("one").Location);
        var packing = deployed.Pack("one", 2);
        Assert.Equal(FormationMode.Packing, One(packing.AdvanceTo(4).State).Mode);
        Assert.Equal(FormationMode.Garrison, One(packing.AdvanceTo(5).State).Mode);
        Assert.Equal(FormationMode.Garrison, One(s).Mode);
    }

    [Fact]
    public void ExplicitGraphRouteDoesNotArriveEarlyOrTeleport()
    {
        var s = Supplied();
        Assert.Throws<ArgumentException>(() => s.March("one", [new("x", "b", 1)]));
        Assert.Throws<ArgumentException>(() => s.March("one", [new("a", "b", 0)]));
        Assert.Throws<ArgumentException>(() => s.March("one", [new("a", "x", 2), new("a", "b", 2)]));
        var moving = s.March("one", [new("a", "x", 2), new("x", "b", 3)]);
        var early = moving.AdvanceTo(4).State;
        Assert.Equal("a", One(early).Location);
        Assert.Equal(FormationMode.Marching, One(early).Mode);
        var arrived = early.AdvanceTo(5).State;
        Assert.Equal("b", One(arrived).Location);
        Assert.False(arrived.GetAvailability("one").Command);
        Assert.Throws<ArgumentException>(() => arrived.Deploy("one", 1));
        var reconnected = arrived.AssignCommand("one", "remote").Deploy("one", 2);
        Assert.Equal(FormationMode.Deployed, One(reconnected.AdvanceTo(7).State).Mode);
    }

    [Fact]
    public void CommandAndSupplyAreIndependentRequirements()
    {
        Assert.Throws<ArgumentException>(() => Seed().Deploy("one", 1));
        Assert.Throws<ArgumentException>(() => Supplied().SetCommandEnabled("command", false).Deploy("one", 1));
        var expired = Deployed().AdvanceTo(100).State;
        Assert.True(expired.GetAvailability("one").Equipment);
        Assert.True(expired.GetAvailability("one").People);
        Assert.True(expired.GetAvailability("one").Command);
        Assert.False(expired.GetAvailability("one").Supply);
        Assert.Throws<ArgumentException>(() => expired.StartEpisode("one", 1, Losses()));
        Assert.Throws<ArgumentException>(() => Deployed().SetCommandEnabled("command", false).StartEpisode("one", 1, Losses()));
        Assert.Throws<ArgumentException>(() => Supplied().StartEpisode("one", 1, Losses()));
    }

    [Fact]
    public void ExternalMaterialEvidenceIsConsumedOnceAndNotAnInventory()
    {
        var s = Supplied();
        Assert.Single(s.Snapshot().UsedAllocationIds);
        Assert.Throws<ArgumentException>(() => s.Supply("one", Receipt("other", MaterialKind.Supply, 100), 100));
        var expired = s.AdvanceTo(100).State;
        Assert.Throws<ArgumentException>(() => expired.Supply("one", Receipt("supply-1", MaterialKind.Supply, 100), 100));
        Assert.Throws<ArgumentException>(() => Seed().Supply("one", Receipt("bad", MaterialKind.Equipment, 5), 5));
        Assert.Throws<ArgumentException>(() => Seed().Supply("one", Receipt("bad", MaterialKind.Supply, 5, location: "b"), 5));
        Assert.Throws<ArgumentException>(() => Seed().Supply("one", Receipt("bad", MaterialKind.Supply, 4), 5));
        var replenished = s.ReplenishEquipment("one", Receipt("equipment", MaterialKind.Equipment, 2));
        Assert.Equal(12, One(replenished).Equipment.Total);
        Assert.Throws<ArgumentException>(() => replenished.ReplenishEquipment("two", Receipt("equipment", MaterialKind.Equipment, 2, "two")));
        Assert.Equal(10, One(s).Equipment.Total);
    }

    [Fact]
    public void PersonnelCannotBeAssignedToTwoFormations()
    {
        var s = Seed().AssignPersonnel("one", "crew", 2);
        Assert.Equal(12, One(s).People.Single(p => p.Skill == "crew").Count);
        Assert.Throws<ArgumentException>(() => s.AssignPersonnel("two", "crew", 1));
        Assert.Equal(0, s.Snapshot().Skills.Single(p => p.Skill == "crew").Reserve);
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s.Snapshot() with
        {
            Formations = s.Snapshot().Formations.Select(f => f.Id == "two" ? f with { People = [new("crew", 1)] } : f).ToImmutableArray()
        }));
    }

    [Fact]
    public void RepairReservesFiniteTechniciansPartsAndLaborTime()
    {
        var s = Seed(); var parts = Receipt("parts", MaterialKind.SpareParts, 2);
        Assert.Throws<ArgumentException>(() => s.StartRepair("one", 2, 3, 1, parts));
        Assert.Throws<ArgumentException>(() => s.StartRepair("one", 2, 1, 1, parts));
        var repairing = s.StartRepair("one", 2, 1, 2, parts);
        Assert.Equal(1, repairing.GetAvailability("one").BusyTechnicians);
        Assert.Throws<ArgumentException>(() => repairing.AssignPersonnel("one", "technician", 1));
        Assert.Throws<ArgumentException>(() => repairing.WriteOff("one", 1));
        Assert.Throws<ArgumentException>(() => repairing.StartRepair("one", 1, 1, 1, Receipt("parts-2", MaterialKind.SpareParts, 1)));
        Assert.Equal(8, One(repairing.AdvanceTo(1).State).Equipment.Serviceable);
        var done = repairing.AdvanceTo(2).State;
        Assert.Equal(10, One(done).Equipment.Serviceable);
        Assert.Equal(0, One(done).Equipment.Repair);
        Assert.Equal(0, done.GetAvailability("one").BusyTechnicians);
    }

    [Fact]
    public void WriteoffMovesOnlyDamagedEquipmentAndDoesNotCreateReplacement()
    {
        var s = Seed().WriteOff("one", 2);
        Assert.Equal(new EquipmentBuckets(10, 8, 0, 2), One(s).Equipment);
        Assert.Throws<ArgumentException>(() => s.WriteOff("one", 1));
        Assert.Throws<ArgumentException>(() => s.StartRepair("one", 1, 1, 1, Receipt("parts", MaterialKind.SpareParts, 1)));
    }

    [Fact]
    public void EpisodeAppliesDeclaredBoundedAttritionOnlyAtCompletion()
    {
        var s = Deployed();
        Assert.Throws<ArgumentException>(() => s.StartEpisode("one", 1, Losses() with { EquipmentDamaged = 20 }));
        Assert.Throws<ArgumentException>(() => s.StartEpisode("one", 1, Losses() with { PersonnelLost = [new("crew", 11)] }));
        Assert.Throws<ArgumentException>(() => s.StartEpisode("one", 1, Losses() with { PersonnelLost = [new("crew", 1), new("crew", 1)] }));
        var pending = s.StartEpisode("one", 4, Losses());
        Assert.Throws<ArgumentException>(() => pending.SetCommandEnabled("command", false));
        var early = pending.AdvanceTo(6);
        Assert.Empty(early.Intents);
        Assert.Equal(8, One(early.State).Equipment.Serviceable);
        var result = early.State.AdvanceTo(7);
        Assert.Equal(new EquipmentBuckets(10, 5, 4, 1), One(result.State).Equipment);
        Assert.Equal(7, One(result.State).People.Single(p => p.Skill == "crew").Count);
        Assert.Equal(3, result.State.Snapshot().Skills.Single(p => p.Skill == "crew").Lost);
        Assert.Equal(new long[] { 1, 2, 3 }, result.Intents.Select(i => i.Id).ToArray());
        Assert.All(result.Intents, i => { Assert.Equal("fictional scenario wear", i.Cause); Assert.Equal(7, i.Time); });
        Assert.Empty(result.State.AdvanceTo(8).Intents);
    }

    [Fact]
    public void JsonSaveContinuationPreservesTimersReceiptsAndIntentCounters()
    {
        var pending = Deployed().StartEpisode("one", 4, Losses()).AdvanceTo(5).State;
        var json = JsonSerializer.Serialize(pending.Snapshot());
        var restored = ForcesState.Restore(JsonSerializer.Deserialize<ForcesSnapshot>(json)!);
        var expected = pending.AdvanceTo(7); var actual = restored.AdvanceTo(7);
        Assert.Equal(JsonSerializer.Serialize(expected.State.Snapshot()), JsonSerializer.Serialize(actual.State.Snapshot()));
        Assert.Equal(expected.Intents.ToArray(), actual.Intents.ToArray());
        var next = actual.State.StartEpisode("one", 2, new("second episode", 1, 0, [])).AdvanceTo(9);
        Assert.Equal(4, Assert.Single(next.Intents).Id);
        var repair = Seed().StartRepair("one", 2, 1, 2, Receipt("parts", MaterialKind.SpareParts, 2));
        var repairRestored = ForcesState.Restore(JsonSerializer.Deserialize<ForcesSnapshot>(JsonSerializer.Serialize(repair.Snapshot()))!);
        Assert.Equal(10, One(repairRestored.AdvanceTo(2).State).Equipment.Serviceable);
    }

    [Fact]
    public void LeapAndIncrementalAdvancesEmitIdenticalChronologicalIntentIds()
    {
        var s = Supplied().AssignPersonnel("two", "crew", 2)
            .ReplenishEquipment("two", Receipt("two-equipment", MaterialKind.Equipment, 2, "two"))
            .Supply("two", Receipt("two-supply", MaterialKind.Supply, 100, "two"), 100)
            .Deploy("one", 1).Deploy("two", 1).AdvanceTo(1).State;
        var pending = s.StartEpisode("one", 6, new("later", 1, 0, []))
            .StartEpisode("two", 2, new("earlier", 1, 0, []));
        var leap = pending.AdvanceTo(10);
        var early = pending.AdvanceTo(3);
        var late = early.State.AdvanceTo(10);
        Assert.Equal(early.Intents.Concat(late.Intents).ToArray(), leap.Intents.ToArray());
        Assert.Equal("two", leap.Intents[0].FormationId);
        Assert.Equal(3, leap.Intents[0].Time);
        Assert.Equal(7, leap.Intents[1].Time);
        Assert.Equal(JsonSerializer.Serialize(late.State.Snapshot()), JsonSerializer.Serialize(leap.State.Snapshot()));
        Assert.Equal(new[] { "one", "two" }, leap.State.Snapshot().Formations.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void FailedOperationsDoNotSpendReceiptsAndReplayAcrossKindsIsRejected()
    {
        var s = Seed();
        var before = JsonSerializer.Serialize(s.Snapshot());
        Assert.Throws<ArgumentException>(() => s.StartRepair("one", 2, 1, 1, Receipt("retry", MaterialKind.SpareParts, 2)));
        Assert.Equal(before, JsonSerializer.Serialize(s.Snapshot()));
        var repair = s.StartRepair("one", 2, 1, 2, Receipt("retry", MaterialKind.SpareParts, 2));
        var done = repair.AdvanceTo(2).State;
        Assert.Throws<ArgumentException>(() => done.Supply("one", Receipt("retry", MaterialKind.Supply, 1), 1));
        var restored = ForcesState.Restore(JsonSerializer.Deserialize<ForcesSnapshot>(JsonSerializer.Serialize(done.Snapshot()))!);
        Assert.Throws<ArgumentException>(() => restored.ReplenishEquipment("two", Receipt("retry", MaterialKind.Equipment, 1, "two")));
        Assert.Equal(before, JsonSerializer.Serialize(s.Snapshot()));
    }

    [Fact]
    public void SnapshotRecordCopiesCannotMutateStateAndRepairDeadlineIsExact()
    {
        var original = Seed().StartRepair("one", 2, 1, 2, Receipt("parts", MaterialKind.SpareParts, 2));
        var snapshot = original.Snapshot();
        var modified = snapshot with { Formations = snapshot.Formations.SetItem(0,
            snapshot.Formations[0] with { Location = "elsewhere", People = snapshot.Formations[0].People.SetItem(0, new("crew", 0)) }) };
        Assert.Equal("elsewhere", modified.Formations[0].Location);
        Assert.Equal("a", One(original).Location);
        Assert.Equal(10, One(original).People.Single(p => p.Skill == "crew").Count);
        Assert.NotNull(One(original.AdvanceTo(1).State).RepairJob);
        Assert.Null(One(original.AdvanceTo(2).State).RepairJob);
        Assert.Equal(10, One(original.AdvanceTo(2).State.AdvanceTo(2).State).Equipment.Serviceable);
    }

    [Fact]
    public void RestoreRejectsNullRecordsAndInconsistentPendingPayloads()
    {
        var snapshot = Seed().Snapshot();
        Assert.Throws<ArgumentNullException>(() => ForcesState.Restore(null!));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(snapshot with { Commands = [null!] }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(snapshot with { Skills = [null!] }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(snapshot with { Formations = [null!] }));
        foreach (var malformed in new[] {
            One(Seed()) with { Equipment = null! },
            One(Seed()) with { People = [null!] },
            One(Seed()) with { Pending = new(0, 1, "a", null) },
            One(Seed()) with { Mode = FormationMode.Marching, SupplyThrough = 5, Pending = new(0, 0, "b", null) },
            One(Seed()) with { RepairJob = new(0, 1, 2, 1) }
        })
            Assert.Throws<ArgumentException>(() => ForcesState.Restore(snapshot with { Formations = snapshot.Formations.SetItem(0, malformed) }));
        Assert.Throws<ArgumentException>(() => Supplied().March("one", [null!]));
        Assert.Throws<ArgumentException>(() => Deployed().StartEpisode("one", 1, new("invalid", 0, 0, [null!])));
    }

    [Fact]
    public void RestoreRejectsBadConservationTimeDuplicatesAndCounters()
    {
        var s = Supplied().Deploy("one", 3).Snapshot();
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s with { Time = 3 }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s with { IntentCounter = -1 }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s with { UsedAllocationIds = ["x", "x"] }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s with { Skills = [new("crew", 13, 2, 0), new("technician", 3, 1, 0)] }));
        Assert.Throws<ArgumentException>(() => ForcesState.Restore(s with { Formations = s.Formations.Select(f => f.Id == "one" ? f with { Equipment = new(10, 9, 2, 0) } : f).ToImmutableArray() }));
        Assert.Throws<ArgumentException>(() => Supplied().AdvanceTo(-1));
        var maxTime = ForcesState.Restore(Seed().Snapshot() with { Time = long.MaxValue });
        Assert.Throws<OverflowException>(() => maxTime.Supply("one", Receipt("overflow", MaterialKind.Supply, 1), 1));
        var maxCounter = ForcesState.Restore(Deployed().Snapshot() with { IntentCounter = long.MaxValue });
        var episode = maxCounter.StartEpisode("one", 1, new("overflow", 1, 0, []));
        Assert.Throws<OverflowException>(() => episode.AdvanceTo(4));
        Assert.Equal(8, One(episode).Equipment.Serviceable);
    }
}
