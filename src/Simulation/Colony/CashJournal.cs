using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Ultfront.Simulation.Finance;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Colony;

/// <summary>One committed cash transfer. Its two postings have the same amount, currency and opposite sides.</summary>
public sealed record CashPayment(long Id, long Hour, long Day, long From, long To,
    MoneySector FromSector, MoneySector ToSector, MoneyReason Reason, long Amount, string? GoodId, long Grams)
{
    [JsonIgnore] public Money Value => new(Amount, Ledger.CurrencyCode);
    [JsonIgnore] public Posting Debit => new(To, Amount, 0);
    [JsonIgnore] public Posting Credit => new(From, 0, Amount);
}

/// <summary>
/// Bounded exact audit trail. Opening contains the balances just before the oldest retained payment.
/// Earlier payments are folded into that checkpoint, while the daily journal keeps the report totals.
/// </summary>
public sealed class CashHistory
{
    public long StartHour { get; set; }
    public long NextId { get; set; } = 1;
    public SortedDictionary<long, long> Opening { get; set; } = new();
    public Queue<CashPayment> Entries { get; set; } = new();
}

public sealed record CashHistoryView(int RetainedCount, long FirstId, long LastId, CashPayment[][] BySector);

public sealed partial class ColonyWorld
{
    private bool ValidFlow(MoneyReason reason, int good, long grams) =>
        Enum.IsDefined(reason) && (reason is MoneyReason.Sale or MoneyReason.Import or MoneyReason.Export or MoneyReason.Haulage
            ? good >= 0 && good < goodCount && grams > 0
            : good == -1 && grams == 0);

    private static bool ValidAccountRole(long account, MoneySector sector)
    {
        if (!Ledger.IsAccountId(account)) return false;
        return account switch
        {
            Ledger.Galaxy => sector == MoneySector.Galaxy,
            Ledger.Treasury => sector == MoneySector.Government,
            Ledger.Investors => sector == MoneySector.PrivateCapital,
            Ledger.Carrier => sector == MoneySector.StateEnterprises,
            _ when Ledger.Kind(account) == 0 => sector == MoneySector.Households,
            _ when Ledger.Kind(account) == 1 => sector is MoneySector.StateEnterprises or MoneySector.PrivateEnterprises,
            _ when Ledger.Kind(account) == 2 => sector is MoneySector.Government or MoneySector.PrivateCapital,
            _ => false
        };
    }

    private static void RegisterRole(Dictionary<long, MoneySector> roles, long account, MoneySector sector)
    {
        if (!ValidAccountRole(account, sector) || (roles.TryGetValue(account, out var previous) && previous != sector))
            throw new InvalidOperationException($"Account {account} has an inconsistent journal sector.");
        roles[account] = sector;
    }

    private void ValidateLines(IEnumerable<JournalLine> lines, Dictionary<long, MoneySector>? roles = null)
    {
        var keys = new HashSet<(long, long, MoneyReason, int)>();
        foreach (var line in lines)
        {
            if (line is null || line.Amount <= 0 || line.From == line.To ||
                !ValidFlow(line.Reason, line.Good, line.Grams) ||
                !ValidAccountRole(line.From, line.FromSector) || !ValidAccountRole(line.To, line.ToSector) ||
                (IsInternal(line.Reason) && line.FromSector != line.ToSector) ||
                !keys.Add((line.From, line.To, line.Reason, line.Good)))
                throw new InvalidOperationException("Invalid or duplicate daily journal line.");
            if (roles is null) continue;
            RegisterRole(roles, line.From, line.FromSector);
            RegisterRole(roles, line.To, line.ToSector);
        }
    }

    private static SortedDictionary<long, long> BalanceCheckpoint(IEnumerable<KeyValuePair<long, long>> balances)
    {
        var result = new SortedDictionary<long, long>();
        foreach (var (account, balance) in balances)
            if (balance != 0) result.Add(account, balance);
        return result;
    }

    private static void CheckBalances(IEnumerable<KeyValuePair<long, long>> balances)
    {
        Int128 sum = 0;
        foreach (var (account, balance) in balances)
        {
            if (!Ledger.IsAccountId(account) || (account != Ledger.Galaxy && balance < 0))
                throw new InvalidOperationException($"Invalid balance for account {account}.");
            sum += balance;
        }
        if (sum != 0) throw new InvalidOperationException("Money balances do not sum to zero.");
    }

    private static void MatchBalances(IReadOnlyDictionary<long, long> expected, IReadOnlyDictionary<long, long> actual)
    {
        foreach (var (account, value) in expected)
            if (actual.GetValueOrDefault(account) != value)
                throw new InvalidOperationException($"Account {account}: journal does not reconcile with its balance.");
        foreach (var (account, value) in actual)
            if (expected.GetValueOrDefault(account) != value)
                throw new InvalidOperationException($"Account {account}: balance has no matching journal record.");
    }

    /// <summary>Daily lines are aggregates, so reconcile their net changes without inventing their posting order.</summary>
    private static SortedDictionary<long, long> ApplyAggregates(IReadOnlyDictionary<long, long> opening,
        IEnumerable<JournalLine> lines, bool reverse = false)
    {
        var sums = opening.ToDictionary(x => x.Key, x => (Int128)x.Value);
        foreach (var line in lines)
        {
            Int128 change = reverse ? -(Int128)line.Amount : line.Amount;
            sums[line.From] = sums.GetValueOrDefault(line.From) - change;
            sums[line.To] = sums.GetValueOrDefault(line.To) + change;
        }
        var result = new SortedDictionary<long, long>();
        foreach (var (account, value) in sums)
            if (value != 0) result.Add(account, checked((long)value));
        CheckBalances(result);
        return result;
    }

    private static void MatchSectors(IReadOnlyDictionary<long, long> balances,
        Dictionary<long, MoneySector> roles, long[] expected)
    {
        var sectors = new Int128[SectorCount];
        foreach (var (account, value) in balances)
        {
            if (value == 0) continue;
            if (!roles.TryGetValue(account, out var sector))
                throw new InvalidOperationException($"Account {account} has no known sector.");
            sectors[(int)sector] += value;
        }
        if (expected.Length != SectorCount || sectors.Where((value, i) => value != expected[i]).Any())
            throw new InvalidOperationException("Closed journal sector balance does not reconcile.");
    }

    private static (long From, long To) AfterPayment(IReadOnlyDictionary<long, long> balances, CashPayment payment)
    {
        long from = checked(balances.GetValueOrDefault(payment.From) - payment.Amount);
        long to = checked(balances.GetValueOrDefault(payment.To) + payment.Amount);
        if (payment.From != Ledger.Galaxy && from < 0)
            throw new InvalidOperationException($"Insufficient funds in payment {payment.Id}.");
        return (from, to);
    }

    private static void SetBalance(IDictionary<long, long> balances, long account, long amount)
    {
        if (amount == 0) balances.Remove(account);
        else balances[account] = amount;
    }

    /// <summary>Older saves retained daily totals only. Reconstruct their opening checkpoint from known balances.</summary>
    private void MigrateAccounting()
    {
        var opening = BalanceCheckpoint(State.DayOpening);
        for (int i = State.Journal.Count - 1; i >= 0; i--)
        {
            ValidateLines(State.Journal[i].Lines);
            opening = ApplyAggregates(opening, State.Journal[i].Lines, reverse: true);
        }
        State.OpenJournalDay = checked(Hour / HoursPerDay + 1);
        State.JournalAccountBase = opening;
        State.PaymentHistory = new CashHistory { StartHour = Hour, Opening = BalanceCheckpoint(State.Ledger.Balances) };
        State.CatalogVersion = Config.Catalog.Version;
    }

    /// <summary>Checks retained history from its opening checkpoints up to the live cash ledger.</summary>
    public void CheckAccountingHistory()
    {
        CheckBalances(State.Ledger.Balances);
        CheckBalances(State.DayOpening);
        if (State.OpenJournalDay != Hour / HoursPerDay + 1 ||
            State.Journal.Count > Config.Finance.JournalDays || State.JournalAccountBase is null ||
            State.PaymentHistory is null || State.CatalogVersion != Config.Catalog.Version)
            throw new InvalidOperationException("Missing or incompatible accounting checkpoints.");
        CheckJournal();

        var roles = new Dictionary<long, MoneySector>();
        foreach (var (account, value) in State.Ledger.Balances)
            if (value != 0) RegisterRole(roles, account, SectorOf(account));
        ValidateLines(State.JournalToday, roles);
        long firstDay = State.OpenJournalDay - State.Journal.Count;
        if (firstDay < 1) throw new InvalidOperationException("Invalid journal period.");
        for (int i = 0; i < State.Journal.Count; i++)
        {
            var day = State.Journal[i];
            if (day.Day != firstDay + i) throw new InvalidOperationException("Nonconsecutive journal days.");
            ValidateLines(day.Lines, roles);
        }

        var history = State.PaymentHistory;
        if (history.StartHour < 0 || history.StartHour > Hour || history.NextId < 1 ||
            history.Entries is null || history.Opening is null ||
            history.Entries.Count > Config.Finance.PaymentHistoryLimit || history.NextId <= history.Entries.Count)
            throw new InvalidOperationException("Invalid exact payment history.");
        var detailBalances = BalanceCheckpoint(history.Opening);
        CheckBalances(history.Opening);
        long id = history.NextId - history.Entries.Count;
        bool firstDayComplete = id == 1 && history.StartHour == 0 && history.Opening.Count == 0;
        long previousHour = history.StartHour, previousDay = 0;
        if (history.Entries.Count > 0 && history.Entries.Peek() is null)
            throw new InvalidOperationException("Missing payment.");
        long firstExactDay = history.Entries.Count == 0 ? long.MaxValue : history.Entries.Peek().Day;
        var exact = new Dictionary<(long Day, long From, long To, MoneyReason Reason, int Good), (Int128 Amount, Int128 Grams)>();
        foreach (var payment in history.Entries)
        {
            if (payment is null) throw new InvalidOperationException("Missing payment.");
            int good = payment.GoodId is null ? -1 : Config.GoodIndex(payment.GoodId);
            long firstPossibleDay = payment.Hour / HoursPerDay + (payment.Hour % HoursPerDay == 0 ? 0 : 1);
            if (payment.Id != id++ || payment.Hour < previousHour || payment.Hour > Hour ||
                payment.Day < Math.Max(1, firstPossibleDay) || payment.Day > payment.Hour / HoursPerDay + 1 ||
                payment.Day < previousDay || payment.Day > State.OpenJournalDay ||
                payment.From == payment.To || payment.Amount <= 0 || !ValidFlow(payment.Reason, good, payment.Grams) ||
                (IsInternal(payment.Reason) && payment.FromSector != payment.ToSector))
                throw new InvalidOperationException("Invalid exact payment record.");
            RegisterRole(roles, payment.From, payment.FromSector);
            RegisterRole(roles, payment.To, payment.ToSector);
            var (from, to) = AfterPayment(detailBalances, payment);
            SetBalance(detailBalances, payment.From, from);
            SetBalance(detailBalances, payment.To, to);
            previousHour = payment.Hour;
            previousDay = payment.Day;
            if (payment.Day < firstDay) continue; // An exact payment can outlive the aggregate retention window.
            var key = (payment.Day, payment.From, payment.To, payment.Reason, good);
            var sum = exact.GetValueOrDefault(key);
            exact[key] = (sum.Amount + payment.Amount, sum.Grams + payment.Grams);
        }
        MatchBalances(detailBalances, State.Ledger.Balances);
        void MatchDetails(long day, IEnumerable<JournalLine> lines)
        {
            if (day < firstExactDay) return;
            foreach (var line in lines)
            {
                exact.Remove((day, line.From, line.To, line.Reason, line.Good), out var sum);
                // Migration or eviction can leave only part of the first exact day. New games start with empty accounts.
                if (day == firstExactDay && !firstDayComplete ? sum.Amount > line.Amount || sum.Grams > line.Grams
                    : sum.Amount != line.Amount || sum.Grams != line.Grams)
                    throw new InvalidOperationException("Exact payments do not match their daily journal line.");
            }
        }
        foreach (var day in State.Journal) MatchDetails(day.Day, day.Lines);
        MatchDetails(State.OpenJournalDay, State.JournalToday);
        if (exact.Count != 0) throw new InvalidOperationException("Exact payment has no corresponding daily journal line.");

        CheckBalances(State.JournalAccountBase);
        var accounts = State.JournalAccountBase;
        MatchSectors(accounts, roles, State.JournalBase);
        foreach (var day in State.Journal)
        {
            accounts = ApplyAggregates(accounts, day.Lines);
            MatchSectors(accounts, roles, day.SectorClosing);
        }
        MatchBalances(accounts, State.DayOpening);
    }

    private CashHistoryView PaymentPicture()
    {
        const int shown = 6;
        var history = State.PaymentHistory!;
        var recent = Enumerable.Range(0, SectorCount).Select(_ => new Queue<CashPayment>(shown)).ToArray();
        void Add(CashPayment payment, MoneySector sector)
        {
            var entries = recent[(int)sector];
            if (entries.Count == shown) entries.Dequeue();
            entries.Enqueue(payment);
        }
        foreach (var payment in history.Entries)
        {
            Add(payment, payment.FromSector);
            if (payment.ToSector != payment.FromSector) Add(payment, payment.ToSector);
        }
        return new CashHistoryView(history.Entries.Count, history.NextId - history.Entries.Count,
            history.NextId - 1, recent.Select(entries => entries.Reverse().ToArray()).ToArray());
    }
}
