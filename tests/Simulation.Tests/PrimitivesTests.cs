using Ultfront.Simulation.Primitives;
using Ultfront.Simulation.Core;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class PrimitivesTests
{
    [Fact] public void IdentifiersRequirePositiveValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Id<PlanetTag>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Id<PlanetTag>(-1));
        Assert.False(default(Id<PlanetTag>).IsValid);
        Assert.Equal(4, new Id<PlanetTag>(4).Value);
    }
    [Fact] public void MoneyNeverMixesCurrenciesOrOverflows()
    {
        Assert.Equal(new Money(123, "test"), new Money(100, "test") + new Money(23, "test"));
        Assert.Throws<ArgumentException>(() => new Money(1, "a") + new Money(1, "b"));
        Assert.Throws<ArgumentException>(() => default(Money) + default(Money));
        Assert.Throws<OverflowException>(() => new Money(long.MaxValue, "a") + new Money(1, "a"));
    }
    [Fact] public void PhysicalQuantitiesHaveCheckedIntegerConversions()
    {
        Assert.Equal(2000, Mass.FromKilograms(2).Grams);
        Assert.Equal(7_200, new Power(2).OverHours(1).Joules);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Mass(1) - new Mass(2));
        Assert.Throws<OverflowException>(() => Mass.FromKilograms(long.MaxValue));
        Assert.Throws<OverflowException>(() => new Power(long.MaxValue).OverHours(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Energy(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Power(-1));
    }
    [Fact] public void ClockAndSphereRejectInvalidRanges()
    {
        Assert.Equal(24, new SimInstant(23).AddHours(1).Hour);
        Assert.Throws<OverflowException>(() => new SimInstant(long.MaxValue).AddHours(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimInstant(0).AddHours(-1));
        _ = new SpherePosition(90_000_000, -180_000_000);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpherePosition(90_000_001, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpherePosition(0, 180_000_000));
    }
    [Fact] public void SplitMixHasStableReferenceVectorAndRestorableState()
    {
        var rng = new DeterministicRandom(0);
        Assert.Equal(0xE220A8397B1DCDAFUL, rng.NextUInt64());
        Assert.Equal(0x6E789E6AA1B965F4UL, rng.NextUInt64());
        var resumed = new DeterministicRandom(rng.State);
        Assert.Equal(rng.NextUInt64(), resumed.NextUInt64());
        Assert.Throws<ArgumentOutOfRangeException>(() => rng.NextInt(0));
    }
    [Fact] public void NamedStreamsAreIndependentOfCreationAndOtherDraws()
    {
        var first = new RandomStreams(42); var second = new RandomStreams(42);
        ulong firstIndustry = first.Get("industry").NextUInt64();
        second.Get("logistics").NextUInt64();
        Assert.Equal(firstIndustry, second.Get("industry").NextUInt64());
        Assert.Equal(first.Get("industry").NextUInt64(), second.Get("industry").NextUInt64());
        Assert.Equal(new[] { "industry", "logistics" }, second.Capture().Select(x => x.Name));
    }
    [Theory]
    [InlineData(1)] [InlineData(3)] [InlineData(17)] [InlineData(int.MaxValue)]
    public void BoundedRandomStaysWithinRange(int bound)
    {
        var rng = new DeterministicRandom(17);
        for (int i = 0; i < 10000; i++) Assert.InRange(rng.NextInt(bound), 0, bound - 1);
    }
}
