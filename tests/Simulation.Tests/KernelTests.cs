using Ultfront.Simulation.Core;
using Ultfront.Simulation.Primitives;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class KernelTests
{
    private static CommandEnvelope Schedule(long id, long hour, string message = "checkpoint", SimulationPhase phase = SimulationPhase.ScheduledEvents) =>
        new(new(id), new ScheduleMarker(new(hour), phase, message));

    private sealed record UnknownCommand : SimulationCommand;
    [Fact] public void UnsupportedCommandsDoNotPoisonSnapshots()
    {
        var sim = new SimulationSession(1);
        var hash = sim.Snapshot().StateHash;
        Assert.Equal(CommandStatus.Invalid, sim.Execute(new(new(1), new UnknownCommand())).Status);
        Assert.Equal(hash, sim.Snapshot().StateHash);
    }
    [Fact] public void NullAndEmptyRejectedPayloadsHaveDistinctFingerprints()
    {
        var a = new SimulationSession(1); var b = new SimulationSession(1);
        a.Execute(new(new(1), new ScheduleMarker(new(1), SimulationPhase.Publish, null!)));
        b.Execute(new(new(1), new ScheduleMarker(new(1), SimulationPhase.Publish, "")));
        Assert.NotEqual(a.Snapshot().StateHash, b.Snapshot().StateHash);
    }
    [Fact] public void CommandHistoryCapacityDoesNotForgetOldReceipts()
    {
        var sim = new SimulationSession(1);
        var first = Schedule(1, 0);
        var original = sim.Execute(first);
        for (int i = 2; i <= SimulationSession.MaximumCommands; i++) sim.Execute(Schedule(i, 0));
        Assert.Equal(CommandStatus.CapacityExceeded, sim.Execute(Schedule(100001, 2)).Status);
        Assert.Equal(original, sim.Execute(first));
    }
    [Fact] public void EventsNeverFireEarlyAndHaveCausalLinks()
    {
        var sim = new SimulationSession(42);
        Assert.Equal(CommandStatus.Accepted, sim.Execute(Schedule(1, 2)).Status);
        sim.AdvanceOneHour();
        Assert.Single(sim.Snapshot().ScheduledEvents);
        Assert.DoesNotContain(sim.Snapshot().RecentEvents, x => x.Code == "marker.completed");
        sim.AdvanceOneHour();
        var snapshot = sim.Snapshot();
        Assert.Empty(snapshot.ScheduledEvents);
        var completed = Assert.Single(snapshot.RecentEvents, x => x.Code == "marker.completed");
        Assert.Equal(2, completed.Time.Hour);
        Assert.Contains(snapshot.RecentEvents, x => x.Id == completed.Cause && x.Code == "event.scheduled");
    }
    [Fact] public void EqualTimeEventsUsePhaseThenStableId()
    {
        var sim = new SimulationSession(1);
        sim.Execute(Schedule(1, 1, "late", SimulationPhase.Publish));
        sim.Execute(Schedule(2, 1, "first"));
        sim.Execute(Schedule(3, 1, "second"));
        sim.AdvanceOneHour();
        Assert.Equal(new[] { "first", "second", "late" }, sim.Snapshot().RecentEvents.Where(x => x.Code == "marker.completed").Select(x => x.Message));
    }
    [Fact] public void RepeatedCommandsAreIdempotentAndConflictsDoNotMutate()
    {
        var sim = new SimulationSession(1);
        var command = Schedule(1, 5);
        var receipt = sim.Execute(command); var hash = sim.Snapshot().StateHash;
        Assert.Equal(receipt, sim.Execute(command));
        Assert.Equal(hash, sim.Snapshot().StateHash);
        Assert.Equal(CommandStatus.Conflict, sim.Execute(Schedule(1, 6)).Status);
        Assert.Equal(hash, sim.Snapshot().StateHash);
    }
    [Fact] public void InvalidCommandsAreRejectedAndTheirReplaysDoNotMutate()
    {
        var sim = new SimulationSession(1);
        var command = Schedule(1, 0);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(command).Status);
        var hash = sim.Snapshot().StateHash;
        Assert.Equal(CommandStatus.Invalid, sim.Execute(command).Status);
        Assert.Equal(hash, sim.Snapshot().StateHash);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(Schedule(2, 1, "", SimulationPhase.Commands)).Status);
        Assert.Equal(CommandStatus.Invalid, sim.Execute(new(default, command.Command)).Status);
        Assert.Empty(sim.Snapshot().ScheduledEvents);
    }
    [Fact] public void CancelAndRescheduleDoNotDuplicateOrLeaveStaleQueueItems()
    {
        var sim = new SimulationSession(42);
        var id = sim.Execute(Schedule(1, 1)).EventId!.Value;
        Assert.Equal(CommandStatus.Accepted, sim.Execute(new(new(2), new RescheduleEvent(id, new(3)))).Status);
        sim.AdvanceOneHour();
        Assert.Single(sim.Snapshot().ScheduledEvents);
        Assert.Equal(CommandStatus.Accepted, sim.Execute(new(new(3), new CancelEvent(id))).Status);
        for (int i = 0; i < 5; i++) sim.AdvanceOneHour();
        Assert.Empty(sim.Snapshot().ScheduledEvents);
        Assert.DoesNotContain(sim.Snapshot().RecentEvents, x => x.Code == "marker.completed");
        Assert.Equal(CommandStatus.NotFound, sim.Execute(new(new(4), new CancelEvent(id))).Status);
    }
    [Fact] public void SnapshotCollectionsCannotMutateKernelOrChangeRetroactively()
    {
        var sim = new SimulationSession(1);
        var before = sim.Snapshot();
        Assert.Throws<NotSupportedException>(() => ((IList<JournalEntry>)before.RecentEvents).Clear());
        sim.Execute(Schedule(1, 1)); sim.AdvanceOneHour();
        Assert.Equal(0, before.Time.Hour);
        Assert.Single(before.RecentEvents);
    }
    [Fact] public void BoundedJournalKeepsDigestAndMonotonicIds()
    {
        var sim = new SimulationSession(1);
        for (int i = 1; i <= 600; i++) sim.Execute(Schedule(i, i));
        for (int i = 0; i < 600; i++) sim.AdvanceOneHour();
        var snapshot = sim.Snapshot();
        Assert.Equal(512, snapshot.RecentEvents.Count);
        Assert.Equal(1201, snapshot.TotalJournalEntries);
        Assert.Equal(1201, snapshot.RecentEvents[^1].Id.Value);
        Assert.Equal(64, snapshot.JournalDigest.Length);
    }
    [Fact] public void EventCapacityRejectsWithoutConsumingAnEventId()
    {
        var sim = new SimulationSession(1);
        for (int i = 1; i <= SimulationSession.MaximumPendingEvents; i++)
            Assert.Equal(CommandStatus.Accepted, sim.Execute(Schedule(i, 10)).Status);
        Assert.Equal(CommandStatus.CapacityExceeded, sim.Execute(Schedule(5000, 10)).Status);
        sim.Execute(new(new(5001), new CancelEvent(new(1))));
        Assert.Equal(SimulationSession.MaximumPendingEvents + 1, sim.Execute(Schedule(5002, 10)).EventId!.Value.Value);
    }
    [Fact] public void FoundationScenarioMatchesPinnedGoldenHash()
    {
        var sim = new SimulationSession(42);
        sim.Execute(new(new(1), new ScheduleMarker(new(48), SimulationPhase.ScheduledEvents, "Headless diagnostic checkpoint")));
        for (int i = 0; i < 48; i++) sim.AdvanceOneHour();
        Assert.Equal("2A683365A52B6BCC6D532460DE6F5D850F7DE4EDEDF434E50456DDEE62820A93", sim.Snapshot().StateHash);
    }
    [Fact] public void DeterminismSurvivesDifferentSnapshotFrequencies()
    {
        var a = new SimulationSession(42); var b = new SimulationSession(42);
        a.Execute(Schedule(1, 4)); b.Execute(Schedule(1, 4));
        for (int i = 0; i < 100; i++) { a.AdvanceOneHour(); a.Snapshot(); b.AdvanceOneHour(); }
        Assert.Equal(a.Snapshot().StateHash, b.Snapshot().StateHash);
        Assert.NotEqual(a.Snapshot().StateHash, new SimulationSession(43).Snapshot().StateHash);
    }
    [Fact] public void RandomCommandSequencesPreserveQueueInvariantsAndReplayHashes()
    {
        var a = new SimulationSession(99); var b = new SimulationSession(99);
        var rng = new DeterministicRandom(17);
        for (int i = 1; i <= 2000; i++)
        {
            CommandEnvelope command = rng.NextInt(3) switch
            {
                0 => Schedule(i, a.Time.Hour + rng.NextInt(8) + 1),
                1 => new(new(i), new CancelEvent(new(rng.NextInt(i) + 1))),
                _ => new(new(i), new RescheduleEvent(new(rng.NextInt(i) + 1), a.Time.AddHours(2)))
            };
            Assert.Equal(a.Execute(command), b.Execute(command));
            if (i % 3 == 0) { a.AdvanceOneHour(); b.AdvanceOneHour(); }
            var snapshot = a.Snapshot();
            Assert.All(snapshot.ScheduledEvents, x => Assert.True(x.Due.Hour > snapshot.Time.Hour));
            Assert.Equal(snapshot.ScheduledEvents.Count, snapshot.ScheduledEvents.Select(x => x.Id).Distinct().Count());
            if (i % 100 == 0) Assert.Equal(snapshot.StateHash, b.Snapshot().StateHash);
        }
    }
}
