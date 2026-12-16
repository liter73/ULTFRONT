using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Finance;

namespace Ultfront.Simulation.Economy;

/// <summary>Single-writer institutional state. Finance and physical inventory remain authoritative external domains.</summary>
public sealed partial class EconomyBook
{
    private readonly SortedDictionary<long, Organization> _organizations = new();
    private readonly SortedDictionary<long, AccountOwner> _owners = new();
    private readonly SortedDictionary<long, Cohort> _cohorts = new();
    private readonly SortedDictionary<long, Employment> _employment = new();
    private readonly SortedDictionary<long, Training> _training = new();
    private readonly SortedDictionary<long, ServiceContract> _services = new();
    private readonly Dictionary<(long, TaxBase), TaxRule> _taxRules = new();
    private readonly Dictionary<(long, long, TaxBase), TaxCarry> _taxCarries = new();
    private readonly SortedDictionary<long, Loan> _loans = new();
    public FinanceBook Finance { get; }
    public string Currency { get; }
    public long Hour { get; private set; }
    public long TotalPeople { get; private set; }

    public EconomyBook(string currency, FinanceBook finance)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new ArgumentException("Explicit currency required.");
        ArgumentNullException.ThrowIfNull(finance);
        Currency = currency;
        Finance = finance;
    }

    public Organization GetOrganization(long id) => _organizations.TryGetValue(id, out var o) ? o
        : throw new ArgumentException("Unknown organization.");
    public Cohort GetCohort(long id) => _cohorts.TryGetValue(id, out var c) ? c : throw new ArgumentException("Unknown cohort.");
    public Loan GetLoan(long id) => _loans.TryGetValue(id, out var l) ? l : throw new ArgumentException("Unknown loan.");

    public void AddOrganization(Organization organization)
    {
        ValidateOrganization(organization);
        if (_organizations.ContainsKey(organization.Id)) throw new ArgumentException("Duplicate organization.");
        var cash = Finance.GetAccount(organization.CashAccount);
        if (!cash.IsCash || _organizations.Values.Any(o => o.CashAccount == cash.Id))
            throw new ArgumentException("Unique actual cash asset required.");
        if (_owners.TryGetValue(cash.Id, out var owner) && owner.OwnerId != organization.Id)
            throw new ArgumentException("Cash owner mismatch.");
        _organizations.Add(organization.Id, organization with { Shares = Freeze(organization.Shares.OrderBy(s => s.OwnerId)) });
        _owners[cash.Id] = new(cash.Id, organization.Id, Currency);
    }

    public void BindAccount(long accountId, long ownerId)
    {
        GetOrganization(ownerId);
        Finance.GetAccount(accountId);
        if (_owners.ContainsKey(accountId)) throw new ArgumentException("Account already bound.");
        _owners.Add(accountId, new(accountId, ownerId, Currency));
    }

    private void RequireAccount(long accountId, long owner, AccountKind kind, bool cash = false)
    {
        var account = Finance.GetAccount(accountId);
        if (!_owners.TryGetValue(accountId, out var binding) || binding.OwnerId != owner || binding.Currency != Currency ||
            account.Kind != kind || (cash && !account.IsCash)) throw new ArgumentException("Account role/owner/currency mismatch.");
    }

    public long Cash(long owner) => Finance.GetAccount(GetOrganization(owner).CashAccount).CashBalance!.Value;
    public long AvailableCash(long owner)
    {
        Int128 reserved = 0;
        foreach (var job in _employment.Values.Where(j => j.EmployerId == owner && !j.Released))
            reserved = checked(reserved + job.WageBudget - job.PaidWages);
        foreach (var s in _services.Values.Where(s => s.BuyerId == owner && !s.Completed)) reserved = checked(reserved + s.Price);
        foreach (var control in _loans.Values.Where(l => l.Accounts.BankId == owner)
                     .Select(l => l.Accounts.DepositLiability).Distinct())
            reserved = checked(reserved + Finance.GetAccount(control).Balance);
        return checked((long)Int128.Max(0, checked((Int128)Cash(owner) - reserved)));
    }

    public void AddCohort(Cohort cohort)
    {
        ValidateCohort(cohort);
        if (_cohorts.ContainsKey(cohort.Id) || _training.Values.Any(t => t.TargetCohortId == cohort.Id))
            throw new ArgumentException("Duplicate/reserved cohort ID.");
        var population = checked(TotalPeople + cohort.People);
        _cohorts.Add(cohort.Id, cohort);
        TotalPeople = population;
    }

    public void Hire(long id, long employerId, long cohortId, string requiredSkill, long people,
        long hoursPerPerson, long wagePerHour, long startHour, long endHour,
        long employerExpenseAccount, long householdIncomeAccount)
    {
        var employer = GetOrganization(employerId);
        var cohort = GetCohort(cohortId);
        var budget = checked((long)checked(checked((Int128)people * hoursPerPerson) * wagePerHour));
        if (id <= 0 || _employment.ContainsKey(id) || employer.Status != FirmStatus.Operating ||
            employer.Kind == OrganizationKind.Household || requiredSkill != cohort.Skill || people <= 0 ||
            hoursPerPerson <= 0 || hoursPerPerson > cohort.HoursPerPerson || wagePerHour <= 0 ||
            startHour < Hour || endHour <= startHour || hoursPerPerson > endHour - startHour ||
            budget > AvailableCash(employerId) || checked((Int128)PeakPeople(cohortId, startHour, endHour) + people) > cohort.People)
            throw new ArgumentException("Hiring exceeds skill, finite people, time or actual wage budget.");
        RequireAccount(employerExpenseAccount, employerId, AccountKind.Expense);
        RequireAccount(householdIncomeAccount, cohort.HouseholdId, AccountKind.Income);
        _employment.Add(id, new(id, employerId, cohortId, people, hoursPerPerson, wagePerHour,
            startHour, endHour, budget, employerExpenseAccount, householdIncomeAccount));
    }

    // A cohort member cannot occupy two simultaneous contracts. Partial-time contracts still reserve the person.
    private long PeakPeople(long cohort, long start, long end)
    {
        var jobs = _employment.Values.Where(j => j.CohortId == cohort && !j.Released && j.StartHour < end && j.EndHour > start).ToArray();
        var points = jobs.Select(j => Math.Max(start, j.StartHour)).Append(start);
        Int128 peak = 0;
        foreach (var p in points)
        {
            Int128 count = 0;
            foreach (var j in jobs.Where(j => j.StartHour <= p && p < j.EndHour)) count = checked(count + j.People);
            peak = Int128.Max(peak, count);
        }
        return checked((long)peak);
    }

    public void StartTraining(long id, long sourceCohortId, long targetCohortId, string skill, long people, long endHour)
    {
        var source = GetCohort(sourceCohortId);
        if (id <= 0 || _training.ContainsKey(id) || targetCohortId <= 0 || _cohorts.ContainsKey(targetCohortId) ||
            _training.Values.Any(t => t.TargetCohortId == targetCohortId) || string.IsNullOrWhiteSpace(skill) ||
            skill == source.Skill || people <= 0 || endHour <= Hour ||
            checked((Int128)people + PeakPeople(source.Id, Hour, long.MaxValue)) > source.People)
            throw new ArgumentException("Training needs uncommitted people, a new cohort ID and future completion.");
        _training.Add(id, new(id, source.Id, targetCohortId, skill, people, Hour, endHour));
        _cohorts[source.Id] = source with { People = checked(source.People - people) };
    }

    /// <summary>Earned wages follow an explicit uniform schedule across the contract interval, rounded down until final payment.</summary>
    public long WagesDue(long employmentId)
    {
        var j = _employment[employmentId];
        var elapsed = Math.Clamp(Hour - j.StartHour, 0, j.EndHour - j.StartHour);
        var earned = checked((long)(checked((Int128)j.WageBudget * elapsed) / (j.EndHour - j.StartHour)));
        return checked(earned - j.PaidWages);
    }

    public void PayWages(long employmentId, long transactionId)
    {
        var j = _employment[employmentId];
        var due = WagesDue(employmentId);
        if (j.Released || due <= 0) throw new ArgumentException("No wages due.");
        var household = GetOrganization(GetCohort(j.CohortId).HouseholdId);
        Commit(transactionId, "Wages", [new(j.EmployerExpenseAccount, due, 0),
            new(GetOrganization(j.EmployerId).CashAccount, 0, due), new(household.CashAccount, due, 0),
            new(j.HouseholdIncomeAccount, 0, due)], $"employment:{j.Id}");
        _employment[j.Id] = j with { PaidWages = checked(j.PaidWages + due) };
    }

    public void CommissionService(long id, long employmentId, long buyerId, long startHour, long endHour,
        long requiredHours, long price)
    {
        var j = _employment[employmentId];
        var buyer = GetOrganization(buyerId);
        Int128 used = 0;
        foreach (var s in _services.Values.Where(s => s.EmploymentId == employmentId)) used = checked(used + s.RequiredHours);
        if (id <= 0 || _services.ContainsKey(id) || j.Released || buyer.Status == FirmStatus.Closed || buyerId == j.EmployerId || startHour < Hour ||
            startHour < j.StartHour || endHour > j.EndHour || endHour <= startHour || requiredHours <= 0 || price <= 0 ||
            price > AvailableCash(buyerId) || checked(used + requiredHours) > checked((Int128)j.People * j.HoursPerPerson) ||
            requiredHours > checked((Int128)j.People * (endHour - startHour)) ||
            _services.Values.Any(s => s.EmploymentId == employmentId && s.StartHour < endHour && startHour < s.EndHour))
            throw new ArgumentException("Service exceeds real contracted hours, interval capacity or buyer budget.");
        _services.Add(id, new(id, employmentId, buyerId, startHour, endHour, requiredHours, price));
    }

    /// <summary>Called only after external evidence confirms service delivery. No stock is created.</summary>
    public void CompleteService(long id, long transactionId, long sellerIncomeAccount, long buyerExpenseAccount)
    {
        var service = _services[id];
        var employer = _employment[service.EmploymentId].EmployerId;
        if (service.Completed || Hour < service.EndHour) throw new ArgumentException("Service not yet due or already completed.");
        RequireAccount(sellerIncomeAccount, employer, AccountKind.Income);
        RequireAccount(buyerExpenseAccount, service.BuyerId, AccountKind.Expense);
        Commit(transactionId, "Completed service", [new(buyerExpenseAccount, service.Price, 0),
            new(GetOrganization(service.BuyerId).CashAccount, 0, service.Price),
            new(GetOrganization(employer).CashAccount, service.Price, 0), new(sellerIncomeAccount, 0, service.Price)], $"service:{id}");
        _services[id] = service with { Completed = true };
    }

    public void AdvanceTo(long hour)
    {
        if (hour < Hour) throw new ArgumentException("Time cannot move backwards.");
        // All target IDs are reserved when training starts; completion cannot conflict or fail midway.
        foreach (var t in _training.Values.Where(t => !t.Completed && t.EndHour <= hour).ToArray())
        {
            var source = _cohorts[t.SourceCohortId];
            _cohorts.Add(t.TargetCohortId, new(t.TargetCohortId, source.HouseholdId, t.TargetSkill, t.People, source.HoursPerPerson));
            _training[t.Id] = t with { Completed = true };
        }
        foreach (var loan in _loans.Values.Where(l => l.Status == LoanStatus.Current && l.DueHour < hour).ToArray())
            _loans[loan.Id] = loan with { Status = LoanStatus.Defaulted };
        Hour = hour;
    }

    /// <summary>Closure changes institution status only after every worker, service and debt obligation is discharged.</summary>
    public void CloseFirm(long firmId)
    {
        var firm = GetOrganization(firmId);
        if (firm.Kind != OrganizationKind.Firm || firm.Status == FirmStatus.Closed ||
            _employment.Values.Any(j => j.EmployerId == firmId && !j.Released && (j.EndHour > Hour || j.PaidWages < j.WageBudget)) ||
            _services.Values.Any(s => !s.Completed && (_employment[s.EmploymentId].EmployerId == firmId || s.BuyerId == firmId)) ||
            _loans.Values.Any(l => l.Accounts.BorrowerId == firmId && (l.Principal > 0 || l.Interest > 0)) ||
            _owners.Values.Where(a => a.OwnerId == firmId).Any(a => Finance.GetAccount(a.AccountId).Kind == AccountKind.Liability && Finance.GetAccount(a.AccountId).Balance > 0))
            throw new ArgumentException("Closure requires settled wages, ended employment, services and liabilities.");
        _organizations[firmId] = firm with { Status = FirmStatus.Closed };
    }

    public void SetRestructuring(long firmId)
    {
        var firm = GetOrganization(firmId);
        if (firm.Kind != OrganizationKind.Firm || firm.Status != FirmStatus.Operating ||
            !_loans.Values.Any(l => l.Accounts.BorrowerId == firmId && l.Status == LoanStatus.Defaulted))
            throw new ArgumentException("Restructuring requires an operating firm with a defaulted loan.");
        _organizations[firmId] = firm with { Status = FirmStatus.Restructuring };
    }

    /// <summary>Operational facts come from stock/contracts; solvency and wage commitments are always replaced by actual book facts.</summary>
    public FirmDecision PlanFirm(long firmId, FirmFacts operationalFacts)
    {
        if (GetOrganization(firmId).Kind != OrganizationKind.Firm || GetOrganization(firmId).Status == FirmStatus.Closed)
            throw new ArgumentException("Active firm required.");
        Int128 assets = 0, liabilities = 0, debtDue = 0, wages = 0, services = 0;
        foreach (var binding in _owners.Values.Where(o => o.OwnerId == firmId))
        {
            var a = Finance.GetAccount(binding.AccountId);
            if (a.Kind == AccountKind.Asset) assets = checked(assets + a.Balance);
            if (a.Kind == AccountKind.Liability) liabilities = checked(liabilities + a.Balance);
        }
        foreach (var l in _loans.Values.Where(l => l.Accounts.BorrowerId == firmId && l.DueHour <= Hour))
            debtDue = checked(debtDue + l.Principal + l.Interest);
        foreach (var e in _employment.Values.Where(e => e.EmployerId == firmId && !e.Released))
            wages = checked(wages + e.WageBudget - e.PaidWages);
        foreach (var s in _services.Values.Where(s => s.BuyerId == firmId && !s.Completed))
            services = checked(services + s.Price);
        return FirmPolicy.Decide(operationalFacts with { Cash = Cash(firmId), Assets = checked((long)assets),
            Liabilities = checked((long)liabilities), DebtDue = checked((long)debtDue), WageCommitments = checked((long)wages),
            ServiceCommitments = checked((long)services) });
    }

    private void Commit(long transactionId, string reason, IReadOnlyList<Posting> postings, string reference)
    {
        // Economy commands are not replay commands: reject previously used IDs before mutating domain state.
        if (Finance.Snapshot().Transactions.Any(t => t.TransactionId == transactionId))
            throw new ArgumentException("Finance transaction ID already used.");
        var lines = postings.ToList();
        // Ordinary wages, subsidies and services involving registered bank deposits also settle the bank's
        // reserve asset and deposit liability. Explicit credit commands already provide the liability legs.
        foreach (var a in _loans.Values.Select(l => l.Accounts).Distinct().OrderBy(a => a.BorrowerId))
        {
            var deposit = Finance.GetAccount(a.BorrowerDeposit).Balance;
            if (deposit != Finance.GetAccount(a.DepositLiability).Balance)
                throw new InvalidOperationException("Bank deposit mirror is not reconciled.");
            Int128 delta = 0;
            foreach (var p in postings.Where(p => p.AccountId == a.BorrowerDeposit)) delta = checked(delta + p.Debit - p.Credit);
            if (delta == 0 || postings.Any(p => p.AccountId == a.DepositLiability)) continue;
            var amount = checked((long)Int128.Abs(delta));
            if (delta > 0) { lines.Add(new(a.ReserveAsset, amount, 0)); lines.Add(new(a.DepositLiability, 0, amount)); }
            else { lines.Add(new(a.DepositLiability, amount, 0)); lines.Add(new(a.ReserveAsset, 0, amount)); }
        }
        var result = Finance.Post(transactionId, Hour, reason, lines, reference);
        if (result.Code != FinanceCode.Applied) throw new InvalidOperationException($"Finance rejected: {result.Code} {result.Message}");
    }

    public OrganizationReport Report(long owner, long fromHour = 0, long throughHour = long.MaxValue)
    {
        GetOrganization(owner);
        if (fromHour < 0 || throughHour < fromHour) throw new ArgumentException("Invalid report interval.");
        Int128 income = 0, expense = 0, cashChange = 0, closing = 0;
        foreach (var tx in Finance.Snapshot().Transactions.Where(t => t.Hour <= throughHour))
            foreach (var p in tx.Postings.Where(p => _owners.TryGetValue(p.AccountId, out var o) && o.OwnerId == owner))
            {
                var account = Finance.GetAccount(p.AccountId);
                if (account.IsCash) closing = checked(closing + p.Debit - p.Credit);
                if (tx.Hour < fromHour) continue;
                if (account.IsCash) cashChange = checked(cashChange + p.Debit - p.Credit);
                if (account.Kind == AccountKind.Income) income = checked(income + p.Credit - p.Debit);
                if (account.Kind == AccountKind.Expense) expense = checked(expense + p.Debit - p.Credit);
            }
        return new(owner, income, expense, cashChange, closing);
    }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
    private static void ValidateOrganization(Organization o)
    {
        if (o.Id <= 0 || string.IsNullOrWhiteSpace(o.Name) || !Enum.IsDefined(o.Kind) || !Enum.IsDefined(o.Status) ||
            (o.Status == FirmStatus.Closed && o.Kind != OrganizationKind.Firm) ||
            o.CashAccount <= 0 || o.ShareDenominator <= 0 || o.Shares is null || o.Shares.Count == 0 ||
            o.Shares.Any(s => s is null || s.OwnerId <= 0 || s.Parts <= 0) ||
            o.Shares.Select(s => s.OwnerId).Distinct().Count() != o.Shares.Count)
            throw new ArgumentException("Invalid institution or ownership shares.");
        Int128 sum = 0;
        foreach (var s in o.Shares) sum = checked(sum + s.Parts);
        if (sum != o.ShareDenominator) throw new ArgumentException("Ownership shares must sum exactly to denominator.");
    }
    private void ValidateCohort(Cohort c)
    {
        if (c.Id <= 0 || c.People < 0 || c.HoursPerPerson <= 0 || string.IsNullOrWhiteSpace(c.Skill) ||
            GetOrganization(c.HouseholdId).Kind != OrganizationKind.Household) throw new ArgumentException("Invalid finite cohort.");
    }
}
