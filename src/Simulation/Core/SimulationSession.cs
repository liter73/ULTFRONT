using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Ultfront.Simulation.Primitives;
using Ultfront.Simulation.Inventory;

namespace Ultfront.Simulation.Core;

/// <summary>Single-writer kernel. No wall clock, renderer, I/O, or global random source.</summary>
public sealed class SimulationSession : ISimulationCommands, ISimulationQueries
{
    public const string ModelVersion = "inventory-1";
    public const int MaximumPendingEvents = 4096;
    public const int MaximumCommands = 100_000;
    private readonly SortedDictionary<long, (SimulationCommand Command, CommandReceipt Receipt)> processed = new();
    private readonly SortedSet<ScheduledMarker> scheduled = new(Comparer<ScheduledMarker>.Create((a, b) =>
    {
        int c = a.Due.Hour.CompareTo(b.Due.Hour);
        if (c == 0) c = a.Phase.CompareTo(b.Phase);
        return c == 0 ? a.Id.Value.CompareTo(b.Id.Value) : c;
    }));
    private readonly Dictionary<long, ScheduledMarker> byId = new();
    private readonly EventJournal journal = new(512);
    private readonly RandomStreams random;
    private readonly InventoryBook inventory;
    private long nextEventId = 1;
    public ulong Seed { get; }
    public SimInstant Time { get; private set; }

    public SimulationSession(ulong seed, InventorySetup? setup = null)
    {
        inventory = new(setup);
        Seed = seed;
        random = new(seed);
        // Reserved diagnostic stream proves controlled RNG plumbing; no invented gameplay.
        random.Get("kernel");
        journal.Append(Time, SimulationPhase.Publish, "session.created", "Simulation initialized; model inventory-1.");
        foreach (var entry in inventory.Snapshot().History)
            journal.Append(Time, SimulationPhase.Publish, entry.Kind,
                $"Lot #{entry.Lot}: {entry.Quantity} g; source: {entry.Reason}");
    }

    public CommandReceipt Execute(CommandEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!envelope.Id.IsValid || envelope.Command is null)
            return new(envelope.Id, CommandStatus.Invalid, "A positive command ID and payload are required.");
        if (processed.TryGetValue(envelope.Id.Value, out var previous))
            return previous.Command == envelope.Command ? previous.Receipt :
                new(envelope.Id, CommandStatus.Conflict, "Command ID was already used with a different payload.");
        if (envelope.Command is not (ScheduleMarker or CancelEvent or RescheduleEvent or InventoryCommand) ||
            envelope.Command is InventoryCommand unsupported && !InventoryBook.Supports(unsupported.Operation))
            return new(envelope.Id, CommandStatus.Invalid, "Unsupported command type.");
        if (processed.Count >= MaximumCommands)
            return new(envelope.Id, CommandStatus.CapacityExceeded, "Command history capacity reached; IDs are not silently forgotten.");

        CommandReceipt receipt = envelope.Command switch
        {
            InventoryCommand stock => ExecuteInventory(envelope.Id, stock),
            ScheduleMarker marker => Schedule(envelope.Id, marker),
            CancelEvent cancel => Cancel(envelope.Id, cancel),
            RescheduleEvent move => Reschedule(envelope.Id, move),
            _ => new(envelope.Id, CommandStatus.Invalid, "Unsupported command type.")
        };
        processed.Add(envelope.Id.Value, (envelope.Command, receipt));
        if (receipt.Status != CommandStatus.Accepted)
            journal.Append(Time, SimulationPhase.Commands, "command.rejected", receipt.Reason, commandId: envelope.Id);
        return receipt;
    }

    private CommandReceipt ExecuteInventory(Id<CommandTag> id, InventoryCommand command)
    {
        var result = inventory.Apply(command.Operation, Time, id);
        var status = result.Status switch
        {
            InventoryStatus.Accepted => CommandStatus.Accepted,
            InventoryStatus.NotFound => CommandStatus.NotFound,
            InventoryStatus.CapacityExceeded => CommandStatus.CapacityExceeded,
            InventoryStatus.InsufficientStock => CommandStatus.InsufficientStock,
            _ => CommandStatus.Invalid
        };
        if (status == CommandStatus.Accepted)
            journal.Append(Time, SimulationPhase.Commands, result.Code, result.Reason, commandId: id);
        return new(id, status, result.Reason);
    }

    private CommandReceipt Schedule(Id<CommandTag> commandId, ScheduleMarker command)
    {
        if (command.Due.Hour <= Time.Hour || !Enum.IsDefined(command.Phase) || command.Phase == SimulationPhase.Commands ||
            string.IsNullOrWhiteSpace(command.Message) || command.Message.Length > 256)
            return new(commandId, CommandStatus.Invalid, "Event must be future-dated, have a valid post-command phase, and a message of 1..256 characters.");
        if (scheduled.Count >= MaximumPendingEvents)
            return new(commandId, CommandStatus.CapacityExceeded, "Scheduled-event capacity reached.");
        var id = new Id<ScheduledEventTag>(nextEventId);
        long next = checked(nextEventId + 1);
        var cause = journal.Append(Time, SimulationPhase.Commands, "event.scheduled", command.Message, commandId: commandId);
        var marker = new ScheduledMarker(id, command.Due, command.Phase, command.Message, cause.Id);
        scheduled.Add(marker); byId.Add(id.Value, marker); nextEventId = next;
        return new(commandId, CommandStatus.Accepted, "Event scheduled.", id);
    }

    private CommandReceipt Cancel(Id<CommandTag> commandId, CancelEvent command)
    {
        if (!command.EventId.IsValid || !byId.TryGetValue(command.EventId.Value, out var marker))
            return new(commandId, CommandStatus.NotFound, "Pending event does not exist.");
        journal.Append(Time, SimulationPhase.Commands, "event.cancelled", marker.Message, marker.Cause, commandId);
        scheduled.Remove(marker); byId.Remove(marker.Id.Value);
        return new(commandId, CommandStatus.Accepted, "Event cancelled.", marker.Id);
    }

    private CommandReceipt Reschedule(Id<CommandTag> commandId, RescheduleEvent command)
    {
        if (command.Due.Hour <= Time.Hour)
            return new(commandId, CommandStatus.Invalid, "Rescheduled time must be strictly in the future.");
        if (!command.EventId.IsValid || !byId.TryGetValue(command.EventId.Value, out var marker))
            return new(commandId, CommandStatus.NotFound, "Pending event does not exist.");
        var cause = journal.Append(Time, SimulationPhase.Commands, "event.rescheduled", marker.Message, marker.Cause, commandId);
        var replacement = marker with { Due = command.Due, Cause = cause.Id };
        scheduled.Remove(marker); scheduled.Add(replacement); byId[marker.Id.Value] = replacement;
        return new(commandId, CommandStatus.Accepted, "Event rescheduled.", marker.Id);
    }

    // Campaign composes this exact clock and stock book; these hooks never run for legacy sessions.
    internal InventoryBook CampaignInventory => inventory;
    internal static SimulationSession RestoreCampaign(ulong seed, long hour, InventoryState stock) => new(seed, hour, stock);
    private SimulationSession(ulong seed, long hour, InventoryState stock) : this(seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hour);
        inventory = InventoryBook.Restore(stock);
        Time = new(hour);
    }

    public void AdvanceOneHour()
    {
        Time = Time.AddHours(1);
        // Queue is sorted by hour, fixed phase, then stable event ID.
        while (scheduled.Count > 0 && scheduled.Min!.Due.Hour <= Time.Hour)
        {
            var marker = scheduled.Min!;
            journal.Append(Time, marker.Phase, "marker.completed", marker.Message, marker.Cause);
            scheduled.Remove(marker); byId.Remove(marker.Id.Value);
        }
    }

    public SimulationSnapshot Snapshot()
    {
        var events = Array.AsReadOnly(scheduled.ToArray());
        var states = random.Capture();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(ModelVersion); writer.Write(Seed); writer.Write(Time.Hour); writer.Write(nextEventId);
            writer.Write(journal.Count); writer.Write(journal.Digest);
            inventory.WriteCanonical(writer);
            writer.Write(states.Count);
            foreach (var state in states) { writer.Write(state.Name); writer.Write(state.State); }
            writer.Write(events.Count);
            foreach (var marker in events)
            {
                writer.Write(marker.Id.Value); writer.Write(marker.Due.Hour); writer.Write((int)marker.Phase);
                writer.Write(marker.Message); writer.Write(marker.Cause.Value);
            }
            writer.Write(processed.Count);
            foreach (var pair in processed)
            {
                writer.Write(pair.Key);
                WriteCommand(writer, pair.Value.Command);
                writer.Write((int)pair.Value.Receipt.Status); writer.Write(pair.Value.Receipt.Reason);
                writer.Write(pair.Value.Receipt.EventId?.Value ?? 0);
            }
        }
        return new(ModelVersion, Seed, Time, events, journal.Capture(), journal.Count, journal.Digest,
            states, Convert.ToHexString(SHA256.HashData(stream.ToArray())), inventory.Snapshot());
    }

    private static void WriteCommand(BinaryWriter writer, SimulationCommand command)
    {
        switch (command)
        {
            case InventoryCommand stock:
                writer.Write("inventory"); InventoryBook.WriteOperation(writer, stock.Operation); break;
            case ScheduleMarker marker:
                writer.Write("schedule"); writer.Write(marker.Due.Hour); writer.Write((int)marker.Phase);
                writer.Write(marker.Message is not null);
                if (marker.Message is not null) writer.Write(marker.Message);
                break;
            case CancelEvent cancel:
                writer.Write("cancel"); writer.Write(cancel.EventId.Value); break;
            case RescheduleEvent move:
                writer.Write("reschedule"); writer.Write(move.EventId.Value); writer.Write(move.Due.Hour); break;
            default: throw new InvalidOperationException("Unregistered command cannot be fingerprinted.");
        }
    }
}
