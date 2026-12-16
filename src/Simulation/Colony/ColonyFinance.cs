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
    ConstructionTopUp, ConstructionRefund, WorkingCapital, RegionalAid, Export
}

/// <summary>All transfers of one day between two accounts for one reason and good, summed (money in milli-credits, goods in grams).</summary>
public sealed class JournalLine
{
    public long From { get; set; }
    public long To { get; set; }
    public MoneySector FromSector { get; set; }
    public MoneySector ToSector { get; set; }
    public MoneyReason Reason { get; set; }
    public int Good { get; set; } = -1;
    public long Amount { get; set; }
    public long Grams { get; set; }
}

/// <summary>A closed day of the journal with the money each sector held at its end.</summary>
public sealed record JournalDay(long Day, JournalLine[] Lines, long[] SectorClosing);

/// <summary>Money of one reason exchanged with one other sector (for trade, per good).</summary>
public sealed record MoneyFlowView(MoneyReason Reason, MoneySector Counterpart, int Good, long Amount, long Grams);
/// <summary>One sector over a period: money at the start and end, received and paid, and where it came from and went to.</summary>
public sealed record SectorFinanceView(MoneySector Sector, long Opening, long Closing, long In, long Out,
    MoneyFlowView[] Incoming, MoneyFlowView[] Outgoing);
public sealed record FinancePeriodView(long FirstDay, long LastDay, SectorFinanceView[] Sectors);
/// <summary>The last closed day and the whole kept journal; null until a day has closed.</summary>
public sealed record FinanceView(FinancePeriodView? Yesterday, FinancePeriodView? Window);

public sealed partial class ColonyWorld
{
    public const int SectorCount = 6;
    private Dictionary<(long From, long To, MoneyReason Reason, int Good), JournalLine>? journalIndex;
    private FinanceView? financeView;
    /// <summary>A project being completed: it has already left the project list but still pays out its escrow.</summary>
    private Project? completing;

    /// <summary>Moves between an owner and its own construction escrow: the owner's money changes pockets, not hands.</summary>
    public static bool IsInternal(MoneyReason reason) =>
        reason is MoneyReason.ConstructionReserve or MoneyReason.ConstructionTopUp or MoneyReason.ConstructionRefund;

    /// <summary>Every payment goes through here: the ledger moves the money and the journal records why.</summary>
    internal void Pay(long from, long to, long amount, MoneyReason reason, int good = -1, long grams = 0)
    {
        State.Ledger.Transfer(from, to, amount);
        Record(from, to, amount, reason, good, grams);
    }

    /// <summary>Pays at most what the payer holds; returns the amount actually paid.</summary>
    private long PayUpTo(long from, long to, long amount, MoneyReason reason)
    {
        long paid = State.Ledger.TransferUpTo(from, to, amount);
        Record(from, to, paid, reason, -1, 0);
        return paid;
    }

    private void Record(long from, long to, long amount, MoneyReason reason, int good, long grams)
    {
        if (amount == 0) return;
        journalIndex ??= State.JournalToday.ToDictionary(l => (l.From, l.To, l.Reason, l.Good));
        var key = (from, to, reason, good);
        if (!journalIndex.TryGetValue(key, out var line))
        {
            line = new JournalLine { From = from, To = to, FromSector = SectorOf(from), ToSector = SectorOf(to), Reason = reason, Good = good };
            State.JournalToday.Add(line);
            journalIndex[key] = line;
        }
        line.Amount = checked(line.Amount + amount);
        line.Grams = checked(line.Grams + grams);
    }

    public MoneySector SectorOf(long account) => account switch
    {
        Ledger.Galaxy => MoneySector.Galaxy,
        Ledger.Treasury => MoneySector.Government,
        Ledger.Investors => MoneySector.PrivateCapital,
        _ when Ledger.Kind(account) == 2 => OwnerSector(ProjectOwner(Ledger.Entity(account))),
        _ when Ledger.Kind(account) == 1 => (State.Enterprises.FirstOrDefault(e => e.Id == Ledger.Entity(account)) ??
            throw new InvalidOperationException($"Unknown enterprise account {account}.")).Owner == Owner.State
            ? MoneySector.StateEnterprises : MoneySector.PrivateEnterprises,
        _ when Ledger.Kind(account) == 0 => MoneySector.Households,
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
        var expected = new Dictionary<long, long>(State.DayOpening);
        foreach (var l in State.JournalToday)
        {
            expected[l.From] = checked(expected.GetValueOrDefault(l.From) - l.Amount);
            expected[l.To] = checked(expected.GetValueOrDefault(l.To) + l.Amount);
        }
        foreach (var account in expected.Keys.Union(State.Ledger.Balances.Keys))
            if (expected.GetValueOrDefault(account) != State.Ledger.Balance(account))
                throw new InvalidOperationException($"Account {account}: money moved without a journal record.");
    }

    /// <summary>Closes the journal day at the end of the daily settlement; keeps the configured number of days.</summary>
    private void CloseJournalDay()
    {
        CheckJournal();
        State.Journal.Add(new JournalDay(State.Hour / HoursPerDay, State.JournalToday.ToArray(), SectorBalances()));
        State.JournalToday = [];
        journalIndex = null;
        while (State.Journal.Count > Config.Finance.JournalDays)
        {
            State.JournalBase = State.Journal[0].SectorClosing;
            State.Journal.RemoveAt(0);
        }
        State.DayOpening = new SortedDictionary<long, long>(State.Ledger.Balances);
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
        if (financeView is not null) return financeView;
        financeView = State.Journal.Count == 0 ? new FinanceView(null, null) : new FinanceView(Period(State.Journal.Count - 1), Period(0));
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
