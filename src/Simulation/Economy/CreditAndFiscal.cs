using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Finance;

namespace Ultfront.Simulation.Economy;

public sealed partial class EconomyBook
{
    private void ValidateCreditAccounts(CreditAccounts a)
    {
        if (GetOrganization(a.BankId).Kind != OrganizationKind.Bank || a.BankId == a.BorrowerId ||
            a.ReserveAsset != GetOrganization(a.BankId).CashAccount ||
            a.BorrowerDeposit != GetOrganization(a.BorrowerId).CashAccount)
            throw new ArgumentException("Bank and active borrower with designated deposit asset required.");
        RequireAccount(a.ReserveAsset, a.BankId, AccountKind.Asset, true);
        RequireAccount(a.DepositLiability, a.BankId, AccountKind.Liability);
        RequireAccount(a.LoanReceivable, a.BankId, AccountKind.Asset);
        RequireAccount(a.BorrowerDeposit, a.BorrowerId, AccountKind.Asset, true);
        RequireAccount(a.BorrowerPayable, a.BorrowerId, AccountKind.Liability);
        RequireAccount(a.InterestIncome, a.BankId, AccountKind.Income);
        RequireAccount(a.InterestExpense, a.BorrowerId, AccountKind.Expense);
        RequireAccount(a.LossExpense, a.BankId, AccountKind.Expense);
        RequireAccount(a.ForgivenessIncome, a.BorrowerId, AccountKind.Income);
        if (_loans.Values.Any(l => l.Accounts.BankId == a.BankId && l.Accounts.ReserveAsset != a.ReserveAsset))
            throw new ArgumentException("A bank must use one explicit reserve pool.");
        var accounts = new[] { a.ReserveAsset, a.DepositLiability, a.LoanReceivable, a.BorrowerDeposit,
            a.BorrowerPayable, a.InterestIncome, a.InterestExpense, a.LossExpense, a.ForgivenessIncome };
        if (accounts.Distinct().Count() != accounts.Length) throw new ArgumentException("Credit roles must use distinct accounts.");
        // Each borrower uses dedicated loan/deposit control accounts. External postings must preserve reconciliation.
        if (_loans.Values.Any(l => l.Accounts != a &&
            (l.Accounts.BorrowerDeposit == a.BorrowerDeposit || l.Accounts.BorrowerPayable == a.BorrowerPayable ||
             l.Accounts.DepositLiability == a.DepositLiability || l.Accounts.LoanReceivable == a.LoanReceivable)))
            throw new ArgumentException("Borrower control accounts cannot be shared with another credit mapping.");
    }

    public void OriginateLoan(long id, long transactionId, CreditAccounts accounts, long principal,
        Rate fixedTermInterest, long dueHour, CollateralEvidence collateral)
    {
        ValidateCreditAccounts(accounts);
        fixedTermInterest.Validate();
        var interest = fixedTermInterest.Apply(principal).Amount;
        if (id <= 0 || _loans.ContainsKey(id) || GetOrganization(accounts.BorrowerId).Status == FirmStatus.Closed || principal <= 0 || dueHour <= Hour ||
            collateral.OwnerId != accounts.BorrowerId || collateral.AsOfHour != Hour ||
            string.IsNullOrWhiteSpace(collateral.AssetId) || collateral.UnencumberedValue < principal ||
            _loans.Values.Any(l => l.CollateralId == collateral.AssetId && (l.Principal > 0 || l.Interest > 0)))
            throw new ArgumentException("Loan needs positive principal, future due date and exclusive current collateral evidence.");
        if (Finance.GetAccount(accounts.DepositLiability).Balance != Finance.GetAccount(accounts.BorrowerDeposit).Balance)
            throw new ArgumentException("Borrower deposit asset and bank liability must reconcile before origination.");
        Int128 recordedPrincipal = 0;
        foreach (var old in _loans.Values.Where(l => l.Accounts == accounts)) recordedPrincipal = checked(recordedPrincipal + old.Principal);
        if (Finance.GetAccount(accounts.LoanReceivable).Balance != recordedPrincipal ||
            Finance.GetAccount(accounts.BorrowerPayable).Balance != recordedPrincipal)
            throw new ArgumentException("Loan control accounts must reconcile before origination.");
        Int128 deposits = 0;
        // Dedicated registered deposit control accounts, not all liabilities (central-bank borrowing is not a deposit).
        foreach (var control in _loans.Values.Where(l => l.Accounts.BankId == accounts.BankId)
                     .Select(l => l.Accounts.DepositLiability).Append(accounts.DepositLiability).Distinct())
            deposits = checked(deposits + Finance.GetAccount(control).Balance);
        if (deposits < 0 || principal > AvailableCash(accounts.BankId) || checked(deposits + principal) > Finance.GetAccount(accounts.ReserveAsset).Balance)
            throw new ArgumentException("Fully reserved bank lacks reserve backing for new deposits.");
        // Bank: loan asset / deposit liability. Borrower: deposit asset / loan payable.
        // Reserves are existing backing, not an additional spendable borrower balance.
        Commit(transactionId, "Loan origination", [new(accounts.LoanReceivable, principal, 0),
            new(accounts.DepositLiability, 0, principal), new(accounts.BorrowerDeposit, principal, 0),
            new(accounts.BorrowerPayable, 0, principal)], $"loan:{id}");
        _loans.Add(id, new(id, accounts, principal, principal, interest, dueHour,
            collateral.AssetId, collateral.UnencumberedValue, LoanStatus.Current));
    }

    public bool IsPledged(string assetId) => _loans.Values.Any(l => l.CollateralId == assetId && (l.Principal > 0 || l.Interest > 0));

    /// <summary>Repayment cancels bank deposit liabilities and borrower deposit assets. Interest is recognized when paid.</summary>
    public void RepayLoan(long id, long transactionId, long principal, long interest)
    {
        var loan = GetLoan(id);
        var a = loan.Accounts;
        var total = checked((long)checked((Int128)principal + interest));
        if (principal < 0 || interest < 0 || total <= 0 || principal > loan.Principal || interest > loan.Interest ||
            total > AvailableCash(a.BorrowerId) || Finance.GetAccount(a.DepositLiability).Balance < total ||
            Finance.GetAccount(a.LoanReceivable).Balance < principal || Finance.GetAccount(a.BorrowerPayable).Balance < principal)
            throw new ArgumentException("Repayment exceeds outstanding debt, reconciled deposits or uncommitted funds.");
        var postings = new List<Posting> { new(a.DepositLiability, total, 0), new(a.BorrowerDeposit, 0, total) };
        if (principal > 0) { postings.Add(new(a.LoanReceivable, 0, principal)); postings.Add(new(a.BorrowerPayable, principal, 0)); }
        if (interest > 0) { postings.Add(new(a.InterestIncome, 0, interest)); postings.Add(new(a.InterestExpense, interest, 0)); }
        Commit(transactionId, "Loan repayment", postings, $"loan:{id}");
        var remainingPrincipal = checked(loan.Principal - principal);
        var remainingInterest = checked(loan.Interest - interest);
        _loans[id] = loan with { Principal = remainingPrincipal, Interest = remainingInterest,
            Status = remainingPrincipal == 0 && remainingInterest == 0 ? LoanStatus.Repaid : loan.Status };
    }

    public void RestructureLoan(long id, long newDueHour)
    {
        var loan = GetLoan(id);
        if (loan.Status != LoanStatus.Defaulted || newDueHour <= Hour || newDueHour <= loan.DueHour)
            throw new ArgumentException("Only defaulted loans may receive an explicit future extension.");
        _loans[id] = loan with { DueHour = newDueHour, Status = LoanStatus.Current };
    }

    /// <summary>Creditor-approved principal forgiveness is a bank loss and borrower gain, not a cash issue.</summary>
    public void WriteDownLoan(long id, long transactionId, long principal, long waiveInterest = 0)
    {
        var loan = GetLoan(id);
        var a = loan.Accounts;
        if (loan.Status != LoanStatus.Defaulted || principal <= 0 || principal > loan.Principal ||
            waiveInterest < 0 || waiveInterest > loan.Interest || Finance.GetAccount(a.LoanReceivable).Balance < principal ||
            Finance.GetAccount(a.BorrowerPayable).Balance < principal)
            throw new ArgumentException("Defaulted loan, valid principal and interest waiver required.");
        Commit(transactionId, "Loan write-down", [new(a.LossExpense, principal, 0), new(a.LoanReceivable, 0, principal),
            new(a.BorrowerPayable, principal, 0), new(a.ForgivenessIncome, 0, principal)], $"loan:{id}");
        var p = checked(loan.Principal - principal);
        var i = checked(loan.Interest - waiveInterest);
        _loans[id] = loan with { Principal = p, Interest = i, Status = p == 0 && i == 0 ? LoanStatus.WrittenDown : LoanStatus.Defaulted };
    }

    /// <summary>Creditor-approved waiver of unaccrued contractual interest; no cash or journal posting is involved.</summary>
    public void WaiveLoanInterest(long id, long interest)
    {
        var loan = GetLoan(id);
        if (loan.Status != LoanStatus.Defaulted || interest <= 0 || interest > loan.Interest)
            throw new ArgumentException("Defaulted loan and valid positive interest waiver required.");
        var remaining = checked(loan.Interest - interest);
        _loans[id] = loan with { Interest = remaining,
            Status = loan.Principal == 0 && remaining == 0 ? LoanStatus.WrittenDown : LoanStatus.Defaulted };
    }

    /// <summary>Central bank reserve lending: both institutions receive an explicit asset/liability pair.
    /// Repayment of this facility is campaign-owned, not an untracked grant.</summary>
    public void IssueCentralReserves(long transactionId, long centralBankId, long bankId,
        long centralReceivable, long currencyLiability, long bankReserve, long bankCentralPayable, long amount)
    {
        if (GetOrganization(centralBankId).Kind != OrganizationKind.CentralBank ||
            GetOrganization(bankId).Kind != OrganizationKind.Bank || bankReserve != GetOrganization(bankId).CashAccount || amount <= 0)
            throw new ArgumentException("Central bank, commercial bank, designated reserves and positive issue required.");
        if (_loans.Values.Any(l => l.Accounts.DepositLiability == currencyLiability ||
            l.Accounts.BorrowerPayable == currencyLiability || l.Accounts.DepositLiability == bankCentralPayable ||
            l.Accounts.BorrowerPayable == bankCentralPayable))
            throw new ArgumentException("Facility liabilities cannot reuse registered credit controls.");
        RequireAccount(centralReceivable, centralBankId, AccountKind.Asset);
        RequireAccount(currencyLiability, centralBankId, AccountKind.Liability);
        RequireAccount(bankReserve, bankId, AccountKind.Asset, true);
        RequireAccount(bankCentralPayable, bankId, AccountKind.Liability);
        Commit(transactionId, "Central bank reserve facility", [new(centralReceivable, amount, 0),
            new(currencyLiability, 0, amount), new(bankReserve, amount, 0), new(bankCentralPayable, 0, amount)],
            $"central-facility:{centralBankId}:{bankId}");
    }

    public void SetTaxRule(TaxRule rule)
    {
        rule.Rate.Validate();
        if (GetOrganization(rule.AuthorityId).Kind != OrganizationKind.Government || !Enum.IsDefined(rule.Base))
            throw new ArgumentException("Tax rule requires fiscal authority and valid base.");
        if (_taxRules.TryGetValue((rule.AuthorityId, rule.Base), out var old) && old.Rate != rule.Rate &&
            _taxCarries.Values.Any(c => c.AuthorityId == rule.AuthorityId && c.Base == rule.Base && c.Remainder != 0))
            throw new ArgumentException("Cannot change rate while fractional liabilities remain.");
        _taxRules[(rule.AuthorityId, rule.Base)] = rule;
    }

    /// <summary>Caller supplies realized taxable income/sales or assessed property value, never gross cash balance by inference.
    /// Each assessment is incremental; persist the returned liability in the campaign's obligation ledger.</summary>
    public TaxAssessment AssessTax(long authority, long payer, TaxBase basisType, long basis)
    {
        GetOrganization(payer);
        var rule = _taxRules[(authority, basisType)];
        var key = (authority, payer, basisType);
        var result = rule.Rate.Apply(basis, _taxCarries.GetValueOrDefault(key)?.Remainder ?? 0);
        _taxCarries[key] = new(authority, payer, basisType, result.Remainder);
        return new(authority, payer, basisType, basis, result.Amount, result.Remainder);
    }

    /// <summary>Budget checked subsidy/procurement intent, not payment or a reservation.</summary>
    public FiscalIntent PlanFiscalSpending(long authority, long recipient, long amount, string purpose)
    {
        if (GetOrganization(authority).Kind != OrganizationKind.Government || amount <= 0 ||
            amount > AvailableCash(authority) || string.IsNullOrWhiteSpace(purpose) || recipient == authority)
            throw new ArgumentException("Fiscal spending exceeds actual uncommitted appropriation cash.");
        GetOrganization(recipient);
        return new(authority, recipient, amount, purpose);
    }

    public void PaySubsidy(FiscalIntent intent, long transactionId, long authorityExpense, long recipientIncome)
    {
        PlanFiscalSpending(intent.AuthorityId, intent.RecipientId, intent.Amount, intent.Purpose);
        RequireAccount(authorityExpense, intent.AuthorityId, AccountKind.Expense);
        RequireAccount(recipientIncome, intent.RecipientId, AccountKind.Income);
        Commit(transactionId, "Fiscal subsidy", [new(authorityExpense, intent.Amount, 0),
            new(GetOrganization(intent.AuthorityId).CashAccount, 0, intent.Amount),
            new(GetOrganization(intent.RecipientId).CashAccount, intent.Amount, 0), new(recipientIncome, 0, intent.Amount)], intent.Purpose);
    }
}
