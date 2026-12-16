using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Diagnostics;
using Ultfront.Simulation.Core;

namespace Ultfront.Simulation.Application;

public sealed record HostSnapshot(SimulationSnapshot Simulation, int Speed, string? LastCommandResult);

/// <summary>Owns the only simulation writer. Rendering only reads immutable publications.</summary>
public sealed class SimulationHost : IDisposable
{
    private const int MaximumMailbox = 1024;
    private readonly object lifecycle = new();
    private readonly ConcurrentQueue<HostInput> mailbox = new();
    private readonly AutoResetEvent wake = new(false);
    private readonly Thread worker;
    private readonly SimulationSession session;
    private HostSnapshot latest;
    private Exception? failure;
    private volatile bool stopping;
    private int queued;
    private int disposed;
    public SimulationHost(ulong seed, Ultfront.Simulation.Inventory.InventorySetup? inventory = null)
    {
        session = new(seed, inventory);
        latest = new(session.Snapshot(), 0, null);
        worker = new Thread(Run) { IsBackground = true, Name = "Simulation single writer" };
        worker.Start();
    }
    public HostSnapshot Latest
    {
        get
        {
            var exception = Volatile.Read(ref failure);
            if (exception is not null) throw new InvalidOperationException("Simulation worker failed.", exception);
            return Volatile.Read(ref latest);
        }
    }
    public void SetSpeed(int hoursPerSecond)
    {
        if (hoursPerSecond is not (0 or 1 or 4 or 16)) throw new ArgumentOutOfRangeException(nameof(hoursPerSecond));
        Enqueue(new(Speed: hoursPerSecond));
    }
    public void Step() => Enqueue(new(Step: true));
    public void Send(CommandEnvelope command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Enqueue(new(Command: command));
    }
    private void Enqueue(HostInput input)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (Volatile.Read(ref failure) is { } exception) throw new InvalidOperationException("Simulation worker failed.", exception);
            if (Interlocked.Increment(ref queued) > MaximumMailbox)
            {
                Interlocked.Decrement(ref queued);
                throw new InvalidOperationException("Simulation command mailbox is full.");
            }
            mailbox.Enqueue(input);
            wake.Set();
        }
    }
    private void Run()
    {
        try
        {
            int speed = 0;
            double debt = 0;
            long previous = Stopwatch.GetTimestamp();
            string? result = null;
            while (!stopping)
            {
                long now = Stopwatch.GetTimestamp();
                // Wall-time pacing only. Clamp stalls to one real second; no offline catch-up.
                double elapsed = Math.Min(1.0, (now - previous) / (double)Stopwatch.Frequency);
                previous = now;
                debt += elapsed * speed;
                bool changed = false;
                while (mailbox.TryDequeue(out var input))
                {
                    Interlocked.Decrement(ref queued);
                    if (input.Speed is { } requested) { speed = requested; debt = 0; }
                    if (input.Step)
                    {
                        if (speed == 0) { session.AdvanceOneHour(); result = "Stepped one game hour."; }
                        else result = "Manual step requires pause.";
                    }
                    if (input.Command is { } command)
                    {
                        var receipt = session.Execute(command);
                        result = $"{receipt.Status}: {receipt.Reason}";
                    }
                    changed = true;
                }
                for (int steps = 0; debt >= 1 && steps < 8; steps++)
                {
                    session.AdvanceOneHour(); debt -= 1; changed = true;
                }
                if (changed) Volatile.Write(ref latest, new(session.Snapshot(), speed, result));
                wake.WaitOne(10);
            }
        }
        catch (Exception exception) { Volatile.Write(ref failure, exception); }
    }
    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed != 0) return;
            disposed = 1;
            stopping = true;
            wake.Set();
        }
        worker.Join();
        wake.Dispose();
        GC.SuppressFinalize(this);
    }
    private sealed record HostInput(int? Speed = null, bool Step = false, CommandEnvelope? Command = null);
}
