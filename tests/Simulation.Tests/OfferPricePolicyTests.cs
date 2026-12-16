using Ultfront.Simulation.Economy;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class OfferPricePolicyTests
{
    private static OfferPricePolicySettings Policy() => new(OfferPricePolicy.CurrentVersion, 24, 10, 1, 100, 5);

    [Fact]
    public void EmptyStockWithoutObservedDemandDoesNotInventScarcity()
    {
        Assert.Equal(new OfferPriceDecision(20, OfferPriceReason.NoUnmetDemand),
            OfferPricePolicy.Decide(Policy(), 20, new(0, 0, 0)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 20)]
    [InlineData(20, 3)]
    public void ExcessStockLowersAskEvenWithUnmetDemand(long requested, long fulfilled)
    {
        Assert.Equal(new OfferPriceDecision(15, OfferPriceReason.ExcessStock),
            OfferPricePolicy.Decide(Policy(), 20, new(11, requested, fulfilled)));
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(9, 20, 19)]
    public void OnlyObservedUnmetDemandBelowTargetRaisesAsk(long stock, long requested, long fulfilled)
    {
        Assert.Equal(new OfferPriceDecision(25, OfferPriceReason.UnmetDemandBelowTarget),
            OfferPricePolicy.Decide(Policy(), 20, new(stock, requested, fulfilled)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 0)]
    [InlineData(20, 20)]
    public void ExactTargetHoldsRegardlessOfDemand(long requested, long fulfilled)
    {
        Assert.Equal(new OfferPriceDecision(20, OfferPriceReason.AtTargetInventory),
            OfferPricePolicy.Decide(Policy(), 20, new(10, requested, fulfilled)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void FullyFulfilledDemandDoesNotRaiseAskEvenIfStockIsExhausted(long closingStock)
    {
        // Fulfilled can exceed closing stock: stock is measured after the completed period.
        Assert.Equal(new OfferPriceDecision(20, OfferPriceReason.NoUnmetDemand),
            OfferPricePolicy.Decide(Policy(), 20, new(closingStock, 30, 30)));
    }

    [Fact]
    public void StepsClampAndReasonsDistinguishPartialFromBlockedAdjustments()
    {
        var policy = Policy();
        Assert.Equal(new OfferPriceDecision(1, OfferPriceReason.ExcessStock),
            OfferPricePolicy.Decide(policy, 3, new(11, 0, 0)));
        Assert.Equal(new OfferPriceDecision(1, OfferPriceReason.AtFloor),
            OfferPricePolicy.Decide(policy, 1, new(11, 0, 0)));
        Assert.Equal(new OfferPriceDecision(100, OfferPriceReason.UnmetDemandBelowTarget),
            OfferPricePolicy.Decide(policy, 98, new(0, 1, 0)));
        Assert.Equal(new OfferPriceDecision(100, OfferPriceReason.AtCeiling),
            OfferPricePolicy.Decide(policy, 100, new(0, 1, 0)));
    }

    [Fact]
    public void EqualFloorAndCeilingAreValidAndAlwaysBoundTheAsk()
    {
        var policy = Policy() with { Floor = 7, Ceiling = 7 };
        Assert.Equal(new OfferPriceDecision(7, OfferPriceReason.AtFloor),
            OfferPricePolicy.Decide(policy, 7, new(11, 0, 0)));
        Assert.Equal(new OfferPriceDecision(7, OfferPriceReason.AtCeiling),
            OfferPricePolicy.Decide(policy, 7, new(0, 1, 0)));
    }

    [Fact]
    public void LongExtremePricesStepsAndFactsSaturateWithoutOverflow()
    {
        var policy = new OfferPricePolicySettings(1, long.MaxValue, 1, 1, long.MaxValue, long.MaxValue);
        Assert.Equal(new OfferPriceDecision(long.MaxValue, OfferPriceReason.UnmetDemandBelowTarget),
            OfferPricePolicy.Decide(policy, long.MaxValue - 1, new(0, long.MaxValue, 0)));
        Assert.Equal(new OfferPriceDecision(1, OfferPriceReason.ExcessStock),
            OfferPricePolicy.Decide(policy, long.MaxValue, new(long.MaxValue, long.MaxValue, long.MaxValue)));
        Assert.Equal(new OfferPriceDecision(1, OfferPriceReason.ExcessStock),
            OfferPricePolicy.Decide(policy, 2, new(long.MaxValue, 0, 0)));
        Assert.Equal(new OfferPriceDecision(2, OfferPriceReason.NoUnmetDemand),
            OfferPricePolicy.Decide(policy, 2, new(0, long.MaxValue, long.MaxValue)));
        Assert.Equal(new OfferPriceDecision(2, OfferPriceReason.AtTargetInventory),
            OfferPricePolicy.Decide(policy with { TargetInventory = long.MaxValue }, 2,
                new(long.MaxValue, long.MaxValue, 0)));
    }

    [Fact]
    public void InvalidPolicyIsRejectedBeforeMakingAnyDecision()
    {
        var valid = Policy();
        OfferPricePolicySettings[] invalid = [
            valid with { Version = 0 }, valid with { Version = 2 },
            valid with { PeriodHours = 0 }, valid with { PeriodHours = -1 },
            valid with { TargetInventory = 0 }, valid with { TargetInventory = -1 },
            valid with { Floor = 0 }, valid with { Floor = -1 },
            valid with { Ceiling = -1 }, valid with { Floor = 101 },
            valid with { AdjustmentStep = 0 }, valid with { AdjustmentStep = -1 }
        ];
        foreach (var policy in invalid)
            Assert.Throws<ArgumentException>(() => OfferPricePolicy.Decide(policy, 20, new(10, 0, 0)));
    }

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(long.MaxValue)]
    public void OutOfBoundsCurrentAskIsRejected(long ask)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OfferPricePolicy.Decide(Policy(), ask, new(0, 0, 0)));
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, -1)]
    [InlineData(0, 0, 1)]
    [InlineData(10, 1, 2)]
    [InlineData(long.MinValue, long.MaxValue, 0)]
    public void NegativeAndImpossibleFactsAreRejected(long stock, long requested, long fulfilled)
    {
        Assert.Throws<ArgumentException>(() =>
            OfferPricePolicy.Decide(Policy(), 20, new(stock, requested, fulfilled)));
    }

    [Fact]
    public void NullInputsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => OfferPricePolicy.Decide(null!, 20, new(0, 0, 0)));
        Assert.Throws<ArgumentNullException>(() => OfferPricePolicy.Decide(Policy(), 20, null!));
    }

    [Fact]
    public void IdenticalInputsAreDeterministicAndRemainUnchanged()
    {
        var policy = Policy();
        var facts = new OfferPriceFacts(2, 20, 3);
        var expected = new OfferPriceDecision(25, OfferPriceReason.UnmetDemandBelowTarget);
        for (var i = 0; i < 100; i++)
            Assert.Equal(expected, OfferPricePolicy.Decide(policy, 20, facts));
        Assert.Equal(new OfferPricePolicySettings(1, 24, 10, 1, 100, 5), policy);
        Assert.Equal(new OfferPriceFacts(2, 20, 3), facts);
    }
}
