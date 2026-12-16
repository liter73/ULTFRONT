using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Primitives;
using Ultfront.Simulation.Inventory;

namespace Ultfront.Simulation.Core;

public enum SimulationPhase
{
    Commands, ScheduledEvents, Contracts, Planning, Reservation, Energy, Production,
    Outputs, Logistics, Consumption, Settlement, Fiscal, Organizations, Publish
}

public abstract record SimulationCommand;
/// <summary>Engineering diagnostic, not an economic or military event.</summary>
public sealed record ScheduleMarker(SimInstant Due, SimulationPhase Phase, string Message) : SimulationCommand;
public sealed record CancelEvent(Id<ScheduledEventTag> EventId) : SimulationCommand;
public sealed record RescheduleEvent(Id<ScheduledEventTag> EventId, SimInstant Due) : SimulationCommand;
public sealed record InventoryCommand(InventoryOperation Operation) : SimulationCommand;
public sealed record CommandEnvelope(Id<CommandTag> Id, SimulationCommand Command);
public enum CommandStatus { Accepted, Invalid, Conflict, NotFound, CapacityExceeded, InsufficientStock }
public sealed record CommandReceipt(Id<CommandTag> CommandId, CommandStatus Status, string Reason,
    Id<ScheduledEventTag>? EventId = null);
public sealed record ScheduledMarker(Id<ScheduledEventTag> Id, SimInstant Due, SimulationPhase Phase,
    string Message, Id<JournalEntryTag> Cause);
public sealed record JournalEntry(Id<JournalEntryTag> Id, SimInstant Time, SimulationPhase Phase,
    string Code, string Message, Id<JournalEntryTag>? Cause, Id<CommandTag>? CommandId);
public sealed record SimulationSnapshot(string ModelVersion, ulong Seed, SimInstant Time,
    IReadOnlyList<ScheduledMarker> ScheduledEvents, IReadOnlyList<JournalEntry> RecentEvents,
    long TotalJournalEntries, string JournalDigest, IReadOnlyList<RandomStreamState> RandomStates,
    string StateHash, InventorySnapshot Inventory);

public interface ISimulationQueries { SimulationSnapshot Snapshot(); }
public interface ISimulationCommands { CommandReceipt Execute(CommandEnvelope envelope); }
