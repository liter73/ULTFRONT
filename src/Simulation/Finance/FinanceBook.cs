using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Finance;

/// <summary>
/// Deterministic, single-writer double-entry book. No accounts, balances, or money exist implicitly.
/// A rejected command does not reserve its transaction ID or change any book state.
/// </summary>
public sealed class FinanceBook
{
    private readonly SortedDictionary<long, AccountSnapshot> _accounts = new();
    private readonly List<JournalTransaction> _journal = new();
    private readonly Dictionary<long, JournalTransaction> _transactions = new();
    private long _nextSequence = 1;

    public FinanceResult CreateAccount(long id, string name, AccountKind kind) => CreateAccount(id, name, kind, false);

    /// <summary>Designated cash accounts must be assets and may never have a negative signed balance.</summary>
    public FinanceResult CreateAccount(long id, string name, AccountKind kind, bool isCash)
    {
        if (id <= 0 || string.IsNullOrWhiteSpace(name) || !Enum.IsDefined(kind) || (isCash && kind != AccountKind.Asset))
            return new(FinanceCode.InvalidAccount, "Positive ID, nonempty name, valid kind and asset-only cash role required.");
        if (_accounts.ContainsKey(id)) return new(FinanceCode.DuplicateAccount, "Account ID already exists.");
        _accounts.Add(id, new(id, name, kind, isCash, 0, 0));
        return new(FinanceCode.Applied);
    }

    public FinanceResult Post(long transactionId, long hour, string reason, IReadOnlyList<Posting> postings) =>
        Post(transactionId, hour, reason, postings, null);

    public FinanceResult Post(long transactionId, long hour, string reason, IReadOnlyList<Posting> postings, string? reference) =>
        Apply(transactionId, hour, reason, postings, reference, FinanceOperation.Posting);

    public FinanceResult Transfer(long transactionId, long hour, long from, long to, long amount, string reason) =>
        Transfer(transactionId, hour, from, to, amount, reason, null);

    /// <summary>A cash movement only: debit destination and credit source. Cannot issue a loan or create money.</summary>
    public FinanceResult Transfer(long transactionId, long hour, long from, long to, long amount, string reason, string? reference)
    {
        if (amount <= 0 || from == to)
            return new(FinanceCode.InvalidTransaction, "Positive amount and distinct cash accounts required.");
        return Apply(transactionId, hour, reason,
            new[] { new Posting(to, amount, 0), new Posting(from, 0, amount) }, reference, FinanceOperation.CashTransfer);
    }

    private FinanceResult Apply(long id, long hour, string reason, IReadOnlyList<Posting> postings,
        string? reference, FinanceOperation operation)
    {
        if (id <= 0 || hour < 0 || string.IsNullOrWhiteSpace(reason) || postings is null || postings.Count < 2)
            return new(FinanceCode.InvalidTransaction, "Positive ID, nonnegative hour, reason, and at least two postings required.");

        // Snapshot input before validating or retaining it. Posting order is part of the idempotency payload.
        var lines = postings.ToArray();
        if (_transactions.TryGetValue(id, out var previous))
            return previous.Hour == hour && previous.Reason == reason && previous.Reference == reference &&
                   previous.Operation == operation && previous.Postings.SequenceEqual(lines)
                ? new(FinanceCode.AlreadyApplied)
                : new(FinanceCode.ConflictingTransaction, "Transaction ID was committed with a different payload.");

        if (operation == FinanceOperation.CashTransfer &&
            (lines.Length != 2 || lines[0].Debit <= 0 || lines[0].Credit != 0 ||
             lines[1].Credit != lines[0].Debit || lines[1].Debit != 0 || lines[0].AccountId == lines[1].AccountId))
            return new(FinanceCode.InvalidTransaction, "Invalid cash transfer shape.");

        Int128 debits = 0, credits = 0;
        var deltas = new Dictionary<long, (Int128 Debit, Int128 Credit)>();
        foreach (var line in lines)
        {
            if (line.Debit < 0 || line.Credit < 0 || (line.Debit == 0) == (line.Credit == 0))
                return new(FinanceCode.InvalidTransaction, "Each posting must have exactly one positive debit or credit.");
            if (!_accounts.TryGetValue(line.AccountId, out var account))
                return new(FinanceCode.UnknownAccount, "Posting references an unknown account.");
            if (operation == FinanceOperation.CashTransfer && !account.IsCash)
                return new(FinanceCode.InvalidAccount, "Transfers require explicitly designated cash accounts.");
            debits = checked(debits + line.Debit);
            credits = checked(credits + line.Credit);
            var delta = deltas.GetValueOrDefault(line.AccountId);
            deltas[line.AccountId] = (checked(delta.Debit + line.Debit), checked(delta.Credit + line.Credit));
        }
        if (debits != credits) return new(FinanceCode.Unbalanced, "Total debits must equal total credits.");

        var updated = new Dictionary<long, AccountSnapshot>();
        long nextSequence;
        try
        {
            nextSequence = checked(_nextSequence + 1);
            foreach (var (accountId, delta) in deltas)
            {
                var old = _accounts[accountId];
                var debit = checked((long)((Int128)old.DebitTotal + delta.Debit));
                var credit = checked((long)((Int128)old.CreditTotal + delta.Credit));
                var account = old with { DebitTotal = debit, CreditTotal = credit };
                if (account.IsCash && account.SignedDebitBalance < 0)
                    return new(FinanceCode.InsufficientFunds, "Cash account would become negative.");
                updated.Add(accountId, account);
            }
        }
        catch (OverflowException)
        {
            return new(FinanceCode.Overflow, "Account turnover or sequence exceeds Int64 capacity.");
        }

        var transaction = new JournalTransaction(_nextSequence, id, hour, reason, reference, operation, Array.AsReadOnly(lines));
        // All domain validation and arithmetic finished before the first mutation.
        foreach (var (accountId, account) in updated) _accounts[accountId] = account;
        _journal.Add(transaction);
        _transactions.Add(id, transaction);
        _nextSequence = nextSequence;
        return new(FinanceCode.Applied);
    }

    public AccountSnapshot GetAccount(long id) => _accounts.TryGetValue(id, out var account)
        ? account : throw new KeyNotFoundException($"Unknown account {id}.");

    public FinanceSnapshot Snapshot() => new(_nextSequence,
        Array.AsReadOnly(_accounts.Values.ToArray()), Array.AsReadOnly(_journal.ToArray()));

    public FinanceState ExportState() => new(1, _nextSequence,
        Array.AsReadOnly(_accounts.Values.Select(a => new AccountDefinition(a.Id, a.Name, a.Kind, a.IsCash)).ToArray()),
        Array.AsReadOnly(_journal.ToArray()));

    /// <summary>Replays the journal, verifying role constraints, IDs, payloads, sequence and arithmetic. Invalid state throws ArgumentException.</summary>
    public static FinanceBook Restore(FinanceState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Version != 1 || state.Accounts is null || state.Transactions is null || state.NextSequence < 1)
            throw new ArgumentException("Unsupported or incomplete finance state.", nameof(state));
        var book = new FinanceBook();
        foreach (var definition in state.Accounts)
        {
            if (definition is null || !book.CreateAccount(definition.Id, definition.Name, definition.Kind, definition.IsCash).Success)
                throw new ArgumentException("Invalid or duplicate account definition.", nameof(state));
        }
        foreach (var transaction in state.Transactions)
        {
            if (transaction is null || transaction.Sequence != book._nextSequence || !Enum.IsDefined(transaction.Operation))
                throw new ArgumentException("Invalid journal sequence or operation.", nameof(state));
            var result = book.Apply(transaction.TransactionId, transaction.Hour, transaction.Reason,
                transaction.Postings, transaction.Reference, transaction.Operation);
            if (result.Code != FinanceCode.Applied)
                throw new ArgumentException($"Invalid journal transaction: {result.Code}.", nameof(state));
        }
        if (state.NextSequence != book._nextSequence)
            throw new ArgumentException("NextSequence disagrees with the journal.", nameof(state));
        return book;
    }

    /// <summary>Checks complete replay consistency, trial balance, cash roles, dedupe payloads and counters without mutation.</summary>
    public FinanceResult ValidateInvariants()
    {
        try
        {
            var replayed = Restore(ExportState());
            if (_nextSequence != replayed._nextSequence || _transactions.Count != _journal.Count ||
                !_accounts.Values.SequenceEqual(replayed._accounts.Values))
                return new(FinanceCode.InvalidState, "Stored balances, dedupe index or counters differ from replay.");
            Int128 debit = 0, credit = 0;
            foreach (var account in _accounts.Values)
            {
                debit = checked(debit + account.DebitTotal);
                credit = checked(credit + account.CreditTotal);
            }
            if (debit != credit) return new(FinanceCode.InvalidState, "Trial balance does not balance.");
            foreach (var transaction in _journal)
                if (!_transactions.TryGetValue(transaction.TransactionId, out var indexed) || indexed != transaction)
                    return new(FinanceCode.InvalidState, "Dedupe index differs from journal.");
            return new(FinanceCode.Applied);
        }
        catch (ArgumentException ex) { return new(FinanceCode.InvalidState, ex.Message); }
        catch (OverflowException ex) { return new(FinanceCode.InvalidState, ex.Message); }
    }

    /// <summary>Accrual-basis income/expense report, not cash flow. Hours need not be posted in chronological order.</summary>
    public FinanceReport GetReport(long fromHour = 0, long throughHour = long.MaxValue)
    {
        if (fromHour < 0 || throughHour < fromHour) throw new ArgumentOutOfRangeException(nameof(fromHour));
        Int128 income = 0, expense = 0;
        foreach (var transaction in _journal)
        {
            if (transaction.Hour < fromHour || transaction.Hour > throughHour) continue;
            foreach (var line in transaction.Postings)
            {
                var kind = _accounts[line.AccountId].Kind;
                if (kind == AccountKind.Income) income = checked(income + line.Credit - line.Debit);
                if (kind == AccountKind.Expense) expense = checked(expense + line.Debit - line.Credit);
            }
        }
        return new(fromHour, throughHour, income, expense);
    }
}
