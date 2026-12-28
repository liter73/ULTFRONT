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
    private const int CheckpointHours = 5 * ColonyWorld.HoursPerDay;
    private const int SaveFormat = 2;
    private const string SaveModel = "colony-14", SaveContent = "colony-config-14";
    /// <summary>Saves of models 2–12 still load; the world migrates accounting and inventories on restore.</summary>
    private static readonly SaveVersions[] Previous = [new(2, "colony-2", "colony-config-2"), new(2, "colony-3", "colony-config-3"),
        new(2, "colony-4", "colony-config-4"), new(2, "colony-5", "colony-config-5"), new(2, "colony-6", "colony-config-6"),
        new(2, "colony-7", "colony-config-7"), new(2, "colony-8", "colony-config-8"), new(2, "colony-9", "colony-config-9"), new(2, "colony-10", "colony-config-10"),
        new(2, "colony-11", "colony-config-11"), new(2, "colony-12", "colony-config-12"),
        new(2, "colony-13", "colony-config-13")];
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
    private byte[] checkpoint = [];
    private long checkpointHour;
    private bool commanded = true; // the checkpoint does not know the last command yet
    private SaveShelf? shelf;
    private TimeSpan autosaveEvery;
    private long lastSave = Stopwatch.GetTimestamp();
    private bool unsaved;
    /// <summary>Tests break the world here, inside an hour that is not finished yet.</summary>
    internal Action<ColonyWorld>? WithinHour { get; set; }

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
        for (int i = 0; i < hours; i++) if (Hour() is { } failed) { Publish(failed); throw new InvalidOperationException(failed); }
        Publish(); return latest.World;
    });

    public Task<CommandResult> Send(Func<ColonyWorld, CommandResult> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Queue(() =>
        {
            Remember();
            long hour = world.Hour;
            CommandResult result;
            try { result = command(world); }
            catch (Exception e) { Publish(TakeBack(hour, e)); throw; }
            commanded = true; unsaved |= result.Ok;
            Publish(); return result;
        });
    }

    /// <summary>One hour of the game. After a failure the world stands where it was and the text says what happened.</summary>
    private string? Hour()
    {
        Remember();
        long hour = world.Hour;
        try { world.AdvanceOneHour(); WithinHour?.Invoke(world); }
        catch (Exception e) { return TakeBack(hour, e); }
        unsaved = true;
        return null;
    }

    // The state to return to is copied after every command and every few days. The hours since then are repeated:
    // the simulation has no chance of its own, so they give exactly the same world.
    private void Remember()
    {
        if (!commanded && world.Hour - checkpointHour < CheckpointHours) return;
        checkpoint = JsonSerializer.SerializeToUtf8Bytes(world.State, ColonyWorld.SaveOptions());
        checkpointHour = world.Hour; commanded = false;
    }

    /// <summary>Returns to the end of the given hour after a failure and writes a report. Gives the text for the player.</summary>
    private string TakeBack(long hour, Exception cause)
    {
        speed = 0; debt = 0;
        world = ColonyWorld.Restore(config, JsonSerializer.Deserialize<ColonyState>(checkpoint, ColonyWorld.SaveOptions())!);
        while (world.Hour < hour) world.AdvanceOneHour();
        string text = $"Сбой расчёта, игра на паузе. Партия возвращена на день {hour / ColonyWorld.HoursPerDay + 1}, {hour % ColonyWorld.HoursPerDay:00}:00. Если сбой повторится, загрузите более раннее сохранение.";
        if (shelf is null) return text;
        try
        {
            string path = shelf.Report(hour, cause);
            System.IO.File.Delete(path); // the report of the same hour
            saves.Save(path, world.State);
            return $"{text} Отчёт: {path}";
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return text; }
    }

    /// <summary>Turns on autosaves: once in the given time while the game changes, before loading another game and on exit.</summary>
    public void Autosave(SaveShelf folder, TimeSpan every) => _ = Queue(() => { shelf = folder; autosaveEvery = every; return true; });

    private string? WriteAutosave(string? except = null)
    {
        if (shelf is null || !unsaved) return null;
        lastSave = Stopwatch.GetTimestamp();
        try
        {
            world.CheckInvariants();
            string path = shelf.NextAutosave(except);
            SetAsideOtherVersion(path);
            try { saves.Save(path, world.State); }
            catch (System.IO.InvalidDataException) when (System.IO.File.Exists(path))
            {
                System.IO.File.Move(path, path + ".old", overwrite: true); // a damaged file must not stop autosaves
                saves.Save(path, world.State);
            }
            unsaved = false;
            return null;
        }
        catch (Exception e)
        {
            return "Автосохранение не удалось: " + e.Message;
        }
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
        unsaved = false; lastSave = Stopwatch.GetTimestamp();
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
    /// <summary>Whether this version of the game understands the save.</summary>
    internal static bool CanRead(JsonElement root) =>
        IsVersion(root, new(SaveFormat, SaveModel, SaveContent)) || Previous.Any(v => IsVersion(root, v));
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
        var loaded = ColonyWorld.Restore(config, (previous >= 0 ? previousSaves[previous] : saves).Load(path));
        string? warning = WriteAutosave(System.IO.Path.GetFullPath(path)); // the game that is being left
        world = loaded; commanded = true; unsaved = false;
        speed = 0; debt = 0; lastSituation = 0; NewSituation(); Publish(warning); return true;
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
                int ran = 0; string? failed = null;
                while (debt >= 1 && ran < MaxHoursPerTick)
                {
                    ran++;
                    if ((failed = Hour()) is not null) break;
                    debt -= 1;
                    if (NewSituation() && pauseOnSituations) { speed = 0; debt = 0; }
                }
                if (debt >= 1) debt = 1; // Never pile up a backlog the machine cannot catch up with.
                if (ran > 0) Publish(failed);
                if (unsaved && shelf is not null && Stopwatch.GetElapsedTime(lastSave) >= autosaveEvery && WriteAutosave() is { } problem) Publish(problem);
            }
            WriteAutosave();
        }
        catch (Exception e) { Volatile.Write(ref failure, e); }
    }

    public void Dispose()
    {
        lock (lifecycle) { if (disposed) return; disposed = true; mailbox.CompleteAdding(); }
        worker.Join(); mailbox.Dispose(); GC.SuppressFinalize(this);
    }
}
