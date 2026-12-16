using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Core;

/// <summary>Bounded UI history with a digest of the complete event sequence.
/// This is NOT durable storage or an accounting ledger.</summary>
internal sealed class EventJournal(int capacity)
{
    private readonly Queue<JournalEntry> recent = new();
    private byte[] digest = new byte[32];
    public long Count { get; private set; }
    public string Digest => Convert.ToHexString(digest);
    public JournalEntry Append(SimInstant time, SimulationPhase phase, string code, string message,
        Id<JournalEntryTag>? cause = null, Id<CommandTag>? commandId = null)
    {
        long next = checked(Count + 1);
        if (cause is { } parent && (!parent.IsValid || parent.Value >= next))
            throw new ArgumentException("Cause must refer to a previous journal entry.", nameof(cause));
        var entry = new JournalEntry(new(next), time, phase, code, message, cause, commandId);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(digest);
            writer.Write(next); writer.Write(time.Hour); writer.Write((int)phase);
            writer.Write(code); writer.Write(message); writer.Write(cause?.Value ?? 0);
            writer.Write(commandId?.Value ?? 0);
        }
        digest = SHA256.HashData(stream.ToArray());
        Count = next;
        recent.Enqueue(entry);
        if (recent.Count > capacity) recent.Dequeue();
        return entry;
    }
    public IReadOnlyList<JournalEntry> Capture() => Array.AsReadOnly(recent.ToArray());
}
