using System.Text.Json;
using Ultfront.Simulation.Finance;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class FinanceTests
{
    private static FinanceBook NewBook(long opening = 100)
    {
        var book = new FinanceBook();
        Assert.True(book.CreateAccount(1, "Cash A", AccountKind.Asset, true).Success);
        Assert.True(book.CreateAccount(2, "Cash B", AccountKind.Asset, true).Success);
        Assert.True(book.CreateAccount(3, "Capital", AccountKind.Equity).Success);
        Assert.True(book.CreateAccount(4, "Receivable", AccountKind.Asset).Success);
        Assert.True(book.CreateAccount(5, "Loan payable", AccountKind.Liability).Success);
        Assert.True(book.CreateAccount(6, "Revenue", AccountKind.Income).Success);
        Assert.True(book.CreateAccount(7, "Interest expense", AccountKind.Expense).Success);
        if (opening > 0)
            Assert.True(book.Post(1, 0, "Explicit opening capital", [new(1, opening, 0), new(3, 0, opening)], "capital-1").Success);
        return book;
    }

    [Fact]
    public void EmptyBookHasNoImplicitMoneyOrAccounts()
    {
        var book = new FinanceBook();
        Assert.Empty(book.Snapshot().Accounts);
        Assert.Empty(book.Snapshot().Transactions);
        Assert.Equal(1, book.Snapshot().NextSequence);
        Assert.Equal(FinanceCode.InvalidAccount, book.CreateAccount(0, "Bad", AccountKind.Asset).Code);
        Assert.Equal(FinanceCode.InvalidAccount, book.CreateAccount(1, "Bad cash", AccountKind.Liability, true).Code);
        Assert.True(book.ValidateInvariants().Success);
    }

    [Fact]
    public void OpeningCapitalAndTransferUseDebitDestinationCreditSource()
    {
        var book = NewBook();
        Assert.Equal(100, book.GetAccount(3).Balance);
        Assert.Equal(-100, book.GetAccount(3).SignedDebitBalance);
        Assert.Equal(FinanceCode.Applied, book.Transfer(2, 1, 1, 2, 35, "Payment").Code);
        Assert.Equal(65, book.GetAccount(1).CashBalance);
        Assert.Equal(35, book.GetAccount(2).CashBalance);
        Assert.Equal(new Posting(2, 35, 0), book.Snapshot().Transactions[1].Postings[0]);
        Assert.Equal(new Posting(1, 0, 35), book.Snapshot().Transactions[1].Postings[1]);
        Assert.True(book.ValidateInvariants().Success);
    }

    [Fact]
    public void OverdraftAndNonCashTransferRejectAtomicallyAndDoNotConsumeId()
    {
        var book = NewBook();
        var before = JsonSerializer.Serialize(book.ExportState());
        Assert.Equal(FinanceCode.InsufficientFunds, book.Transfer(2, 1, 1, 2, 101, "Too much").Code);
        Assert.Equal(FinanceCode.InvalidAccount, book.Transfer(2, 1, 1, 4, 1, "Not cash").Code);
        Assert.Equal(FinanceCode.InvalidTransaction, book.Transfer(2, 1, 1, 1, 1, "Self").Code);
        Assert.Equal(before, JsonSerializer.Serialize(book.ExportState()));
        Assert.True(book.Transfer(2, 1, 1, 2, 100, "All cash").Success);
        Assert.Equal(FinanceCode.AlreadyApplied, book.Transfer(2, 1, 1, 2, 100, "All cash").Code);
    }

    [Fact]
    public void PostingCannotBypassCashConstraint()
    {
        var book = NewBook();
        Assert.Equal(FinanceCode.InsufficientFunds,
            book.Post(2, 1, "Overdraw using journal", [new(7, 101, 0), new(1, 0, 101)]).Code);
        Assert.Equal(100, book.GetAccount(1).CashBalance);
        Assert.Single(book.Snapshot().Transactions);
    }

    [Fact]
    public void InvalidLinesUnbalancedAndUnknownAccountsAreAtomic()
    {
        var book = NewBook();
        var before = JsonSerializer.Serialize(book.ExportState());
        Assert.Equal(FinanceCode.Unbalanced, book.Post(2, 1, "Bad", [new(1, 1, 0), new(3, 0, 2)]).Code);
        Assert.Equal(FinanceCode.InvalidTransaction, book.Post(2, 1, "Bad", [new(1, 1, 1), new(3, 0, 1)]).Code);
        Assert.Equal(FinanceCode.InvalidTransaction, book.Post(2, 1, "Bad", [new(1, -1, 0), new(3, 0, 1)]).Code);
        Assert.Equal(FinanceCode.InvalidTransaction, book.Post(2, 1, "Bad", [new(1, 0, 0), new(3, 0, 1)]).Code);
        Assert.Equal(FinanceCode.UnknownAccount, book.Post(2, 1, "Bad", [new(99, 1, 0), new(3, 0, 1)]).Code);
        Assert.Equal(before, JsonSerializer.Serialize(book.ExportState()));
    }

    [Fact]
    public void DedupeIncludesOperationHourReasonReferenceAndPostingOrder()
    {
        var book = NewBook();
        var lines = new Posting[] { new(2, 20, 0), new(1, 0, 20) };
        Assert.True(book.Post(2, 1, "Invoice", lines, "ref-1").Success);
        Assert.Equal(FinanceCode.AlreadyApplied, book.Post(2, 1, "Invoice", lines, "ref-1").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, book.Post(2, 2, "Invoice", lines, "ref-1").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, book.Post(2, 1, "Different", lines, "ref-1").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, book.Post(2, 1, "Invoice", lines, "ref-2").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, book.Post(2, 1, "Invoice", lines.Reverse().ToArray(), "ref-1").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, book.Transfer(2, 1, 1, 2, 20, "Invoice", "ref-1").Code);
        Assert.Equal(2, book.Snapshot().Transactions.Count);
    }

    [Fact]
    public void AccrualLoansAndRepaymentsAreBalancedAndReportProfitNotCash()
    {
        var book = NewBook();
        Assert.True(book.Post(2, 1, "Accrue sale", [new(4, 40, 0), new(6, 0, 40)], "sale-1").Success);
        Assert.True(book.Post(3, 2, "Collect receivable", [new(1, 40, 0), new(4, 0, 40)]).Success);
        Assert.True(book.Post(4, 2, "Borrow principal", [new(1, 80, 0), new(5, 0, 80)], "loan-1").Success);
        Assert.True(book.Post(5, 3, "Repay principal and interest", [new(5, 20, 0), new(7, 5, 0), new(1, 0, 25)], "loan-1").Success);
        Assert.Equal(195, book.GetAccount(1).CashBalance);
        Assert.Equal(60, book.GetAccount(5).Balance);
        Assert.Equal(0, book.GetAccount(4).Balance);
        Assert.Equal((Int128)40, book.GetReport().Income);
        Assert.Equal((Int128)5, book.GetReport().Expense);
        Assert.Equal((Int128)35, book.GetReport().Profit);
        Assert.Equal((Int128)40, book.GetReport(1, 1).Profit);
        Assert.Equal((Int128)(-5), book.GetReport(3, 3).Profit);
        Assert.True(book.ValidateInvariants().Success);
    }

    [Fact]
    public void BankIssuanceCreatesReceivableAndDepositLiabilityNotAFreeCashTransfer()
    {
        var bank = new FinanceBook();
        bank.CreateAccount(1, "Loan asset", AccountKind.Asset);
        bank.CreateAccount(2, "Customer deposit owed", AccountKind.Liability);
        Assert.True(bank.Post(1, 0, "Issue loan deposit", [new(1, 500, 0), new(2, 0, 500)], "loan-1").Success);
        Assert.Equal(500, bank.GetAccount(1).Balance);
        Assert.Equal(500, bank.GetAccount(2).Balance);
        Assert.Equal(FinanceCode.InvalidAccount, bank.Transfer(2, 0, 1, 2, 10, "Not cash").Code);
        Assert.Equal((Int128)0, bank.GetReport().Profit);
    }

    [Fact]
    public void OverflowRollsBackAllAccountsAndDoesNotConsumeTransactionId()
    {
        var book = NewBook(long.MaxValue);
        var before = JsonSerializer.Serialize(book.ExportState());
        Assert.Equal(FinanceCode.Overflow, book.Post(2, 1, "Overflow", [new(2, 1, 0), new(3, 0, 1)]).Code);
        Assert.Equal(before, JsonSerializer.Serialize(book.ExportState()));
        Assert.True(book.Transfer(2, 1, 1, 2, 1, "Retry valid").Success);
    }

    [Fact]
    public void Int128TransactionSumsDoNotWrapAtLongMax()
    {
        var book = NewBook(0);
        Assert.True(book.Post(1, 0, "Large balanced batch",
            [new(1, long.MaxValue, 0), new(2, long.MaxValue, 0), new(3, 0, long.MaxValue), new(5, 0, long.MaxValue)]).Success);
        Assert.True(book.ValidateInvariants().Success);
    }

    [Fact]
    public void SnapshotAndPostedInputAreDetachedAndReadOnly()
    {
        var book = NewBook();
        var old = book.Snapshot();
        var lines = new Posting[] { new(2, 10, 0), new(1, 0, 10) };
        book.Post(2, 1, "Input ownership", lines);
        lines[0] = new(2, 999, 0);
        Assert.Single(old.Transactions);
        Assert.Equal(100, old.Accounts.Single(a => a.Id == 1).CashBalance);
        Assert.Equal(10, book.Snapshot().Transactions[1].Postings[0].Debit);
        var mutableView = Assert.IsAssignableFrom<IList<Posting>>(book.Snapshot().Transactions[1].Postings);
        Assert.Throws<NotSupportedException>(() => mutableView[0] = new(2, 999, 0));
    }

    [Fact]
    public void JsonRestorePreservesCountersPayloadDedupeAndContinuation()
    {
        var book = NewBook();
        book.Transfer(71, 10, 1, 2, 10, "Payment", "invoice-9");
        var json = JsonSerializer.Serialize(book.ExportState());
        var restored = FinanceBook.Restore(JsonSerializer.Deserialize<FinanceState>(json)!);
        Assert.Equal(json, JsonSerializer.Serialize(restored.ExportState()));
        Assert.Equal(FinanceCode.AlreadyApplied, restored.Transfer(71, 10, 1, 2, 10, "Payment", "invoice-9").Code);
        Assert.Equal(FinanceCode.ConflictingTransaction, restored.Transfer(71, 10, 1, 2, 10, "Changed", "invoice-9").Code);
        Assert.True(book.Transfer(99, 11, 2, 1, 5, "Refund").Success);
        Assert.True(restored.Transfer(99, 11, 2, 1, 5, "Refund").Success);
        Assert.Equal(JsonSerializer.Serialize(book.ExportState()), JsonSerializer.Serialize(restored.ExportState()));
        Assert.True(restored.ValidateInvariants().Success);
    }

    [Fact]
    public void RestoreRejectsTamperedSequenceDuplicateIdsOverdraftAndCashRole()
    {
        var state = NewBook().ExportState();
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with { NextSequence = 99 }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with { Version = 99 }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with { Accounts = [state.Accounts[0], state.Accounts[0]] }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with
        { Transactions = [state.Transactions[0] with { Sequence = 2 }] }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with
        { NextSequence = 3, Transactions = [state.Transactions[0], state.Transactions[0] with { Sequence = 2 }] }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with
        { Transactions = [state.Transactions[0] with { Postings = [new(3, 100, 0), new(1, 0, 100)] }] }));
        Assert.Throws<ArgumentException>(() => FinanceBook.Restore(state with
        { Accounts = [new(1, "Invalid role", AccountKind.Income, true)] }));
    }
}
