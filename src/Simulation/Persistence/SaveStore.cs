using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ultfront.Simulation.Persistence;

public sealed record SaveVersions(int FormatVersion, string ModelVersion, string ContentVersion);

public sealed record SaveLimits(int MaximumFileBytes = 16 * 1024 * 1024,
    int MaximumPayloadBytes = 12 * 1024 * 1024, int MaximumDepth = 64);

/// <summary>Bounded, versioned DTO storage. Callers own capture, restore and semantic validation.</summary>
public sealed class SaveStore<TState> where TState : notnull
{
    private readonly SaveVersions versions;
    private readonly SaveLimits limits;
    private readonly JsonSerializerOptions options;
    private readonly JsonDocumentOptions documentOptions;

    public SaveStore(SaveVersions versions, SaveLimits? limits = null, JsonSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(versions);
        if (versions.FormatVersion <= 0 || string.IsNullOrWhiteSpace(versions.ModelVersion) ||
            string.IsNullOrWhiteSpace(versions.ContentVersion))
            throw new ArgumentException("All three versions must be explicit and nonempty.", nameof(versions));
        this.versions = versions;
        this.limits = limits ?? new SaveLimits();
        if (this.limits.MaximumFileBytes <= 0 || this.limits.MaximumPayloadBytes <= 0 ||
            this.limits.MaximumPayloadBytes > this.limits.MaximumFileBytes || this.limits.MaximumDepth is < 2 or > 256)
            throw new ArgumentOutOfRangeException(nameof(limits));
        this.options = options is null ? new JsonSerializerOptions() : new JsonSerializerOptions(options);
        this.options.WriteIndented = false;
        this.options.MaxDepth = this.limits.MaximumDepth;
        this.options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        this.options.TypeInfoResolver = (this.options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(info =>
            {
                if (info.Kind != JsonTypeInfoKind.Object) return;
                if (info.Properties.Any(property => property.IsExtensionData))
                    throw new NotSupportedException("Save DTOs cannot use JSON extension data.");
                info.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
                info.NumberHandling = JsonNumberHandling.Strict;
                foreach (var property in info.Properties)
                    property.NumberHandling = JsonNumberHandling.Strict;
            });
        this.options.AllowTrailingCommas = false;
        this.options.ReadCommentHandling = JsonCommentHandling.Disallow;
        this.options.PropertyNameCaseInsensitive = false;
        this.options.NumberHandling = JsonNumberHandling.Strict;
        this.options.MakeReadOnly();
        documentOptions = new JsonDocumentOptions { MaxDepth = this.limits.MaximumDepth };
    }

    public static string BackupPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path + ".bak";
    }

    /// <summary>Never falls back to backup. Invalid files throw InvalidDataException.</summary>
    public TState Load(string path) => Decode(ReadBounded(path));

    /// <summary>Explicitly reads the backup; does not change either file or hide primary failures.</summary>
    public TState RecoverBackup(string path) => Load(BackupPath(path));

    /// <summary>Validates before commit, flushes a same-directory temp file and atomically replaces.</summary>
    public void Save(string path, TState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string fullPath = Path.GetFullPath(path);
        byte[] bytes = Encode(state);
        _ = Decode(bytes); // No replacement if converters cannot read what they wrote.
        if (File.Exists(fullPath)) _ = Load(fullPath); // Preserve an existing good backup on corruption.
        string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            _ = Decode(ReadBounded(temporary));
            if (File.Exists(fullPath))
                File.Replace(temporary, fullPath, BackupPath(fullPath));
            else
                File.Move(temporary, fullPath);
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private byte[] Encode(TState state)
    {
        using var payloadStream = new LimitedStream(limits.MaximumPayloadBytes);
        JsonSerializer.Serialize(payloadStream, state, options);
        byte[] payloadBytes = payloadStream.ToArray();
        using var payload = JsonDocument.Parse(payloadBytes, documentOptions);
        CheckProperties(payload.RootElement);
        if (payload.RootElement.ValueKind == JsonValueKind.Null) throw Invalid("Null state.");
        using var envelope = new LimitedStream(limits.MaximumFileBytes);
        using (var writer = new Utf8JsonWriter(envelope))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", versions.FormatVersion);
            writer.WriteString("modelVersion", versions.ModelVersion);
            writer.WriteString("contentVersion", versions.ContentVersion);
            writer.WriteString("sha256", Convert.ToHexString(SHA256.HashData(payloadBytes)));
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payloadBytes);
            writer.WriteEndObject();
        }
        return envelope.ToArray();
    }

    private TState Decode(byte[] bytes)
    {
        try
        {
            if (bytes.Length > limits.MaximumFileBytes) throw Invalid("File exceeds byte limit.");
            using var doc = JsonDocument.Parse(bytes, documentOptions);
            CheckProperties(doc.RootElement);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("Envelope must be an object.");
            string[] fields = ["formatVersion", "modelVersion", "contentVersion", "sha256", "payload"];
            if (root.EnumerateObject().Count() != fields.Length || fields.Any(f => !root.TryGetProperty(f, out _)))
                throw Invalid("Unknown or missing envelope field.");
            if (root.GetProperty("formatVersion").GetInt32() != versions.FormatVersion ||
                root.GetProperty("modelVersion").GetString() != versions.ModelVersion ||
                root.GetProperty("contentVersion").GetString() != versions.ContentVersion)
                throw Invalid("Unsupported format, model or content version.");
            var payload = root.GetProperty("payload");
            if (payload.ValueKind == JsonValueKind.Null) throw Invalid("Null state.");
            string rawPayload = payload.GetRawText();
            if (Encoding.UTF8.GetByteCount(rawPayload) > limits.MaximumPayloadBytes)
                throw Invalid("Payload exceeds byte limit.");
            byte[] payloadBytes = Encoding.UTF8.GetBytes(rawPayload);
            string? hash = root.GetProperty("sha256").GetString();
            if (hash is null || hash.Length != 64 ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), SHA256.HashData(payloadBytes)))
                throw Invalid("Payload checksum mismatch.");
            return JsonSerializer.Deserialize<TState>(payloadBytes, options) ?? throw Invalid("Null state.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("Invalid save data.", ex);
        }
    }

    private void CheckProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Invalid("Duplicate JSON property.");
                CheckProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CheckProperties(item);
    }

    private byte[] ReadBounded(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > limits.MaximumFileBytes) throw Invalid("File exceeds byte limit.");
        using var stream = new LimitedStream(limits.MaximumFileBytes);
        file.CopyTo(stream);
        return stream.ToArray();
    }

    private static InvalidDataException Invalid(string message) => new(message);

    private sealed class LimitedStream(int maximum) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
        private void Check(int count)
        {
            if (Position > maximum - (long)count) throw Invalid("Serialized data exceeds byte limit.");
        }
    }
}
