using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Ultfront.Simulation.Application;

/// <param name="Problem">Why the file cannot be loaded, null when it can.</param>
public sealed record SaveSlot(string Path, string Name, bool Auto, DateTime Written, long Hour, long Population, string? Problem);

/// <summary>Folder with the saves of all games: named ones, a few rotating autosaves and reports about failures.</summary>
public sealed class SaveShelf(string folder)
{
    public const int Autosaves = 3, LongestName = 60;
    private const string Named = "save-", Auto = "auto-", Suffix = ".json";
    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>File of a named save. Signs that file systems reject are replaced.</summary>
    public string PathOf(string name)
    {
        string clean = new([.. name.Trim().Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c).Take(LongestName)]);
        if (string.IsNullOrWhiteSpace(clean)) throw new ArgumentException("Введите название сохранения.");
        Directory.CreateDirectory(Folder);
        return Path.Combine(Folder, Named + clean + Suffix);
    }

    /// <summary>The first unused autosave, then the oldest one.</summary>
    public string NextAutosave(string? except = null)
    {
        Directory.CreateDirectory(Folder);
        return Enumerable.Range(1, Autosaves).Select(i => Path.Combine(Folder, Auto + i + Suffix)).Where(path => path != except)
            .OrderBy(path => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue).First();
    }

    /// <summary>All saves, the newest first.</summary>
    public IReadOnlyList<SaveSlot> List()
    {
        if (!Directory.Exists(Folder)) return [];
        return [.. new DirectoryInfo(Folder).GetFiles("*" + Suffix)
            .Where(f => f.Name.StartsWith(Named, StringComparison.Ordinal) || f.Name.StartsWith(Auto, StringComparison.Ordinal))
            .Select(Read).OrderByDescending(s => s.Written).ThenBy(s => s.Path, StringComparer.Ordinal)];
    }

    private static SaveSlot Read(FileInfo file)
    {
        bool auto = file.Name.StartsWith(Auto, StringComparison.Ordinal);
        string name = auto ? "Автосохранение" : Path.GetFileNameWithoutExtension(file.Name)[Named.Length..];
        var slot = new SaveSlot(file.FullName, name, auto, file.LastWriteTime, 0, 0, null);
        try
        {
            using var stream = file.OpenRead();
            using var doc = JsonDocument.Parse(stream);
            var payload = doc.RootElement.GetProperty("payload");
            return slot with
            {
                Hour = payload.GetProperty("Hour").GetInt64(),
                Population = payload.GetProperty("Cities").EnumerateArray().Sum(c => c.GetProperty("Population").GetInt64()),
                Problem = ColonyHost.CanRead(doc.RootElement) ? null : "другая версия игры"
            };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return slot with { Problem = "файл повреждён" };
        }
    }

    public void Delete(SaveSlot slot)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(slot.Path)) != Folder) throw new ArgumentException("Файл не из папки сохранений.");
        File.Delete(slot.Path);
        File.Delete(slot.Path + ".bak");
    }

    /// <summary>File for the state before a failure, with the error text beside it.</summary>
    internal string Report(long hour, Exception cause)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, $"crash-{hour}");
        File.WriteAllText(path + ".txt", $"ULTFRONT, {DateTime.Now:yyyy-MM-dd HH:mm}, игровой час {hour + 1}\n\n{cause}\n");
        return path + Suffix;
    }
}
