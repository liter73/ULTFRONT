using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Primitives;

/// <summary>Signed minor currency units. No exchange or implicit currency conversion.</summary>
public readonly record struct Money
{
    public long MinorUnits { get; }
    public string Currency { get; }
    public Money(long minorUnits, string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        MinorUnits = minorUnits;
        Currency = currency;
    }
    public static Money operator +(Money left, Money right)
    {
        if (left.Currency is null || !StringComparer.Ordinal.Equals(left.Currency, right.Currency))
            throw new ArgumentException("Currencies must be initialized and equal.");
        return new(checked(left.MinorUnits + right.MinorUnits), left.Currency);
    }
}

public readonly record struct Mass
{
    public long Grams { get; }
    public Mass(long grams) { ArgumentOutOfRangeException.ThrowIfNegative(grams); Grams = grams; }
    public static Mass FromKilograms(long kilograms) => new(checked(kilograms * 1000));
    public static Mass operator +(Mass a, Mass b) => new(checked(a.Grams + b.Grams));
    public static Mass operator -(Mass a, Mass b) => new(checked(a.Grams - b.Grams));
}

public readonly record struct Energy
{
    public long Joules { get; }
    public Energy(long joules) { ArgumentOutOfRangeException.ThrowIfNegative(joules); Joules = joules; }
}

public readonly record struct Power
{
    public long Watts { get; }
    public Power(long watts) { ArgumentOutOfRangeException.ThrowIfNegative(watts); Watts = watts; }
    public Energy OverHours(long hours)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hours);
        return new(checked(checked(Watts * hours) * 3600));
    }
}

/// <summary>Whole game hours since scenario epoch, not wall-clock time.</summary>
public readonly record struct SimInstant : IComparable<SimInstant>
{
    public long Hour { get; }
    public SimInstant(long hour) { ArgumentOutOfRangeException.ThrowIfNegative(hour); Hour = hour; }
    public SimInstant AddHours(long hours)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hours);
        return new(checked(Hour + hours));
    }
    public int CompareTo(SimInstant other) => Hour.CompareTo(other.Hour);
}

/// <summary>Latitude [-90,90], longitude [-180,180) in millionths of a degree.</summary>
public readonly record struct SpherePosition
{
    public int LatitudeMicrodegrees { get; }
    public int LongitudeMicrodegrees { get; }
    public SpherePosition(int latitudeMicrodegrees, int longitudeMicrodegrees)
    {
        if (latitudeMicrodegrees is < -90_000_000 or > 90_000_000)
            throw new ArgumentOutOfRangeException(nameof(latitudeMicrodegrees));
        if (longitudeMicrodegrees is < -180_000_000 or >= 180_000_000)
            throw new ArgumentOutOfRangeException(nameof(longitudeMicrodegrees));
        LatitudeMicrodegrees = latitudeMicrodegrees;
        LongitudeMicrodegrees = longitudeMicrodegrees;
    }
}
