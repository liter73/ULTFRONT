using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Colony;
using Ultfront.Simulation.Persistence;

namespace Ultfront.Simulation.Application;

public sealed record ColonyHostSnapshot(ColonySnapshot World, int Speed, string? Error);

/// <summary>
/// One worker thread owns the colony world: commands, hours, saves and loads all go through its queue.
/// Wall-clock time only paces how many game hours run per second; it never enters the simulation.
/// </summary>
public sealed class ColonyHost : IDisposable
{
    private const int MaxHoursPerTick = 64;
    private const int SaveFormat = 2;
    private const string SaveModel = "colony-12", SaveContent = "colony-config-12";
    /// <summary>Saves of models 2–11 still load; the world migrates accounting and inventories on restore.</summary>
    private static readonly SaveVersions[] Previous = [new(2, "colony-2", "colony-config-2"), new(2, "colony-3", "colony-config-3"),
        new(2, "colony-4", "colony-config-4"), new(2, "colony-5", "colony-config-5"), new(2, "colony-6", "colony-config-6"),
        new(2, "colony-7", "colony-config-7"), new(2, "colony-8", "colony-config-8"), new(2, "colony-9", "colony-config-9"), new(2, "colony-10", "colony-config-10"),
        new(2, "colony-11", "colony-config-11")];
    private readonly BlockingCollection<Action> mailbox = new(1024);
    private readonly Thread worker;
    private readonly object lifecycle = new();
    private readonly ColonyConfig config;
    private readonly SaveStore<ColonyState> saves;
    private readonly SaveStore<ColonyState>[] previousSaves;
    private ColonyWorld world;
    private ColonyHostSnapshot latest;
    private int speed;
    private bool pauseOnSituations;
    private long lastSituation;
    private double debt;
    private bool disposed;
    private Exception? failure;

    public ColonyHost(ColonyConfig config, ulong? seed = null)
    {
        this.config = config;
        saves = new(new(SaveFormat, SaveModel, SaveContent), options: ColonyWorld.SaveOptions());
        previousSaves = Previous.Select(v => new SaveStore<ColonyState>(v, options: ColonyWorld.SaveOptions())).ToArray();
        world = ColonyWorld.Create(config, seed);
        latest = new(world.Snapshot(), 0, null);
        worker = new(Run) { IsBackground = true, Name = "Colony single writer" };
        worker.Start();
    }

    public ColonyConfig Config => config;
    public ColonyHostSnapshot Latest
    {
        get
        {
            if (Volatile.Read(ref failure) is { } e) throw new InvalidOperationException("Colony worker failed.", e);
            return Volatile.Read(ref latest);
        }
    }

    public void SetSpeed(int hoursPerSecond)
    {
        if (Array.IndexOf(config.Speeds, hoursPerSecond) < 0) throw new ArgumentOutOfRangeException(nameof(hoursPerSecond));
        _ = Queue(() => { speed = hoursPerSecond; debt = 0; Publish(); return true; });
    }

    /// <summary>Whether a new situation that needs the player's decision stops the clock.</summary>
    public void PauseOnSituations(bool enabled) => _ = Queue(() => pauseOnSituations = enabled);

    /// <summary>True once for every situation that has arisen since the last look.</summary>
    private bool NewSituation()
    {
        long newest = 0;
        foreach (var s in world.State.Situations) newest = Math.Max(newest, s.Id);
        if (newest <= lastSituation) return false;
        lastSituation = newest;
        return true;
    }

    public Task<ColonySnapshot> Step(int hours = 1) => Queue(() =>
    {
        if (speed != 0) throw new InvalidOperationException("Manual step requires pause.");
        world.AdvanceHours(hours); Publish(); return latest.World;
    });

    public Task<CommandResult> Send(Func<ColonyWorld, CommandResult> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Queue(() => { var result = command(world); Publish(); return result; });
    }

    /// <summary>Read-only question to the world on its own thread (for example, what investors would pay for a plot).</summary>
    public Task<T> Ask<T>(Func<ColonyWorld, T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Queue(() => query(world));
    }

    public Task SaveAsync(string path) => Queue(() =>
    {
        world.CheckInvariants();
        world.CheckAccountingHistory();
        SetAsideOtherVersion(path);
        saves.Save(path, world.State);
        return true;
    });

    /// <summary>
    /// A save written by an older version of the game would block saving (the store keeps unreadable files as a guard
    /// against corruption). A well-formed file of another version is not corruption: it is moved to "*.old" and kept.
    /// </summary>
    private static void SetAsideOtherVersion(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (!System.IO.File.Exists(full)) return;
        try
        {
            using var stream = System.IO.File.OpenRead(full);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            bool sameVersion = IsVersion(root, new(SaveFormat, SaveModel, SaveContent));
            if (sameVersion || !root.TryGetProperty("payload", out _)) return; // Same version or not a save at all: the store decides.
        }
        catch (JsonException) { return; }
        System.IO.File.Move(full, full + ".old", overwrite: true);
    }
    private static bool IsVersion(JsonElement root, SaveVersions v) =>
        root.TryGetProperty("formatVersion", out var format) && format.TryGetInt32(out int f) && f == v.FormatVersion &&
        root.TryGetProperty("modelVersion", out var model) && model.GetString() == v.ModelVersion &&
        root.TryGetProperty("contentVersion", out var content) && content.GetString() == v.ContentVersion;

    /// <summary>Index of the earlier model version the file was saved in, or -1 (current version, or not a readable save).</summary>
    private static int PreviousVersion(string path)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(System.IO.Path.GetFullPath(path));
            using var doc = JsonDocument.Parse(stream);
            return Array.FindIndex(Previous, v => IsVersion(doc.RootElement, v));
        }
        catch (Exception e) when (e is JsonException or System.IO.IOException) { return -1; }
    }

    public Task LoadAsync(string path) => Queue(() =>
    {
        int previous = PreviousVersion(path);
        world = ColonyWorld.Restore(config, (previous >= 0 ? previousSaves[previous] : saves).Load(path));
        speed = 0; debt = 0; lastSituation = 0; NewSituation(); Publish(); return true;
    });

    private Task<T> Queue<T>(Func<T> action)
    {
        var promise = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failure is { } e) throw new InvalidOperationException("Colony worker failed.", e);
            if (!mailbox.TryAdd(() =>
            {
                try { promise.SetResult(action()); }
                catch (Exception e) { promise.SetException(e); }
            })) throw new InvalidOperationException("Colony command queue is full.");
        }
        return promise.Task;
    }

    private void Publish(string? error = null) => Volatile.Write(ref latest, new(world.Snapshot(), speed, error));

    private void Run()
    {
        long previous = Stopwatch.GetTimestamp();
        try
        {
            while (!mailbox.IsCompleted)
            {
                if (mailbox.TryTake(out var action, 10))
                {
                    action();
                    for (int n = 0; n < 255 && mailbox.TryTake(out action); n++) action();
                }
                long now = Stopwatch.GetTimestamp();
                debt += Math.Min(0.25, (now - previous) / (double)Stopwatch.Frequency) * speed;
                previous = now;
                if (mailbox.IsAddingCompleted) { debt = 0; continue; }
                int ran = 0;
                try
                {
                    while (debt >= 1 && ran < MaxHoursPerTick) 
                    {
                        world.AdvanceOneHour(); debt -= 1; ran++;
                        if (NewSituation() && pauseOnSituations) { speed = 0; debt = 0; }
                    }
                    if (debt >= 1) debt = 1; // Never pile up a backlog the machine cannot catch up with.
                    if (ran > 0) Publish();
                }
                catch (Exception e) { speed = 0; debt = 0; Publish(e.Message); }
            }
        }
        catch (Exception e) { Volatile.Write(ref failure, e); }
    }

    public void Dispose()
    {
        lock (lifecycle) { if (disposed) return; disposed = true; mailbox.CompleteAdding(); }
        worker.Join(); mailbox.Dispose(); GC.SuppressFinalize(this);
    }
}
