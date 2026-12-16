using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Ultfront.Simulation.Persistence;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, "generated", "persistence", Guid.NewGuid().ToString("N"));
    private readonly List<string> owned = [];
    private static readonly SaveVersions Versions = new(1, "model-1", "content-1");
    private string PathFor(string name = "save.json")
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        owned.Add(path);
        owned.Add(SaveStore<ContinuationDto>.BackupPath(path));
        return path;
    }

    public sealed record ContinuationDto(long Tick, ulong RandomState, long[] OrderedAmounts);
    private static ContinuationDto Step(ContinuationDto state) => new(state.Tick + 1,
        unchecked(state.RandomState * 6364136223846793005UL + 1), state.OrderedAmounts.Select(x => x + 3).ToArray());

    [Fact]
    public void RoundTripDtoContinuesAndProducesDeterministicBytes()
    {
        var store = new SaveStore<ContinuationDto>(Versions);
        var state = new ContinuationDto(12, 42, [10, 20]);
        string first = PathFor();
        string second = PathFor("second.json");
        store.Save(first, state);
        store.Save(second, state);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
        var expected = Step(state);
        var actual = Step(store.Load(first));
        Assert.Equal(expected.Tick, actual.Tick);
        Assert.Equal(expected.RandomState, actual.RandomState);
        Assert.Equal(expected.OrderedAmounts, actual.OrderedAmounts);
    }

    [Fact]
    public void LongDestinationFilenameCanBeSavedAndReplaced()
    {
        string path = PathFor(new string('a', 215) + ".json");
        var store = new SaveStore<ContinuationDto>(Versions);
        var state = new ContinuationDto(1, 2, [3]);
        store.Save(path, state);
        store.Save(path, Step(state));
        Assert.Equal(2, store.Load(path).Tick);
        Assert.Equal(1, store.RecoverBackup(path).Tick);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public sealed record LenientNumbers(int Value);

    public sealed record LenientNumberProperty(
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] int Value);

    [Fact]
    public void NumberHandlingAttributesCannotRelaxStrictNumbers()
    {
        string path = PathFor();
        var rawStore = new SaveStore<JsonElement>(Versions);
        rawStore.Save(path, JsonSerializer.SerializeToElement(new { Value = "42" }));
        var typeStore = new SaveStore<LenientNumbers>(Versions);
        var propertyStore = new SaveStore<LenientNumberProperty>(Versions);
        Assert.Throws<InvalidDataException>(() => typeStore.Load(path));
        Assert.Throws<InvalidDataException>(() => propertyStore.Load(path));

        string typePath = PathFor("type-numbers.json");
        string propertyPath = PathFor("property-numbers.json");
        typeStore.Save(typePath, new(42));
        propertyStore.Save(propertyPath, new(42));
        Assert.Equal(JsonValueKind.Number, rawStore.Load(typePath).GetProperty("Value").ValueKind);
        Assert.Equal(JsonValueKind.Number, rawStore.Load(propertyPath).GetProperty("Value").ValueKind);
        Assert.Equal(42, typeStore.Load(typePath).Value);
        Assert.Equal(42, propertyStore.Load(propertyPath).Value);
    }

    [Fact]
    public void BackupIsPreviousSaveAndRecoveryRequiresExplicitCall()
    {
        var store = new SaveStore<ContinuationDto>(Versions);
        string path = PathFor();
        var original = new ContinuationDto(1, 2, [3]);
        store.Save(path, original);
        store.Save(path, Step(original));
        store.Save(path, Step(Step(original)));
        Assert.Equal(2, store.RecoverBackup(path).Tick);
        File.WriteAllText(path, "{broken");
        Assert.Throws<InvalidDataException>(() => store.Load(path));
        Assert.Throws<InvalidDataException>(() => store.Save(path, original));
        Assert.Equal(2, store.RecoverBackup(path).Tick);
    }

    [Theory]
    [InlineData("formatVersion", "2")]
    [InlineData("modelVersion", "\"other-model\"")]
    [InlineData("contentVersion", "\"other-content\"")]
    [InlineData("sha256", "\"0000000000000000000000000000000000000000000000000000000000000000\"")]
    [InlineData("extra", "1")]
    public void RejectsEnvelopeMismatch(string field, string value)
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root[field] = JsonNode.Parse(value);
        File.WriteAllText(path, root.ToJsonString());
        Assert.Throws<InvalidDataException>(() => store.Load(path));
    }

    [Theory]
    [InlineData("{\"Tick\":1,\"RandomState\":2,\"OrderedAmounts\":[3],\"Unknown\":4}")]
    [InlineData("{\"Tick\":1,\"Tick\":2,\"RandomState\":2,\"OrderedAmounts\":[3]}")]
    public void RejectsUnknownPayloadFieldsAndDuplicatesEvenWithMatchingHash(string payload)
    {
        string path = PathFor();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        File.WriteAllText(path, "{\"formatVersion\":1,\"modelVersion\":\"model-1\",\"contentVersion\":\"content-1\",\"sha256\":\"" + hash + "\",\"payload\":" + payload + "}");
        Assert.Throws<InvalidDataException>(() => new SaveStore<ContinuationDto>(Versions).Load(path));
    }

    [Fact]
    public void RejectsTruncationAndDuplicateEnvelopeProperties()
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        string valid = File.ReadAllText(path);
        File.WriteAllText(path, valid[..^1]);
        Assert.Throws<InvalidDataException>(() => store.Load(path));
        File.WriteAllText(path, valid.Replace("\"formatVersion\":1", "\"formatVersion\":1,\"formatVersion\":1", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => store.Load(path));
    }

    [Fact]
    public void FailedSerializationAndFailedReplacementPreserveOldFile()
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        byte[] before = File.ReadAllBytes(path);
        var options = new JsonSerializerOptions();
        options.Converters.Add(new ThrowingConverter());
        Assert.Throws<InvalidOperationException>(() => new SaveStore<ContinuationDto>(Versions, options: options).Save(path, new(2, 3, [4])));
        Assert.Equal(before, File.ReadAllBytes(path));
        string backup = SaveStore<ContinuationDto>.BackupPath(path);
        Directory.CreateDirectory(backup); // Neither platform can replace a directory with the backup file.
        try
        {
            Exception? failure = Record.Exception(() => store.Save(path, new(2, 3, [4])));
            Assert.True(failure is IOException or UnauthorizedAccessException,
                $"Expected a filesystem replacement failure, got {failure?.GetType().Name ?? "no exception"}.");
        }
        finally
        {
            Directory.Delete(backup);
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void ByteAndDepthLimitsRejectOversizedDataBeforeReplacement()
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        byte[] before = File.ReadAllBytes(path);
        var small = new SaveStore<ContinuationDto>(Versions, new(512, 128, 4));
        Assert.Throws<InvalidDataException>(() => small.Save(path, new(1, 2, new long[200])));
        Assert.Equal(before, File.ReadAllBytes(path));
        File.WriteAllText(path, new string(' ', 513));
        Assert.Throws<InvalidDataException>(() => small.Load(path));
        File.WriteAllText(path, "{\"payload\":[[[[[]]]]]}");
        Assert.Throws<InvalidDataException>(() => small.Load(path));
    }

    public readonly struct ReadonlyValue
    {
        public int Value { get; }
        public ReadonlyValue(int value) => Value = value;
    }
    private sealed class ReadonlyConverter : JsonConverter<ReadonlyValue>
    {
        public override ReadonlyValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt32());
        public override void Write(Utf8JsonWriter writer, ReadonlyValue value, JsonSerializerOptions options) => writer.WriteNumberValue(value.Value);
    }
    [Fact]
    public void CallerSuppliedConverterRestoresReadonlyStruct()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new ReadonlyConverter());
        var store = new SaveStore<ReadonlyValue>(Versions, options: options);
        string path = PathFor();
        store.Save(path, new(73));
        Assert.Equal(73, store.Load(path).Value);
    }
    private static string Envelope(string payload)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        return "{\"formatVersion\":1,\"modelVersion\":\"model-1\",\"contentVersion\":\"content-1\",\"sha256\":\"" + hash + "\",\"payload\":" + payload + "}";
    }

    [Fact]
    public void ChecksumCoversExactPayloadBytesIncludingWhitespaceAndEscapes()
    {
        string path = PathFor();
        var store = new SaveStore<JsonElement>(Versions);
        const string payload = "{ \"Name\":\"\\u0061\", \"Number\":1e0 }";
        File.WriteAllText(path, Envelope(payload));
        Assert.Equal("a", store.Load(path).GetProperty("Name").GetString());
        string valid = File.ReadAllText(path);
        File.WriteAllText(path, valid.Replace("\\u0061", "a", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => store.Load(path));
        File.WriteAllText(path, valid.Replace("{ \"Name\"", "{\"Name\"", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => store.Load(path));
        store.Save(PathFor("written.json"), JsonSerializer.SerializeToElement(new { Name = "a<é", Number = 1 }));
        using var written = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "written.json")));
        string raw = written.RootElement.GetProperty("payload").GetRawText();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))),
            written.RootElement.GetProperty("sha256").GetString());
    }

    [Fact]
    public void ExactPayloadByteLimitIncludesInternalWhitespace()
    {
        string path = PathFor();
        string payload = "{\"Value\":1" + new string(' ', 64) + "}";
        File.WriteAllText(path, Envelope(payload));
        var atLimit = new SaveStore<JsonElement>(Versions, new(2048, Encoding.UTF8.GetByteCount(payload)));
        Assert.Equal(1, atLimit.Load(path).GetProperty("Value").GetInt32());
        var belowLimit = new SaveStore<JsonElement>(Versions, new(2048, Encoding.UTF8.GetByteCount(payload) - 1));
        Assert.Throws<InvalidDataException>(() => belowLimit.Load(path));
    }

    [Theory]
    [InlineData("{\"Nested\":[{\"a\":1,\"a\":2}]}")]
    [InlineData("{\"a\":1,\"\\u0061\":2}")]
    public void RejectsNestedAndEscapedDuplicateProperties(string payload)
    {
        string path = PathFor();
        File.WriteAllText(path, Envelope(payload));
        Assert.Throws<InvalidDataException>(() => new SaveStore<JsonElement>(Versions).Load(path));
    }

    [Fact]
    public void ClonesOptionsWithoutFreezingOrMutatingCallerOptions()
    {
        string path = PathFor();
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
        var store = new SaveStore<ContinuationDto>(Versions, options: options);
        Assert.False(options.IsReadOnly);
        Assert.True(options.WriteIndented);
        Assert.True(options.PropertyNameCaseInsensitive);
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.Converters.Add(new ThrowingConverter());
        store.Save(path, new(1, 2, [3]));
        Assert.Equal(1, store.Load(path).Tick);
        Assert.Contains("\"Tick\":1", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.DoesNotContain("\n", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsNullInputsAndNullPayloads()
    {
        Assert.Throws<ArgumentNullException>(() => new SaveStore<ContinuationDto>(null!));
        Assert.Throws<ArgumentNullException>(() => SaveStore<ContinuationDto>.BackupPath(null!));
        Assert.Throws<ArgumentException>(() => SaveStore<ContinuationDto>.BackupPath(" "));
        var store = new SaveStore<ContinuationDto>(Versions);
        string path = PathFor();
        Assert.Throws<ArgumentNullException>(() => store.Save(path, null!));
        Assert.False(File.Exists(path));
        File.WriteAllText(path, Envelope("null"));
        Assert.Throws<InvalidDataException>(() => store.Load(path));
        Assert.Throws<InvalidDataException>(() => new SaveStore<JsonElement>(Versions).Load(path));
        Assert.Throws<InvalidDataException>(() => new SaveStore<JsonElement>(Versions).Save(PathFor("null-element.json"), JsonSerializer.SerializeToElement<object?>(null)));
    }

    [Fact]
    public void MissingPrimaryNeverFallsBackOrCreatesBackup()
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        Assert.False(File.Exists(SaveStore<ContinuationDto>.BackupPath(path)));
        store.Save(path, new(2, 3, [4]));
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => store.Load(path));
        Assert.Equal(1, store.RecoverBackup(path).Tick);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(0, 1, 64)]
    [InlineData(512, 0, 64)]
    [InlineData(512, 513, 64)]
    [InlineData(512, 128, 1)]
    [InlineData(512, 128, 257)]
    public void RejectsInvalidLimits(int fileBytes, int payloadBytes, int depth)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaveStore<ContinuationDto>(Versions, new(fileBytes, payloadBytes, depth)));
    }

    [Fact]
    public void PartiallySerializedPayloadFailurePreservesPrimaryAndBackup()
    {
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        store.Save(path, new(2, 3, [4]));
        byte[] primary = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(SaveStore<ContinuationDto>.BackupPath(path));
        var options = new JsonSerializerOptions();
        options.Converters.Add(new PartialWriteConverter());
        Assert.Throws<InvalidOperationException>(() => new SaveStore<ContinuationDto>(Versions, options: options).Save(path, new(3, 4, [5])));
        Assert.Equal(primary, File.ReadAllBytes(path));
        Assert.Equal(backup, File.ReadAllBytes(SaveStore<ContinuationDto>.BackupPath(path)));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    private sealed class PartialWriteConverter : JsonConverter<ContinuationDto>
    {
        public override ContinuationDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, ContinuationDto value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("Partial", new string('x', 32768));
            writer.Flush();
            throw new InvalidOperationException("Failure after flushing a partial payload.");
        }
    }

    [Fact]
    public void WindowsLockedPrimaryFailurePreservesPrimaryAndBackup()
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = PathFor();
        var store = new SaveStore<ContinuationDto>(Versions);
        store.Save(path, new(1, 2, [3]));
        store.Save(path, new(2, 3, [4]));
        byte[] primary = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(SaveStore<ContinuationDto>.BackupPath(path));
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => store.Save(path, new(3, 4, [5])));
        Assert.Equal(primary, File.ReadAllBytes(path));
        Assert.Equal(backup, File.ReadAllBytes(SaveStore<ContinuationDto>.BackupPath(path)));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Theory]
    [InlineData(0, "model", "content")]
    [InlineData(-1, "model", "content")]
    [InlineData(1, null, "content")]
    [InlineData(1, " ", "content")]
    [InlineData(1, "model", null)]
    [InlineData(1, "model", "")]
    public void RejectsInvalidVersionConfiguration(int format, string? model, string? content)
    {
        Assert.Throws<ArgumentException>(() => new SaveStore<ContinuationDto>(new(format, model!, content!)));
    }

    private sealed class ThrowingConverter : JsonConverter<ContinuationDto>
    {
        public override ContinuationDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new InvalidOperationException("test");
        public override void Write(Utf8JsonWriter writer, ContinuationDto value, JsonSerializerOptions options) => throw new InvalidOperationException("test");
    }
    public void Dispose()
    {
        foreach (string path in owned.Distinct()) if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }
}
