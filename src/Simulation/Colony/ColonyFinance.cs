using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>Money sectors of the colony economy (see docs/rules/finance.md). Construction escrow belongs to its owner's sector.</summary>
public enum MoneySector { Households, StateEnterprises, PrivateEnterprises, Government, PrivateCapital, Galaxy }

/// <summary>Why money moved. Saves store the number: new reasons are appended at the end, never inserted.</summary>
public enum MoneyReason
{
    Endowment, ColonistSavings, Sale, Import, Haulage, Wages, IncomeTax, ProfitTax, StateProfit, OwnerIncome, CapitalIncome,
    PublicSpending, LeaderSalary, Subsidy, CapitalInjection, LandSale, ConstructionWork, ColonyFounding, ConstructionReserve,
    ConstructionTopUp, ConstructionRefund, WorkingCapital, RegionalAid, Export, UnemploymentBenefit, Emission,
    Rent, PublicSalary, SpecialGrant, Corruption, MigrantSavings, CapitalFlight, Medicine, VehiclePurchase
}

/// <summary>All transfers of one day between two accounts for one reason and good, summed (money in milli-credits, goods in grams).</summary>
public sealed record JournalLine
{
    public long From { get; init; }
    public long To { get; init; }
    public MoneySector FromSector { get; init; }
    public MoneySector ToSector { get; init; }
    public MoneyReason Reason { get; init; }
    public int Good { get; init; } = -1;
    public long Amount { get; init; }
    public long Grams { get; init; }
}

/// <summary>A closed day of the journal with the money each sector held at its end.</summary>
public sealed record JournalDay(long Day, JournalLine[] Lines, long[] SectorClosing);

/// <summary>Money of one reason exchanged with one other sector (for trade, per good).</summary>
public sealed record MoneyFlowView(MoneyReason Reason, MoneySector Counterpart, int Good, long Amount, long Grams);
/// <summary>One sector over a period: money at the start and end, received and paid, and where it came from and went to.</summary>
public sealed record SectorFinanceView(MoneySector Sector, long Opening, long Closing, long In, long Out,
    MoneyFlowView[] Incoming, MoneyFlowView[] Outgoing);
public sealed record FinancePeriodView(long FirstDay, long LastDay, SectorFinanceView[] Sectors);
/// <summary>Closed-period reports and the latest exact payments, which are available even during the first day.</summary>
public sealed record FinanceView(FinancePeriodView? Yesterday, FinancePeriodView? Window, CashHistoryView Payments);

public sealed partial class ColonyWorld
{
    public const int SectorCount = 6;
    private Dictionary<(long From, long To, MoneyReason Reason, int Good), int>? journalIndex;
    private FinanceView? financeView;
    /// <summary>A project being completed: it has already left the project list but still pays out its escrow.</summary>
    private Project? completing;

    /// <summary>Moves between an owner and its own construction escrow: the owner's money changes pockets, not hands.</summary>
    public static bool IsInternal(MoneyReason reason) =>
        reason is MoneyReason.ConstructionReserve or MoneyReason.ConstructionTopUp or MoneyReason.ConstructionRefund;

    /// <summary>Validates and prepares both journal entries before committing the transfer to the live ledger.</summary>
    internal void Pay(long from, long to, long amount, MoneyReason reason, int good = -1, long grams = 0)
    {
        if (amount < 0 || from == to) throw new ArgumentException("Payment needs a nonnegative amount and distinct accounts.");
        if (amount == 0) return;
        if (!ValidFlow(reason, good, grams)) throw new ArgumentException("Payment has an invalid reason or goods quantity.");

        var fromSector = SectorOf(from);
        var toSector = SectorOf(to);
        if (IsInternal(reason) && fromSector != toSector)
            throw new ArgumentException("An escrow transfer must stay inside its owner's sector.");

        journalIndex ??= State.JournalToday.Select((line, i) => (line, i))
            .ToDictionary(x => (x.line.From, x.line.To, x.line.Reason, x.line.Good), x => x.i);
        var key = (from, to, reason, good);
        bool exists = journalIndex.TryGetValue(key, out int index);
        var line = exists ? State.JournalToday[index] : new JournalLine
        { From = from, To = to, FromSector = fromSector, ToSector = toSector, Reason = reason, Good = good };
        if (line.FromSector != fromSector || line.ToSector != toSector)
            throw new InvalidOperationException("Account sector changed during the journal day.");
        var updated = line with { Amount = checked(line.Amount + amount), Grams = checked(line.Grams + grams) };

        var history = State.PaymentHistory!;
        long nextId = checked(history.NextId + 1);
        var payment = new CashPayment(history.NextId, Hour, State.OpenJournalDay, from, to, fromSector, toSector,
            reason, amount, good < 0 ? null : Config.Goods[good].Id, grams);
        CashPayment? evicted = history.Entries.Count >= Config.Finance.PaymentHistoryLimit ? history.Entries.Peek() : null;
        (long From, long To) checkpoint = evicted is null ? default : AfterPayment(history.Opening, evicted);

        State.Ledger.Transfer(from, to, amount);
        if (exists) State.JournalToday[index] = updated;
        else
        {
            journalIndex.Add(key, State.JournalToday.Count);
            State.JournalToday.Add(updated);
        }
        if (evicted is not null)
        {
            SetBalance(history.Opening, evicted.From, checkpoint.From);
            SetBalance(history.Opening, evicted.To, checkpoint.To);
            history.Entries.Dequeue();
        }
        history.Entries.Enqueue(payment);
        history.NextId = nextId;
    }

    /// <summary>Pays at most what the payer holds; returns the amount actually paid.</summary>
    private long PayUpTo(long from, long to, long amount, MoneyReason reason)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        long paid = from == Ledger.Galaxy ? amount : Math.Min(amount, State.Ledger.Balance(from));
        Pay(from, to, paid, reason);
        return paid;
    }

    public MoneySector SectorOf(long account) => account switch
    {
        Ledger.Galaxy => MoneySector.Galaxy,
        Ledger.Treasury => MoneySector.Government,
        Ledger.Investors => MoneySector.PrivateCapital,
        Ledger.Carrier when State.Fleet is not null => MoneySector.StateEnterprises,
        _ when Ledger.Kind(account) == 2 => OwnerSector(ProjectOwner(Ledger.Entity(account))),
        _ when Ledger.Kind(account) == 1 => (State.Enterprises.FirstOrDefault(e => e.Id == Ledger.Entity(account)) ??
            throw new InvalidOperationException($"Unknown enterprise account {account}.")).Owner == Owner.State
            ? MoneySector.StateEnterprises : MoneySector.PrivateEnterprises,
        _ when Ledger.Kind(account) == 0 && CityById(Ledger.Entity(account)) is not null => MoneySector.Households,
        _ => throw new InvalidOperationException($"Unknown account {account}.")
    };

    private static MoneySector OwnerSector(Owner owner) => owner == Owner.State ? MoneySector.Government : MoneySector.PrivateCapital;

    private Owner ProjectOwner(long id) =>
        (State.Projects.FirstOrDefault(p => p.Id == id) ?? (completing?.Id == id ? completing : null) ??
            throw new InvalidOperationException($"Unknown project {id}.")).Owner;

    private long[] SectorBalances()
    {
        var sums = new long[SectorCount];
        foreach (var (account, balance) in State.Ledger.Balances)
            if (balance != 0) sums[(int)SectorOf(account)] = checked(sums[(int)SectorOf(account)] + balance);
        return sums;
    }

    /// <summary>Every account holds exactly its money at the start of the day plus what today's journal brought in, minus what it paid.</summary>
    private void CheckJournal()
    {
        ValidateLines(State.JournalToday);
        var expected = ApplyAggregates(State.DayOpening, State.JournalToday);
        MatchBalances(expected, State.Ledger.Balances);
    }

    /// <summary>Closes the journal day at the end of the daily settlement; keeps the configured number of days.</summary>
    private void CloseJournalDay()
    {
        CheckJournal();
        State.Journal.Add(new JournalDay(State.OpenJournalDay, State.JournalToday.ToArray(), SectorBalances()));
        State.OpenJournalDay = checked(State.OpenJournalDay + 1);
        State.JournalToday = [];
        journalIndex = null;
        while (State.Journal.Count > Config.Finance.JournalDays)
        {
            State.JournalAccountBase = ApplyAggregates(State.JournalAccountBase!, State.Journal[0].Lines);
            State.JournalBase = State.Journal[0].SectorClosing;
            State.Journal.RemoveAt(0);
        }
        State.DayOpening = BalanceCheckpoint(State.Ledger.Balances);
        financeView = null;
    }

    /// <summary>Saves of version 3 had no journal: it starts from the money each account holds at load.</summary>
    private void MigrateFrom3()
    {
        State.JournalToday = [];
        State.Journal = [];
        State.JournalBase = SectorBalances();
        State.DayOpening = new SortedDictionary<long, long>(State.Ledger.Balances);
        State.SchemaVersion = 4;
        Log("Сохранение старой версии: журнал денег начинается с этого дня.");
    }

    /// <summary>Sector reports for the last closed day and for the whole kept journal.</summary>
    public FinanceView Finance()
    {
        if (financeView is not null && financeView.Payments.LastId == State.PaymentHistory!.NextId - 1) return financeView;
        var yesterday = financeView?.Yesterday;
        var window = financeView?.Window;
        if (financeView is null && State.Journal.Count > 0)
        {
            yesterday = Period(State.Journal.Count - 1);
            window = Period(0);
        }
        financeView = new FinanceView(yesterday, window, PaymentPicture());
        return financeView;
    }

    private FinancePeriodView Period(int first)
    {
        var days = State.Journal;
        long[] opening = first == 0 ? State.JournalBase : days[first - 1].SectorClosing, closing = days[^1].SectorClosing;
        var incoming = new Dictionary<(MoneyReason, MoneySector, int), (long Amount, long Grams)>[SectorCount];
        var outgoing = new Dictionary<(MoneyReason, MoneySector, int), (long Amount, long Grams)>[SectorCount];
        for (int s = 0; s < SectorCount; s++) { incoming[s] = new(); outgoing[s] = new(); }
        static void Add(Dictionary<(MoneyReason, MoneySector, int), (long Amount, long Grams)> into, (MoneyReason, MoneySector, int) key, JournalLine l)
        {
            var sum = into.GetValueOrDefault(key);
            into[key] = (checked(sum.Amount + l.Amount), checked(sum.Grams + l.Grams));
        }
        for (int d = first; d < days.Count; d++)
            foreach (var l in days[d].Lines)
            {
                if (IsInternal(l.Reason)) continue;
                Add(outgoing[(int)l.FromSector], (l.Reason, l.ToSector, l.Good), l);
                Add(incoming[(int)l.ToSector], (l.Reason, l.FromSector, l.Good), l);
            }
        static MoneyFlowView[] Flows(Dictionary<(MoneyReason, MoneySector, int), (long Amount, long Grams)> from) =>
            from.Select(f => new MoneyFlowView(f.Key.Item1, f.Key.Item2, f.Key.Item3, f.Value.Amount, f.Value.Grams))
                .OrderByDescending(f => f.Amount).ThenBy(f => f.Reason).ThenBy(f => f.Counterpart).ThenBy(f => f.Good).ToArray();
        var sectors = Enumerable.Range(0, SectorCount).Select(s => new SectorFinanceView((MoneySector)s, opening[s], closing[s],
            incoming[s].Values.Sum(v => v.Amount), outgoing[s].Values.Sum(v => v.Amount), Flows(incoming[s]), Flows(outgoing[s]))).ToArray();
        return new FinancePeriodView(days[first].Day, days[^1].Day, sectors);
    }
}
