using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Primitives;

/// <summary>Positive stable identifier. default(Id&lt;T&gt;) is invalid at API boundaries.</summary>
public readonly record struct Id<T>
{
    public long Value { get; }
    public bool IsValid => Value > 0;
    public Id(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        Value = value;
    }
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class PlanetTag;
public sealed class RegionTag;
public sealed class OrganizationTag;
public sealed class CommandTag;
public sealed class ScheduledEventTag;
public sealed class JournalEntryTag;
public sealed class WarehouseTag;
public sealed class SiteTag;
public sealed class LotTag;
public sealed class ReservationTag;
