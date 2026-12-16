using System.Text.Json;
using Ultfront.Simulation.Economy;
using Ultfront.Simulation.Finance;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class EconomyTests
{
    private static EconomyBook NewEconomy()
    {
        var finance = new FinanceBook();
        foreach (var id in new long[] { 1, 2, 3, 4, 5 })
        {
            Assert.True(finance.CreateAccount(id * 100, $"cash {id}", AccountKind.Asset, true).Success);
            Assert.True(finance.CreateAccount(id * 100 + 1, $"capital {id}", AccountKind.Equity).Success);
            Assert.True(finance.CreateAccount(id * 100 + 2, $"income {id}", AccountKind.Income).Success);
            Assert.True(finance.CreateAccount(id * 100 + 3, $"expense {id}", AccountKind.Expense).Success);
        }
        var economy = new EconomyBook("TEST", finance);
        var kinds = new[] { OrganizationKind.Household, OrganizationKind.Firm, OrganizationKind.Bank,
            OrganizationKind.Government, OrganizationKind.CentralBank };
        for (var id = 1; id <= 5; id++)
        {
            economy.AddOrganization(new(id, $"org {id}", kinds[id - 1], id * 100, 100,
                Array.AsReadOnly(new[] { new Share(id, id >= 4, 100) })));
            foreach (var offset in new[] { 1, 2, 3 }) economy.BindAccount(id * 100 + offset, id);
        }
        Fund(economy, 1, 20, 1);
        Fund(economy, 2, 100, 2);
        Fund(economy, 3, 500, 3);
        Fund(economy, 4, 100, 4);
        economy.AddCohort(new(1, 1, "basic", 10, 8));
        return economy;
    }

    private static void Fund(EconomyBook e, long owner, long amount, long tx) =>
        Assert.True(e.Finance.Post(tx, e.Hour, "capital", [new(owner * 100, amount, 0), new(owner * 100 + 1, 0, amount)]).Success);

    private static CreditAccounts Credit(EconomyBook e)
    {
        foreach (var definition in new[] {
            (310L, 3L, AccountKind.Liability), (311L, 3L, AccountKind.Asset),
            (210L, 2L, AccountKind.Liability), (312L, 3L, AccountKind.Expense), (212L, 2L, AccountKind.Income) })
        {
            Assert.True(e.Finance.CreateAccount(definition.Item1, "credit", definition.Item3).Success);
            e.BindAccount(definition.Item1, definition.Item2);
        }
        // Convert the already funded firm wallet to a fully backed bank deposit: explicit bank-side opening.
        Assert.True(e.Finance.Post(5, 0, "opening deposit backing", [new(300, 100, 0), new(310, 0, 100)]).Success);
        return new(3, 2, 300, 310, 311, 200, 210, 302, 203, 312, 212);
    }

    [Fact]
    public void MatchingCapsActualStockAndFundsAndUsesDeterministicPriority()
    {
        var e = NewEconomy();
        MarketOrder[] orders = [new(20, 1, "town", "food", OrderSide.Bid, 100, 5, 0),
            new(10, 2, "town", "food", OrderSide.Ask, 100, 4, 0),
            new(11, 2, "town", "food", OrderSide.Ask, 100, 4, 0)];
        var trades = LocalMarket.Match(e, orders, [new(2, "town", "food", 7, 0)], 0);
        var trade = Assert.Single(trades);
        Assert.Equal(5, trade.Quantity);
        Assert.Equal(10, trade.AskId);
        Assert.Equal(20, trade.Value);
        Assert.Equal(20, e.Cash(1)); // Intent only.
        trades = LocalMarket.Match(e, orders, [new(2, "town", "food", 2, 0)], 0);
        Assert.Equal(2, Assert.Single(trades).Quantity);
        Assert.Throws<ArgumentException>(() => LocalMarket.Match(e, orders, [new(2, "town", "food", 7, 1)], 0));
    }

    [Fact]
    public void HouseholdDemandUsesActualPossessionsAndPriorityBudget()
    {
        var e = NewEconomy();
        var orders = LocalMarket.HouseholdDemand(e, 1, "town", [new("food", 5, 4), new("fuel", 5, 5)],
            [new(1, "town", "food", 2, 0)], 10);
        Assert.Equal(2, orders.Count);
        Assert.Equal(3, orders[0].Quantity);
        Assert.Equal(1, orders[1].Quantity);
        Assert.True(orders.Sum(o => o.Quantity * o.LimitPrice) <= 20);
    }

    [Fact]
    public void HiringReservesWagesAndTrainingConservesPeopleAcrossRestore()
    {
        var e = NewEconomy();
        e.Hire(1, 2, 1, "basic", 3, 4, 5, 0, 4, 203, 102);
        Assert.Equal(40, e.AvailableCash(2));
        Assert.Throws<ArgumentException>(() => e.Hire(2, 2, 1, "basic", 4, 4, 5, 0, 4, 203, 102));
        Assert.Throws<ArgumentException>(() => e.Hire(2, 2, 1, "expert", 1, 1, 1, 0, 4, 203, 102));
        e.StartTraining(1, 1, 2, "expert", 5, 3);
        Assert.Equal(5, e.GetCohort(1).People);
        Assert.Throws<ArgumentException>(() => e.StartTraining(2, 1, 3, "expert", 3, 3));
        e.AdvanceTo(2);
        e.PayWages(1, 10);
        Assert.Equal(70, e.Cash(2));
        Assert.Equal(40, e.AvailableCash(2));
        var restored = EconomyBook.Restore(e.ExportState());
        e.AdvanceTo(4);
        restored.AdvanceTo(4);
        e.PayWages(1, 11);
        restored.PayWages(1, 11);
        Assert.Equal(10, e.TotalPeople);
        Assert.Equal(10, e.Snapshot().Cohorts.Sum(c => c.People));
        Assert.Equal(5, e.GetCohort(2).People);
        Assert.Equal(JsonSerializer.Serialize(e.ExportState()), JsonSerializer.Serialize(restored.ExportState()));
        Assert.True(e.Finance.ValidateInvariants().Success);
    }

    [Fact]
    public void TaxRemainderSurvivesContinuationAndFiscalSpendingCannotOverdraw()
    {
        var e = NewEconomy();
        e.SetTaxRule(new(4, TaxBase.Sales, new(1, 3)));
        Assert.Equal(0, e.AssessTax(4, 2, TaxBase.Sales, 1).Due);
        e = EconomyBook.Restore(e.ExportState());
        Assert.Equal(0, e.AssessTax(4, 2, TaxBase.Sales, 1).Due);
        var tax = e.AssessTax(4, 2, TaxBase.Sales, 1);
        Assert.Equal(1, tax.Due);
        Assert.Equal(0, tax.Remainder);
        Assert.Throws<ArgumentException>(() => e.PlanFiscalSpending(4, 2, 101, "procurement"));
        var intent = e.PlanFiscalSpending(4, 2, 80, "subsidy");
        e.PaySubsidy(intent, 10, 403, 202);
        Assert.Equal(20, e.Cash(4));
        Assert.Throws<ArgumentException>(() => e.PaySubsidy(intent, 11, 403, 202));
    }

    [Fact]
    public void CreditOriginationRepaymentDefaultAndWriteDownAreBalancedAndPledgeExclusive()
    {
        var e = NewEconomy();
        var a = Credit(e);
        e.OriginateLoan(1, 10, a, 100, new(0, 1), 3, new("machine", 2, 150, 0));
        Assert.Equal(600, e.Cash(3)); // Reserves are backing, not lent a second time as cash.
        Assert.Equal(200, e.Cash(2));
        Assert.Equal(200, e.Finance.GetAccount(310).Balance);
        Assert.Equal(100, e.Finance.GetAccount(311).Balance);
        Assert.Equal(100, e.Finance.GetAccount(210).Balance);
        Assert.True(e.IsPledged("machine"));
        Assert.Throws<ArgumentException>(() => e.OriginateLoan(2, 11, a, 50, new(0, 1), 3, new("machine", 2, 150, 0)));
        e.RepayLoan(1, 12, 40, 0);
        Assert.Equal(160, e.Finance.GetAccount(310).Balance);
        e.AdvanceTo(4);
        Assert.Equal(LoanStatus.Defaulted, e.GetLoan(1).Status);
        e = EconomyBook.Restore(e.ExportState());
        e.RestructureLoan(1, 8);
        Assert.Equal(LoanStatus.Current, e.GetLoan(1).Status);
        e.AdvanceTo(9);
        e.WriteDownLoan(1, 13, 60);
        Assert.Equal(LoanStatus.WrittenDown, e.GetLoan(1).Status);
        Assert.False(e.IsPledged("machine"));
        Assert.Equal(60, e.Finance.GetAccount(312).Balance);
        Assert.Equal(60, e.Finance.GetAccount(212).Balance);
        Assert.True(e.Finance.ValidateInvariants().Success);
        EconomyBook.Restore(e.ExportState());
    }

    [Fact]
    public void InterestRepaymentHasExplicitIncomeExpenseAndDepositLiabilityCancellation()
    {
        var e = NewEconomy();
        var a = Credit(e);
        e.OriginateLoan(1, 10, a, 100, new(1, 10), 4, new("machine", 2, 150, 0));
        // Actual external deposit funded from reserves: bank reserve + liability, borrower deposit + capital.
        Assert.True(e.Finance.Post(11, 0, "external deposit", [new(300, 10, 0), new(310, 0, 10),
            new(200, 10, 0), new(201, 0, 10)]).Success);
        e.RepayLoan(1, 12, 100, 10);
        Assert.Equal(LoanStatus.Repaid, e.GetLoan(1).Status);
        Assert.Equal(100, e.Finance.GetAccount(310).Balance);
        Assert.Equal(10, e.Finance.GetAccount(302).Balance);
        Assert.Equal(10, e.Finance.GetAccount(203).Balance);
        Assert.True(e.Finance.ValidateInvariants().Success);
    }

    [Fact]
    public void CentralIssuanceHasBothBalanceSheetOffsets()
    {
        var e = NewEconomy();
        foreach (var d in new[] { (510L, 5L, AccountKind.Asset), (511L, 5L, AccountKind.Liability), (320L, 3L, AccountKind.Liability) })
        {
            Assert.True(e.Finance.CreateAccount(d.Item1, "facility", d.Item3).Success);
            e.BindAccount(d.Item1, d.Item2);
        }
        e.IssueCentralReserves(10, 5, 3, 510, 511, 300, 320, 50);
        Assert.Equal(550, e.Cash(3));
        Assert.Equal(50, e.Finance.GetAccount(510).Balance);
        Assert.Equal(50, e.Finance.GetAccount(511).Balance);
        Assert.Equal(50, e.Finance.GetAccount(320).Balance);
        Assert.True(e.Finance.ValidateInvariants().Success);
    }

    [Fact]
    public void ServiceRequiresRealHoursDelayedCompletionAndBlocksClosure()
    {
        var e = NewEconomy();
        e.Hire(1, 2, 1, "basic", 1, 4, 5, 0, 4, 203, 102);
        e.CommissionService(1, 1, 1, 0, 4, 4, 10);
        Assert.Equal(10, e.AvailableCash(1));
        Assert.Throws<ArgumentException>(() => e.CommissionService(2, 1, 1, 0, 4, 1, 1));
        Assert.Throws<ArgumentException>(() => e.CompleteService(1, 10, 202, 103));
        Assert.Throws<ArgumentException>(() => e.CloseFirm(2));
        e = EconomyBook.Restore(e.ExportState());
        e.AdvanceTo(4);
        e.PayWages(1, 11);
        e.CompleteService(1, 12, 202, 103);
        e.CloseFirm(2);
        Assert.Equal(FirmStatus.Closed, e.GetOrganization(2).Status);
        var report = e.Report(2);
        Assert.Equal((Int128)10, report.AccrualIncome);
        Assert.Equal((Int128)20, report.AccrualExpense);
        Assert.Equal((Int128)90, report.ClosingCash);
        EconomyBook.Restore(e.ExportState());
    }

    [Fact]
    public void CpiIsTransactionWeightedAndMissingPriceIsNotInvented()
    {
        var cpi = LocalMarket.Cpi([new("food", 2, 5)], [new("food", 1, 4), new("food", 3, 8)]);
        Assert.Equal(140m, cpi.Index);
        Assert.Throws<ArgumentException>(() => LocalMarket.Cpi([new("food", 2, 5)], []));
    }

    [Fact]
    public void RegisteredBankDepositsMirrorWagePaymentsAndReserveCapsRejectAtomically()
    {
        var e = NewEconomy();
        var a = Credit(e);
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.OriginateLoan(1, 10, a, 501, new(0, 1), 5, new("machine", 2, 600, 0)));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.OriginateLoan(1, 10, a, 100, new(0, 1), 5, new("machine", 2, 600, 0));
        e.Hire(1, 2, 1, "basic", 1, 4, 5, 0, 4, 203, 102);
        e.AdvanceTo(4);
        e.PayWages(1, 11);
        Assert.Equal(180, e.Cash(2));
        Assert.Equal(180, e.Finance.GetAccount(310).Balance);
        Assert.Equal(580, e.Cash(3));
        EconomyBook.Restore(e.ExportState());
        Assert.True(e.Finance.ValidateInvariants().Success);
    }

    [Fact]
    public void FirmPolicyUsesRealSolvencyInsteadOfCallerClaimedCash()
    {
        var e = NewEconomy();
        var facts = new FirmFacts(99999, 0, 0, 0, 2, 5, 2, 30, 100, 20, 99999, 0, true, false);
        var plan = e.PlanFirm(2, facts);
        Assert.Equal(FirmAction.Reorder, plan.Action);
        Assert.Equal(10, plan.Budget);
        Assert.Equal(FirmAction.Enter, e.PlanFirm(2, facts with { IsEntrant = true }).Action);
        Assert.Equal(FirmAction.Invest, e.PlanFirm(2, facts with { AvailableInputs = 2, HasCapacity = false }).Action);
        Assert.True(e.Finance.CreateAccount(220, "unfunded liability", AccountKind.Liability).Success);
        e.BindAccount(220, 2);
        Assert.True(e.Finance.Post(10, 0, "recognized loss", [new(203, 150, 0), new(220, 0, 150)]).Success);
        plan = e.PlanFirm(2, facts with { ExpectedContractRevenue = 0 });
        Assert.Equal(FirmAction.Close, plan.Action);
        Assert.Throws<ArgumentException>(() => e.CloseFirm(2)); // Policy never silently erases liabilities.
    }

    [Fact]
    public void FirmPolicyReservesActualServiceCommitments()
    {
        var e = NewEconomy();
        e.Hire(1, 3, 1, "basic", 1, 1, 1, 0, 1, 303, 102);
        e.CommissionService(1, 1, 2, 0, 1, 1, 90);
        var facts = new FirmFacts(99999, 0, 0, 0, 1, 25, 2, 0, 0, 0, 99999, 0, true, false, 99999);
        Assert.Equal(10, e.AvailableCash(2));
        Assert.Equal(FirmAction.Continue, e.PlanFirm(2, facts).Action);
        var affordable = e.PlanFirm(2, facts with { ReorderQuantity = 5 });
        Assert.Equal(FirmAction.Reorder, affordable.Action);
        Assert.Equal(10, affordable.Budget);
        Assert.Equal(FirmAction.Restructure, FirmPolicy.Decide(facts with { Cash = 80, ServiceCommitments = 90 }).Action);
        Assert.Throws<ArgumentException>(() => FirmPolicy.Decide(facts with { ServiceCommitments = -1 }));
    }

    [Fact]
    public void ClosedFirmCannotCommissionNewServices()
    {
        var e = NewEconomy();
        e.Hire(1, 3, 1, "basic", 1, 1, 1, 0, 1, 303, 102);
        e.CloseFirm(2);
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.CommissionService(1, 1, 2, 0, 1, 1, 10));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        EconomyBook.Restore(e.ExportState());
    }

    [Fact]
    public void InterestOnlyDefaultCanBeWaivedWithoutJournalEntries()
    {
        var e = NewEconomy();
        var a = Credit(e);
        e.OriginateLoan(1, 10, a, 100, new(1, 10), 3, new("machine", 2, 150, 0));
        e.RepayLoan(1, 11, 100, 0);
        Assert.Throws<ArgumentException>(() => e.WaiveLoanInterest(1, 10));
        e.AdvanceTo(4);
        var finance = JsonSerializer.Serialize(e.Finance.ExportState());
        Assert.Throws<ArgumentException>(() => e.WaiveLoanInterest(1, 0));
        Assert.Throws<ArgumentException>(() => e.WaiveLoanInterest(1, 11));
        e.WaiveLoanInterest(1, 4);
        Assert.Equal(6, e.GetLoan(1).Interest);
        Assert.Equal(LoanStatus.Defaulted, e.GetLoan(1).Status);
        Assert.True(e.IsPledged("machine"));
        e = EconomyBook.Restore(e.ExportState());
        e.WaiveLoanInterest(1, 6);
        Assert.Equal(LoanStatus.WrittenDown, e.GetLoan(1).Status);
        Assert.False(e.IsPledged("machine"));
        Assert.Equal(finance, JsonSerializer.Serialize(e.Finance.ExportState()));
        Assert.Throws<ArgumentException>(() => e.WaiveLoanInterest(1, 1));
        EconomyBook.Restore(e.ExportState());
    }

    [Fact]
    public void CentralIssuanceRequiresTheDesignatedReservePool()
    {
        var e = NewEconomy();
        foreach (var d in new[] { (510L, 5L, AccountKind.Asset), (511L, 5L, AccountKind.Liability), (320L, 3L, AccountKind.Liability) })
        {
            Assert.True(e.Finance.CreateAccount(d.Item1, "facility", d.Item3).Success);
            e.BindAccount(d.Item1, d.Item2);
        }
        Assert.True(e.Finance.CreateAccount(330, "other cash", AccountKind.Asset, true).Success);
        e.BindAccount(330, 3);
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.IssueCentralReserves(10, 5, 3, 510, 511, 330, 320, 50));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.IssueCentralReserves(10, 5, 3, 510, 511, 300, 320, 50);
        Assert.Equal(550, e.Cash(3));
    }

    [Fact]
    public void CentralIssuanceCannotReuseDepositLiabilityControls()
    {
        var e = NewEconomy();
        var a = Credit(e);
        e.OriginateLoan(1, 10, a, 100, new(0, 1), 3, new("machine", 2, 150, 0));
        foreach (var d in new[] { (510L, 5L, AccountKind.Asset), (511L, 5L, AccountKind.Liability), (320L, 3L, AccountKind.Liability) })
        {
            Assert.True(e.Finance.CreateAccount(d.Item1, "facility", d.Item3).Success);
            e.BindAccount(d.Item1, d.Item2);
        }
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.IssueCentralReserves(11, 5, 3, 510, 511, 300, 310, 50));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.IssueCentralReserves(11, 5, 3, 510, 511, 300, 320, 50);
        EconomyBook.Restore(e.ExportState());
    }

    [Theory]
    [InlineData(OrganizationKind.Household)]
    [InlineData(OrganizationKind.Bank)]
    [InlineData(OrganizationKind.Government)]
    [InlineData(OrganizationKind.CentralBank)]
    public void ClosedStatusIsRestrictedToFirms(OrganizationKind kind)
    {
        var e = NewEconomy();
        Assert.True(e.Finance.CreateAccount(600, "new cash", AccountKind.Asset, true).Success);
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.AddOrganization(new(6, "closed", kind, 600, 1,
            [new(6, false, 1)], FirmStatus.Closed)));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.AddOrganization(new(6, "closed firm", OrganizationKind.Firm, 600, 1, [new(6, false, 1)], FirmStatus.Closed));
        EconomyBook.Restore(e.ExportState());
    }

    [Fact]
    public void RestoreRejectsHouseholdEmployers()
    {
        var e = NewEconomy();
        e.Hire(1, 2, 1, "basic", 1, 1, 1, 0, 1, 203, 102);
        var state = e.ExportState();
        var invalid = state.Employment.Single() with { EmployerId = 1, EmployerExpenseAccount = 103 };
        Assert.Throws<ArgumentException>(() => EconomyBook.Restore(state with { Employment = [invalid] }));
        EconomyBook.Restore(state);
    }

    [Fact]
    public void RestoreRejectsInterestAboveOriginalPrincipal()
    {
        var e = NewEconomy();
        var a = Credit(e);
        e.OriginateLoan(1, 10, a, 100, new(1, 1), 3, new("machine", 2, 150, 0));
        var state = e.ExportState();
        var invalid = state.Loans.Single() with { Interest = 101 };
        Assert.Throws<ArgumentException>(() => EconomyBook.Restore(state with { Loans = [invalid] }));
        EconomyBook.Restore(state);
    }

    [Fact]
    public void MultipleOrdersCannotDuplicateSharedStockOrSpendUnsettledProceeds()
    {
        var e = NewEconomy();
        var before = JsonSerializer.Serialize(e.ExportState());
        MarketOrder[] orders = [
            new(1, 1, "town", "food", OrderSide.Bid, 100, 1, 0),
            new(2, 4, "town", "food", OrderSide.Bid, 100, 1, 0),
            new(3, 2, "town", "food", OrderSide.Ask, 100, 1, 0),
            new(4, 2, "town", "food", OrderSide.Ask, 100, 1, 0),
            new(5, 2, "town", "fuel", OrderSide.Bid, 110, 1, 0),
            new(6, 3, "town", "fuel", OrderSide.Ask, 110, 1, 0)];
        var trades = LocalMarket.Match(e, orders,
            [new(2, "town", "food", 25, 0), new(3, "town", "fuel", 110, 0)], 0);
        Assert.Equal(25, trades.Where(t => t.Item == "food").Sum(t => t.Quantity));
        Assert.Equal(100, trades.Where(t => t.Item == "fuel").Sum(t => t.Quantity));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
    }

    [Fact]
    public void ExportsAndRestoreDetachMutableOwnershipCollections()
    {
        var e = NewEconomy();
        Assert.True(e.Finance.CreateAccount(600, "new cash", AccountKind.Asset, true).Success);
        Share[] shares = [new(1, false, 1)];
        e.AddOrganization(new(6, "new firm", OrganizationKind.Firm, 600, 1, shares));
        shares[0] = new(2, true, 1);
        Assert.Equal(1, e.GetOrganization(6).Shares.Single().OwnerId);
        var state = e.ExportState();
        Assert.Throws<NotSupportedException>(() => ((IList<Cohort>)state.Cohorts)[0] = new(1, 1, "changed", 0, 1));
        Assert.Throws<NotSupportedException>(() => ((IList<Share>)state.Organizations.Last().Shares)[0] = new(2, true, 1));
        Share[] restoredShares = [new(1, false, 1)];
        var restored = EconomyBook.Restore(state with {
            Organizations = state.Organizations.Select(o => o.Id == 6 ? o with { Shares = restoredShares } : o).ToArray()
        });
        restoredShares[0] = new(2, true, 1);
        e.StartTraining(1, 1, 2, "expert", 2, 1);
        e.AdvanceTo(1);
        Assert.Equal(10, state.Cohorts.Single().People);
        Assert.Equal(1, restored.GetOrganization(6).Shares.Single().OwnerId);
        Assert.Equal(0, restored.Hour);
    }

    [Fact]
    public void OverflowAndRejectedFinancePaymentsLeaveStateUnchanged()
    {
        var e = NewEconomy();
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<OverflowException>(() => e.AddCohort(new(2, 1, "basic", long.MaxValue, 8)));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        Assert.Throws<OverflowException>(() => e.Hire(1, 2, 1, "basic", long.MaxValue, 8, long.MaxValue, 0, 8, 203, 102));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.Hire(1, 2, 1, "basic", 1, 1, 1, 0, 1, 203, 102);
        e.AdvanceTo(1);
        before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.PayWages(1, 1)); // Already used opening-capital transaction.
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e.PayWages(1, 10);
        Assert.Equal(0, e.WagesDue(1));
    }

    [Fact]
    public void TaxCarryIsIsolatedAndRateChangesCannotEraseFractions()
    {
        var e = NewEconomy();
        e.SetTaxRule(new(4, TaxBase.Sales, new(1, 3)));
        e.AssessTax(4, 1, TaxBase.Sales, 1);
        Assert.Equal(0, e.AssessTax(4, 2, TaxBase.Sales, 2).Due);
        var before = JsonSerializer.Serialize(e.ExportState());
        Assert.Throws<ArgumentException>(() => e.SetTaxRule(new(4, TaxBase.Sales, new(1, 2))));
        Assert.Throws<ArgumentOutOfRangeException>(() => e.AssessTax(4, 1, TaxBase.Sales, -1));
        Assert.Equal(before, JsonSerializer.Serialize(e.ExportState()));
        e = EconomyBook.Restore(e.ExportState());
        Assert.Equal(1, e.AssessTax(4, 1, TaxBase.Sales, 2).Due);
        Assert.Equal(1, e.AssessTax(4, 2, TaxBase.Sales, 1).Due);
        e.SetTaxRule(new(4, TaxBase.Sales, new(1, 2)));
    }

    [Fact]
    public void RestoreRejectsPopulationAndOwnershipCorruption()
    {
        var e = NewEconomy();
        Assert.Throws<ArgumentException>(() => EconomyBook.Restore(e.ExportState() with { TotalPeople = 11 }));
        Assert.Throws<ArgumentException>(() => e.AddOrganization(new(10, "invalid", OrganizationKind.Firm, 200, 100,
            Array.AsReadOnly(new[] { new Share(1, false, 99) }))));
    }
}
