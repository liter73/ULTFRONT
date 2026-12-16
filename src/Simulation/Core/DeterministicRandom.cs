using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace Ultfront.Simulation.Core;

/// <summary>Versioned SplitMix64, modulo-2^64 arithmetic is intentional.</summary>
public sealed class DeterministicRandom(ulong state)
{
    public ulong State { get; private set; } = state;
    public ulong NextUInt64()
    {
        unchecked
        {
            State += 0x9E3779B97F4A7C15UL;
            ulong z = State;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
    public int NextInt(int exclusiveMaximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exclusiveMaximum);
        ulong bound = (ulong)exclusiveMaximum;
        ulong threshold = unchecked(0UL - bound) % bound;
        ulong value;
        do { value = NextUInt64(); } while (value < threshold);
        return (int)(value % bound);
    }
}

public sealed record RandomStreamState(string Name, ulong State);

public sealed class RandomStreams(ulong seed)
{
    private readonly SortedDictionary<string, DeterministicRandom> streams = new(StringComparer.Ordinal);
    public DeterministicRandom Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128) throw new ArgumentException("Stream name exceeds 128 characters.", nameof(name));
        if (streams.TryGetValue(name, out var stream)) return stream;
        ulong hash = 14695981039346656037UL;
        foreach (byte b in Encoding.UTF8.GetBytes(name)) hash = unchecked((hash ^ b) * 1099511628211UL);
        stream = new(seed ^ hash);
        streams.Add(name, stream);
        return stream;
    }
    public IReadOnlyList<RandomStreamState> Capture() =>
        Array.AsReadOnly(streams.Select(pair => new RandomStreamState(pair.Key, pair.Value.State)).ToArray());
}
