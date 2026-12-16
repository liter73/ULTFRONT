using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Economy;

/// <summary>Versioned fictional tuning, not an empirical price model. Prices/step are integral currency
/// minor units per item; inventory and demand are integral item quantities. All fields must be positive
/// except Version, which must equal OfferPricePolicy.CurrentVersion. Floor may equal Ceiling;
/// AdjustmentStep may exceed the price range. No defaults imply real-world calibration.</summary>
public sealed record OfferPricePolicySettings(int Version, long PeriodHours, long TargetInventory,
    long Floor, long Ceiling, long AdjustmentStep);

/// <summary>Actual facts for one seller/item/location over the immediately preceding completed policy
/// period: closing available (unreserved) stock, total quantity actually requested, and quantity actually
/// fulfilled. Requests are not inferred from stock, prices or planned trades. Fulfilled cannot exceed
/// requested. Closing stock is not opening supply: replenishment and fulfillment may both occur during
/// the period, so fulfilled need not be bounded by closing stock. All quantities are nonnegative.</summary>
public sealed record OfferPriceFacts(long AvailableStock, long RequestedQuantity, long FulfilledQuantity);

public enum OfferPriceReason
{
    ExcessStock,
    UnmetDemandBelowTarget,
    AtFloor,
    AtCeiling,
    AtTargetInventory,
    NoUnmetDemand
}

/// <summary>A proposed posted ask only; not a trade, reservation, price observation or settlement.</summary>
public sealed record OfferPriceDecision(long Ask, OfferPriceReason Reason);

/// <summary>Pure integer policy. The coordinator calls once per completed PeriodHours using facts
/// covering that whole preceding period. This function owns no clock, schedule, deduplication or stores;
/// repeated identical calls return identical decisions, not cumulative adjustments.</summary>
public static class OfferPricePolicy
{
    public const int CurrentVersion = 1;

    public static void Validate(OfferPricePolicySettings policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Version != CurrentVersion)
            throw new ArgumentException("Unsupported fictional offer-price policy version.", nameof(policy));
        if (policy.PeriodHours <= 0 || policy.TargetInventory <= 0 || policy.Floor <= 0 ||
            policy.Ceiling < policy.Floor || policy.AdjustmentStep <= 0)
            throw new ArgumentException("Positive period, target, floor and step, and ceiling >= floor required.", nameof(policy));
    }

    /// <summary>Validate first. Excess stock takes precedence over demand and lowers one step; below
    /// target, increase one step only when requested exceeds fulfilled. At target always hold; below
    /// target without unmet demand also hold, including empty stock without requests. Clamp to inclusive
    /// floor/ceiling. AtFloor/AtCeiling mean a triggered adjustment was entirely blocked by that bound;
    /// a partial step reaching a bound retains its demand/stock reason. No catch-up or proportional steps.</summary>
    public static OfferPriceDecision Decide(OfferPricePolicySettings policy, long currentAsk, OfferPriceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);
        Validate(policy);
        if (currentAsk < policy.Floor || currentAsk > policy.Ceiling)
            throw new ArgumentOutOfRangeException(nameof(currentAsk), "Current ask must lie within the positive policy bounds.");
        if (facts.AvailableStock < 0 || facts.RequestedQuantity < 0 || facts.FulfilledQuantity < 0 ||
            facts.FulfilledQuantity > facts.RequestedQuantity)
            throw new ArgumentException("Nonnegative actual quantities and fulfilled <= requested required.", nameof(facts));

        if (facts.AvailableStock > policy.TargetInventory)
        {
            if (currentAsk == policy.Floor) return new(currentAsk, OfferPriceReason.AtFloor);
            var candidate = checked((Int128)currentAsk - policy.AdjustmentStep);
            return new(candidate < policy.Floor ? policy.Floor : checked((long)candidate), OfferPriceReason.ExcessStock);
        }
        if (facts.AvailableStock == policy.TargetInventory)
            return new(currentAsk, OfferPriceReason.AtTargetInventory);
        if (facts.RequestedQuantity == facts.FulfilledQuantity)
            return new(currentAsk, OfferPriceReason.NoUnmetDemand);
        if (currentAsk == policy.Ceiling) return new(currentAsk, OfferPriceReason.AtCeiling);
        var raised = checked((Int128)currentAsk + policy.AdjustmentStep);
        return new(raised > policy.Ceiling ? policy.Ceiling : checked((long)raised), OfferPriceReason.UnmetDemandBelowTarget);
    }
}
