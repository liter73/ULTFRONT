using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Finance;

namespace Ultfront.Simulation.Economy;

/// <summary>Pure, deterministic batch planning. Intents are NOT transfers, reservations, delivery or revenue.</summary>
public static class LocalMarket
{
    public static IReadOnlyList<TradeIntent> Match(EconomyBook economy, IEnumerable<MarketOrder> orders,
        IEnumerable<StockEvidence> stock, long hour)
    {
        if (hour != economy.Hour) throw new ArgumentException("Evidence must describe the current economy hour.");
        var all = orders.ToArray();
        if (all.Select(x => x.Id).Distinct().Count() != all.Length) throw new ArgumentException("Duplicate order ID.");
        foreach (var o in all)
        {
            economy.GetOrganization(o.OwnerId);
            if (o.Id <= 0 || o.Quantity <= 0 || o.LimitPrice <= 0 || o.SubmittedHour < 0 || o.SubmittedHour > hour ||
                string.IsNullOrWhiteSpace(o.Location) || string.IsNullOrWhiteSpace(o.Item) || !Enum.IsDefined(o.Side))
                throw new ArgumentException("Invalid order.");
        }
        var available = Evidence(stock, hour);
        var funds = all.Select(o => o.OwnerId).Distinct().ToDictionary(id => id, economy.AvailableCash);
        var left = all.ToDictionary(o => o.Id, o => o.Quantity);
        var result = new List<TradeIntent>();
        foreach (var bid in all.Where(o => o.Side == OrderSide.Bid).OrderByDescending(o => o.LimitPrice)
                     .ThenBy(o => o.SubmittedHour).ThenBy(o => o.Id))
        {
            foreach (var ask in all.Where(o => o.Side == OrderSide.Ask && o.OwnerId != bid.OwnerId &&
                         o.Item == bid.Item && o.Location == bid.Location && o.LimitPrice <= bid.LimitPrice)
                         .OrderBy(o => o.LimitPrice).ThenBy(o => o.SubmittedHour).ThenBy(o => o.Id))
            {
                var price = (bid.SubmittedHour < ask.SubmittedHour ||
                    (bid.SubmittedHour == ask.SubmittedHour && bid.Id < ask.Id)) ? bid.LimitPrice : ask.LimitPrice;
                var key = (ask.OwnerId, ask.Location, ask.Item);
                var quantity = Math.Min(Math.Min(left[bid.Id], left[ask.Id]),
                    Math.Min(available.GetValueOrDefault(key), funds[bid.OwnerId] / price));
                if (quantity == 0) continue;
                var trade = new TradeIntent(bid.Id, ask.Id, bid.OwnerId, ask.OwnerId, bid.Location, bid.Item, quantity, price);
                funds[bid.OwnerId] = checked(funds[bid.OwnerId] - trade.Value);
                // Sale proceeds are deliberately NOT spendable before actual settlement.
                available[key] -= quantity;
                left[bid.Id] -= quantity;
                left[ask.Id] -= quantity;
                result.Add(trade);
            }
        }
        return Array.AsReadOnly(result.ToArray());
    }

    public static IReadOnlyList<MarketOrder> HouseholdDemand(EconomyBook economy, long householdId,
        string location, IEnumerable<BasketLine> basket, IEnumerable<StockEvidence> actualStock, long firstOrderId)
    {
        if (economy.GetOrganization(householdId).Kind != OrganizationKind.Household || firstOrderId <= 0 || string.IsNullOrWhiteSpace(location))
            throw new ArgumentException("Household, location and positive ID required.");
        var inventory = Evidence(actualStock, economy.Hour);
        var lines = basket.ToArray();
        if (lines.Select(l => l.Item).Distinct(StringComparer.Ordinal).Count() != lines.Length)
            throw new ArgumentException("Duplicate basket item.");
        var funds = economy.AvailableCash(householdId);
        var result = new List<MarketOrder>();
        foreach (var line in lines) // Explicit basket order is budget priority.
        {
            if (string.IsNullOrWhiteSpace(line.Item) || line.TargetQuantity < 0 || line.MaximumUnitPrice <= 0)
                throw new ArgumentException("Invalid basket line.");
            var need = Math.Max(0, checked(line.TargetQuantity - inventory.GetValueOrDefault((householdId, location, line.Item))));
            var quantity = Math.Min(need, funds / line.MaximumUnitPrice);
            if (quantity == 0) continue;
            var value = checked((long)checked((Int128)quantity * line.MaximumUnitPrice));
            result.Add(new(checked(firstOrderId + result.Count), householdId, location, line.Item,
                OrderSide.Bid, quantity, line.MaximumUnitPrice, economy.Hour));
            funds -= value;
        }
        return Array.AsReadOnly(result.ToArray());
    }

    private static Dictionary<(long, string, string), long> Evidence(IEnumerable<StockEvidence> evidence, long hour)
    {
        var result = new Dictionary<(long, string, string), long>();
        foreach (var e in evidence)
        {
            if (e.OwnerId <= 0 || e.Available < 0 || e.AsOfHour != hour || string.IsNullOrWhiteSpace(e.Item) ||
                string.IsNullOrWhiteSpace(e.Location) || !result.TryAdd((e.OwnerId, e.Location, e.Item), e.Available))
                throw new ArgumentException("Stock evidence must be current, nonnegative and unique by owner/location/item.");
        }
        return result;
    }

    /// <summary>Uses actual settled transactions only; each item's current price is quantity-weighted.
    /// Returns a cost pair at explicit micro-minor-unit precision: no fabricated missing prices or implicit base year.</summary>
    public static CpiResult Cpi(IEnumerable<BasketBaseline> baseline, IEnumerable<PriceObservation> settledTransactions)
    {
        var basket = baseline.ToArray();
        var observations = settledTransactions.ToArray();
        if (basket.Length == 0 || basket.Select(b => b.Item).Distinct().Count() != basket.Length ||
            basket.Any(b => string.IsNullOrWhiteSpace(b.Item) || b.Quantity <= 0 || b.UnitPrice <= 0) ||
            observations.Any(p => string.IsNullOrWhiteSpace(p.Item) || p.Quantity <= 0 || p.UnitPrice <= 0))
            throw new ArgumentException("Positive quantities/prices and unique baseline items required.");
        // Fixed micro-minor-unit precision for weighted current prices. The explicit baseline uses the same scale.
        Int128 current = 0, original = 0;
        foreach (var item in basket)
        {
            Int128 value = 0, quantity = 0;
            foreach (var p in observations.Where(p => p.Item == item.Item))
            {
                value = checked(value + checked((Int128)p.Quantity * p.UnitPrice));
                quantity = checked(quantity + p.Quantity);
            }
            if (quantity == 0) throw new ArgumentException($"No settled price for baseline item {item.Item}.");
            current = checked(current + checked(checked(value * item.Quantity) * 1_000_000) / quantity);
            original = checked(original + checked(checked((Int128)item.Quantity * item.UnitPrice) * 1_000_000));
        }
        return new(current, original);
    }
}

public static class FirmPolicy
{
    public static FirmDecision Decide(FirmFacts f)
    {
        if (new[] { f.Cash, f.DebtDue, f.WageCommitments, f.AvailableInputs, f.ReorderPoint, f.ReorderQuantity,
            f.InputPrice, f.InvestmentCost, f.ExpectedContractRevenue, f.ExpectedContractCosts, f.Assets, f.Liabilities,
            f.ServiceCommitments }.Any(x => x < 0))
            throw new ArgumentException("Negative firm fact.");
        var obligations = checked((Int128)f.DebtDue + f.WageCommitments + f.ServiceCommitments);
        if (f.Assets < f.Liabilities && f.ExpectedContractRevenue <= f.ExpectedContractCosts)
            return new(FirmAction.Close, 0, "Insolvent assets and no profitable contracted recovery.");
        if (f.Cash < obligations) return new(FirmAction.Restructure, 0, "Cash cannot cover due debt, committed wages and services.");
        var free = checked((long)((Int128)f.Cash - obligations));
        var surplus = checked((Int128)f.ExpectedContractRevenue - f.ExpectedContractCosts);
        if (f.IsEntrant)
            return surplus > 0 && f.InvestmentCost <= free
                ? new(FirmAction.Enter, f.InvestmentCost, "Funded entry with positive contracted margin.")
                : new(FirmAction.Continue, 0, "Entry funding or contracted margin absent.");
        var reorderCost = checked((Int128)f.ReorderQuantity * f.InputPrice);
        if (f.AvailableInputs < f.ReorderPoint && f.ReorderQuantity > 0 && f.InputPrice > 0 && reorderCost <= free)
            return new(FirmAction.Reorder, checked((long)reorderCost), "Stock below explicit reorder point; funded purchase.");
        if (!f.HasCapacity && f.InvestmentCost > 0 && f.InvestmentCost <= free && surplus >= f.InvestmentCost)
            return new(FirmAction.Invest, f.InvestmentCost, "Contracted margin covers funded capacity cost.");
        return new(FirmAction.Continue, 0, "No funded action necessary.");
    }
}
