using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Finance;

namespace Ultfront.Simulation.Economy;

public enum OrganizationKind { Household, Firm, Bank, Government, CentralBank }
public enum OwnershipKind { Private, Public, Mixed }
public enum FirmStatus { Operating, Restructuring, Closed }
public enum LoanStatus { Current, Defaulted, Repaid, WrittenDown }
public enum TaxBase { Income, Sales, Property }
public enum FirmAction { Continue, Reorder, Invest, Enter, Restructure, Close }
public enum OrderSide { Bid, Ask }

/// <summary>Nonnegative rational, at most one. All amounts are integral currency minor units.</summary>
public readonly record struct Rate(long Numerator, long Denominator)
{
    public void Validate()
    {
        if (Denominator <= 0 || Numerator < 0 || Numerator > Denominator)
            throw new ArgumentException("Rate must be between zero and one.");
    }
    public (long Amount, long Remainder) Apply(long basis, long remainder = 0)
    {
        Validate();
        if (basis < 0 || remainder < 0 || remainder >= Denominator) throw new ArgumentOutOfRangeException(nameof(basis));
        var n = checked((Int128)basis * Numerator + remainder);
        return (checked((long)(n / Denominator)), checked((long)(n % Denominator)));
    }
}
public sealed record Share(long OwnerId, bool PublicOwner, long Parts);
public sealed record Organization(long Id, string Name, OrganizationKind Kind, long CashAccount,
    long ShareDenominator, IReadOnlyList<Share> Shares, FirmStatus Status = FirmStatus.Operating)
{
    public OwnershipKind Ownership => Shares.All(s => s.PublicOwner) ? OwnershipKind.Public
        : Shares.All(s => !s.PublicOwner) ? OwnershipKind.Private : OwnershipKind.Mixed;
}
public sealed record AccountOwner(long AccountId, long OwnerId, string Currency);
public sealed record Cohort(long Id, long HouseholdId, string Skill, long People, long HoursPerPerson);
/// <summary>One finite cohort slice; start inclusive, end exclusive; wage is per person per contracted hour.</summary>
public sealed record Employment(long Id, long EmployerId, long CohortId, long People, long HoursPerPerson,
    long WagePerHour, long StartHour, long EndHour, long WageBudget, long EmployerExpenseAccount,
    long HouseholdIncomeAccount, long PaidWages = 0, bool Released = false);
public sealed record Training(long Id, long SourceCohortId, long TargetCohortId, string TargetSkill,
    long People, long StartHour, long EndHour, bool Completed = false);
/// <summary>Hours are real capacity reserved against one employment contract, not inventory items.</summary>
public sealed record ServiceContract(long Id, long EmploymentId, long BuyerId, long StartHour,
    long EndHour, long RequiredHours, long Price, bool Completed = false);
public sealed record TaxRule(long AuthorityId, TaxBase Base, Rate Rate);
public sealed record TaxCarry(long AuthorityId, long PayerId, TaxBase Base, long Remainder);
public sealed record TaxAssessment(long AuthorityId, long PayerId, TaxBase Base, long Basis, long Due, long Remainder);
public sealed record FiscalIntent(long AuthorityId, long RecipientId, long Amount, string Purpose);
public sealed record CreditAccounts(long BankId, long BorrowerId, long ReserveAsset, long DepositLiability,
    long LoanReceivable, long BorrowerDeposit, long BorrowerPayable, long InterestIncome,
    long InterestExpense, long LossExpense, long ForgivenessIncome);
public sealed record CollateralEvidence(string AssetId, long OwnerId, long UnencumberedValue, long AsOfHour);
public sealed record Loan(long Id, CreditAccounts Accounts, long OriginalPrincipal, long Principal,
    long Interest, long DueHour, string CollateralId, long CollateralValue, LoanStatus Status);
public sealed record OrganizationReport(long OrganizationId, Int128 AccrualIncome, Int128 AccrualExpense,
    Int128 CashChange, Int128 ClosingCash)
{
    public Int128 Profit => checked(AccrualIncome - AccrualExpense);
}
public sealed record FirmFacts(long Cash, long DebtDue, long WageCommitments, long AvailableInputs,
    long ReorderPoint, long ReorderQuantity, long InputPrice, long InvestmentCost,
    long ExpectedContractRevenue, long ExpectedContractCosts, long Assets, long Liabilities,
    bool HasCapacity, bool IsEntrant, long ServiceCommitments = 0);
public sealed record FirmDecision(FirmAction Action, long Budget, string Reason);
public sealed record EconomyState(int Version, string Currency, long Hour, long TotalPeople,
    IReadOnlyList<Organization> Organizations, IReadOnlyList<AccountOwner> AccountOwners,
    IReadOnlyList<Cohort> Cohorts, IReadOnlyList<Employment> Employment,
    IReadOnlyList<Training> Training, IReadOnlyList<ServiceContract> Services,
    IReadOnlyList<TaxRule> TaxRules, IReadOnlyList<TaxCarry> TaxCarries,
    IReadOnlyList<Loan> Loans, FinanceState Finance);

public sealed record StockEvidence(long OwnerId, string Location, string Item, long Available, long AsOfHour);
public sealed record MarketOrder(long Id, long OwnerId, string Location, string Item, OrderSide Side,
    long Quantity, long LimitPrice, long SubmittedHour);
public sealed record TradeIntent(long BidId, long AskId, long BuyerId, long SellerId,
    string Location, string Item, long Quantity, long UnitPrice)
{
    public long Value => checked((long)checked((Int128)Quantity * UnitPrice));
}
public sealed record BasketLine(string Item, long TargetQuantity, long MaximumUnitPrice);
public sealed record PriceObservation(string Item, long Quantity, long UnitPrice);
public sealed record BasketBaseline(string Item, long Quantity, long UnitPrice);
public sealed record CpiResult(Int128 CurrentBasketCost, Int128 BaselineBasketCost)
{
    public decimal Index => checked((decimal)CurrentBasketCost / (decimal)BaselineBasketCost * 100m);
}
