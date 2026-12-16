using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Finance;

public enum AccountKind { Asset, Liability, Equity, Income, Expense }
public enum FinanceOperation { Posting, CashTransfer }
public enum FinanceCode
{
    Applied, AlreadyApplied, InvalidAccount, DuplicateAccount, InvalidTransaction,
    UnknownAccount, Unbalanced, InsufficientFunds, ConflictingTransaction, Overflow, InvalidState
}

public sealed record FinanceResult(FinanceCode Code, string Message = "")
{
    public bool Success => Code is FinanceCode.Applied or FinanceCode.AlreadyApplied;
}

/// <summary>Exactly one of Debit/Credit must be positive; amounts are integral smallest currency units.</summary>
public readonly record struct Posting(long AccountId, long Debit, long Credit);
public sealed record AccountDefinition(long Id, string Name, AccountKind Kind, bool IsCash = false);

/// <summary>Balance is normal-balance: debit for assets/expenses, credit otherwise. CashBalance is signed cash, not income.</summary>
public sealed record AccountSnapshot(long Id, string Name, AccountKind Kind, bool IsCash, long DebitTotal, long CreditTotal)
{
    public long SignedDebitBalance => checked(DebitTotal - CreditTotal);
    public long Balance => Kind is AccountKind.Asset or AccountKind.Expense
        ? SignedDebitBalance : checked(CreditTotal - DebitTotal);
    public long? CashBalance => IsCash ? SignedDebitBalance : null;
}

/// <summary>Book-generated instances contain read-only defensive copies of postings.</summary>
public sealed record JournalTransaction(
    long Sequence, long TransactionId, long Hour, string Reason, string? Reference,
    FinanceOperation Operation, IReadOnlyList<Posting> Postings);

/// <summary>Detached serializable state. Restore treats all state, including caller-supplied lists, as untrusted.</summary>
public sealed record FinanceState(
    int Version, long NextSequence, IReadOnlyList<AccountDefinition> Accounts,
    IReadOnlyList<JournalTransaction> Transactions);
public sealed record FinanceSnapshot(
    long NextSequence, IReadOnlyList<AccountSnapshot> Accounts,
    IReadOnlyList<JournalTransaction> Transactions);

/// <summary>Inclusive hour range; income = credits minus debits, expense = debits minus credits. Int128 avoids report aggregation overflow.</summary>
public sealed record FinanceReport(long FromHour, long ThroughHour, Int128 Income, Int128 Expense)
{
    public Int128 Profit => checked(Income - Expense);
}
