using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Giving up a construction and pulling down an enterprise. Nothing is refunded by decree: unpaid work stays with the owner,
/// steel that survives is sold on the market at a falling price, and what is lost in the ruins is lost (docs/rules/colony-economy.md).
/// </summary>
public sealed partial class ColonyWorld
{
    private bool Expanding(Enterprise e) => State.Projects.Any(p => p.Kind == ProjectKind.Upgrade && !p.Cancelled && p.EnterpriseId == e.Id);

    /// <summary>Builders get their pay in step with the work done. Colonists are recruited and shipped from outside; the rest is done by the city's people.</summary>
    private void PayWork(Project p)
    {
        long earned = p.HoursLeft <= 0 ? p.WorkCost : (long)((Int128)p.WorkCost * (p.HoursTotal - p.HoursLeft) / p.HoursTotal);
        long pay = earned - p.WorkPaid, account = Ledger.ProjectAccount(p.Id);
        p.WorkPaid = earned;
        if (p.Kind == ProjectKind.City && !p.Cancelled) { Pay(account, Ledger.Galaxy, pay, MoneyReason.ColonyFounding); return; }
        var city = CityById(p.CityId)!;
        Pay(account, Ledger.CityAccount(city.Id), pay, MoneyReason.ConstructionWork);
        city.IncomeToday += pay;
        Attribute(city, IncomeSource.Labor, pay);
    }

    /// <summary>Player command: give up a state construction. Money not spent yet comes back at once, the steel is sold from the site.</summary>
    public CommandResult CancelProject(long id)
    {
        var p = State.Projects.FirstOrDefault(p => p.Id == id);
        if (p is null || p.Owner != Owner.State) return CommandResult.Fail("Отменить можно только государственную стройку.");
        if (p.Cancelled) return CommandResult.Fail("Стройка уже отменена.");
        if (p.Kind == ProjectKind.Demolition) return CommandResult.Fail("Снос уже не остановить: здание разбирают.");
        if (p.Order is { } order)
            foreach (var line in order.Pending) ReleaseSteel(line);
        int done = p.HoursTotal - p.HoursLeft;
        if (done > 0)
        {
            // Steel already built in comes out with the same losses as from a finished building.
            long builtIn = (long)((Int128)p.SteelDelivered * done / p.HoursTotal);
            Discard(steel, TakeSteel(p, builtIn * (1000 - Config.Demolition.SteelRecoveryPermille) / 1000));
        }
        long account = Ledger.ProjectAccount(p.Id), money = State.Ledger.Balance(account);
        p.Cancelled = true;
        p.HoursTotal = p.HoursLeft = done * Config.Demolition.HoursPermille / 1000;
        p.WorkCost = p.HoursLeft == 0 ? 0 : Math.Min(money, p.WorkPaid * Config.Demolition.CostPermille / 1000);
        p.WorkPaid = 0;
        long back = money - p.WorkCost;
        Pay(account, Ledger.Treasury, back, MoneyReason.ConstructionRefund);
        Log($"Стройка отменена: {p.Name}.");
        return new(true, $"Стройка отменена. В казну вернулось {back / ColonyConfig.MilliPerCredit:N0} кр" +
            (p.SteelDelivered + p.SteelInTransit > 0 ? ", сталь с площадки распродаётся." : "."));
    }

    /// <summary>An abandoned site waits for cargo already on the way, is taken apart, sells its steel and frees the land.</summary>
    private void ClearSite(Project p)
    {
        if (p.SteelInTransit > 0) return;
        if (p.HoursLeft > 0) { p.HoursLeft--; PayWork(p); return; }
        if (p.SaleEnds == 0)
        {
            p.SaleEnds = Hour + Config.Demolition.SaleDays * HoursPerDay;
            p.SalePrice = State.MarketPrice[steel];
        }
        long account = Ledger.ProjectAccount(p.Id);
        Pay(account, Ledger.Treasury, State.Ledger.Balance(account), MoneyReason.ConstructionRefund);
        if (p.SteelDelivered > 0 && Hour < p.SaleEnds) return;
        Discard(steel, TakeSteel(p, p.SteelDelivered));
        State.Projects.Remove(p);
        Log($"Площадка освобождена: {p.Name}.");
    }

    /// <summary>Player command: pull down a state enterprise. People leave at once, stock goes on sale, the building takes time and work.</summary>
    public CommandResult Demolish(long id)
    {
        var e = State.Enterprises.FirstOrDefault(e => e.Id == id);
        if (e is null || e.Owner != Owner.State) return CommandResult.Fail("Снести можно только государственное предприятие.");
        if (e.Closing) return CommandResult.Fail("Предприятие уже сносят.");
        if (Expanding(e)) return CommandResult.Fail("Сначала отмените расширение.");
        var type = types[e.Type];
        var (cost, _, hours) = Config.DemolitionOf(type, e.Level);
        var result = StartProject(ProjectKind.Demolition, type.Id, $"Снос: {type.Name}", e.Owner, e.Position, e.Position, e.Cell, Credits(cost), e.CityId, 0, hours, 0);
        if (!result.Ok) return result;
        State.Projects[^1].EnterpriseId = e.Id;
        SetEnterpriseActive(id, false);
        foreach (var site in State.Projects)
            if (site.Order is { } order)
                foreach (var line in order.Pending.Where(l => l.SellerId == e.Id)) ReleaseSteel(line);
        e.Closing = true;
        e.Status = EnterpriseStatus.Closing;
        // Materials bought for production are for sale now too.
        for (int g = 0; g < goodCount; g++) if (e.Price[g] == 0 && !IsService(g)) e.Price[g] = State.MarketPrice[g];
        Log($"Начат снос: {type.Name}.");
        return new(true, $"Начат снос: {type.Name}. Рабочие уволены, склад распродаётся.");
    }

    /// <summary>The building is down: the steel that survived joins the sale.</summary>
    private void Dismantle(Enterprise e)
    {
        long grams = Kg(Config.DemolitionOf(types[e.Type], e.Level).SteelKg);
        if (grams > 0) AddStock(e.Stock, e.Lots, steel, NewLot(steel, grams, e.Id, 1000, Value(grams, State.MarketPrice[steel])));
        State.Produced[steel] = checked(State.Produced[steel] + grams);
        e.Price[steel] = State.MarketPrice[steel];
        e.SaleEnds = Hour + Config.Demolition.SaleDays * HoursPerDay;
        Log($"Здание разобрано: {types[e.Type].Name}. Остатки распродаются.");
    }

    /// <summary>The land is free once everything is sold and nothing is on the way, or when the sale is over.</summary>
    private void FinishSale(Enterprise e)
    {
        if (e.InTransit.Any(v => v > 0) || (Hour < e.SaleEnds && e.Stock.Any(v => v > 0))) return;
        for (int g = 0; g < goodCount; g++) Discard(g, TakeStock(e.Stock, e.Lots, g, e.Stock[g]));
        long account = Ledger.EnterpriseAccount(e.Id), money = State.Ledger.Balance(account);
        Pay(account, Ledger.Treasury, money, MoneyReason.StateProfit);
        State.StateIncomeToday += money;
        State.Enterprises.Remove(e);
        Log($"Площадка освобождена: {types[e.Type].Name}.");
    }

    /// <summary>A seller who has to leave takes a little less every day, whatever the goods cost.</summary>
    private long MarkedDown(long price) => Math.Max(1, price - price * Config.Market.PriceStepPermille / 1000);

    private void MarkDown(Enterprise e)
    {
        for (int g = 0; g < goodCount; g++)
        {
            if (e.Price[g] > 0) e.Price[g] = MarkedDown(e.Price[g]);
            e.UnmetYesterday[g] = e.UnmetToday[g] = 0;
        }
    }

    private List<StockLot> TakeSteel(Project site, long grams)
    {
        var held = Goods();
        held[steel] = site.SteelDelivered;
        var lots = TakeStock(held, site.Lots, steel, grams);
        site.SteelDelivered = held[steel];
        return lots;
    }

    private void Discard(int good, List<StockLot> lots) => State.Consumed[good] = checked(State.Consumed[good] + lots.Sum(l => l.Grams));
}
