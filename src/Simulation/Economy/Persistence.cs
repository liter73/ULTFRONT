using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Ultfront.Simulation.Economy;

public sealed partial class EconomyBook
{
    public EconomyState Snapshot() => ExportState();
    public EconomyState ExportState() => new(1, Currency, Hour, TotalPeople,
        Freeze(_organizations.Values.Select(o => o with { Shares = Freeze(o.Shares) })), Freeze(_owners.Values),
        Freeze(_cohorts.Values), Freeze(_employment.Values), Freeze(_training.Values), Freeze(_services.Values),
        Freeze(_taxRules.Values.OrderBy(r => r.AuthorityId).ThenBy(r => r.Base)),
        Freeze(_taxCarries.Values.OrderBy(c => c.AuthorityId).ThenBy(c => c.PayerId).ThenBy(c => c.Base)),
        Freeze(_loans.Values), Finance.ExportState());

    public static EconomyBook Restore(EconomyState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Version != 1 || state.Hour < 0 || state.TotalPeople < 0 || state.Organizations is null ||
            state.AccountOwners is null || state.Cohorts is null || state.Employment is null || state.Training is null ||
            state.Services is null || state.TaxRules is null || state.TaxCarries is null || state.Loans is null || state.Finance is null)
            throw new ArgumentException("Invalid or incomplete economy state.");
        try
        {
            var book = new EconomyBook(state.Currency, Ultfront.Simulation.Finance.FinanceBook.Restore(state.Finance))
                { Hour = state.Hour, TotalPeople = state.TotalPeople };
            foreach (var o in state.Organizations) book.AddOrganization(o);
            // Discard auto-bindings so missing/duplicate metadata in the save cannot be silently repaired.
            book._owners.Clear();
            foreach (var a in state.AccountOwners)
            {
                if (a.Currency != state.Currency) throw new ArgumentException("Mixed currencies unsupported.");
                book.BindAccount(a.AccountId, a.OwnerId);
            }
            foreach (var o in book._organizations.Values) book.RequireAccount(o.CashAccount, o.Id, Ultfront.Simulation.Finance.AccountKind.Asset, true);
            foreach (var c in state.Cohorts) { book.ValidateCohort(c); book._cohorts.Add(c.Id, c); }
            foreach (var e in state.Employment) book._employment.Add(e.Id, e);
            foreach (var t in state.Training) book._training.Add(t.Id, t);
            foreach (var s in state.Services) book._services.Add(s.Id, s);
            foreach (var r in state.TaxRules)
            {
                r.Rate.Validate();
                if (book.GetOrganization(r.AuthorityId).Kind != OrganizationKind.Government || !Enum.IsDefined(r.Base))
                    throw new ArgumentException("Invalid tax authority/base.");
                book._taxRules.Add((r.AuthorityId, r.Base), r);
            }
            foreach (var c in state.TaxCarries)
            {
                book.GetOrganization(c.PayerId);
                if (!book._taxRules.TryGetValue((c.AuthorityId, c.Base), out var r) || c.Remainder < 0 || c.Remainder >= r.Rate.Denominator)
                    throw new ArgumentException("Invalid tax carry.");
                book._taxCarries.Add((c.AuthorityId, c.PayerId, c.Base), c);
            }
            foreach (var l in state.Loans) book._loans.Add(l.Id, l);
            book.ValidateRestored();
            return book;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or NullReferenceException or OverflowException or InvalidOperationException)
        {
            throw new ArgumentException("Invalid economy state.", nameof(state), ex);
        }
    }

    private void ValidateRestored()
    {
        Int128 population = 0;
        foreach (var c in _cohorts.Values) population = checked(population + c.People);
        var targets = new HashSet<long>();
        foreach (var t in _training.Values)
        {
            var source = GetCohort(t.SourceCohortId);
            if (t.Id <= 0 || t.TargetCohortId <= 0 || !targets.Add(t.TargetCohortId) || t.SourceCohortId == t.TargetCohortId ||
                t.People <= 0 || t.StartHour < 0 || t.StartHour > Hour || t.EndHour <= t.StartHour ||
                string.IsNullOrWhiteSpace(t.TargetSkill) || t.TargetSkill == source.Skill || t.Completed != (t.EndHour <= Hour))
                throw new ArgumentException("Invalid training continuation.");
            if (!t.Completed)
            {
                if (_cohorts.ContainsKey(t.TargetCohortId)) throw new ArgumentException("Unfinished training target exists.");
                population = checked(population + t.People);
            }
            else
            {
                var target = GetCohort(t.TargetCohortId);
                if (target.HouseholdId != source.HouseholdId || target.Skill != t.TargetSkill || target.HoursPerPerson != source.HoursPerPerson)
                    throw new ArgumentException("Training completion disagrees with target cohort.");
            }
        }
        if (population != TotalPeople) throw new ArgumentException("People not conserved.");
        foreach (var e in _employment.Values)
        {
            var cohort = GetCohort(e.CohortId);
            var employer = GetOrganization(e.EmployerId);
            var budget = checked((long)checked(checked((Int128)e.People * e.HoursPerPerson) * e.WagePerHour));
            if (employer.Kind == OrganizationKind.Household || e.Id <= 0 || e.People <= 0 || e.HoursPerPerson <= 0 || e.HoursPerPerson > cohort.HoursPerPerson ||
                e.WagePerHour <= 0 || e.StartHour < 0 || e.EndHour <= e.StartHour || e.HoursPerPerson > e.EndHour - e.StartHour ||
                e.WageBudget != budget || e.PaidWages < 0 || e.PaidWages > budget || WagesDue(e.Id) < 0 ||
                (e.Released && (e.EndHour > Hour || e.PaidWages != budget)))
                throw new ArgumentException("Invalid employment continuation.");
            RequireAccount(e.EmployerExpenseAccount, e.EmployerId, Ultfront.Simulation.Finance.AccountKind.Expense);
            RequireAccount(e.HouseholdIncomeAccount, cohort.HouseholdId, Ultfront.Simulation.Finance.AccountKind.Income);
        }
        foreach (var c in _cohorts.Values)
        {
            // Historical workers may have subsequently trained. Validate capacity from the current hour onward.
            if (PeakPeople(c.Id, Hour, long.MaxValue) > c.People) throw new ArgumentException("Overcommitted cohort.");
        }
        foreach (var s in _services.Values)
        {
            var e = _employment[s.EmploymentId];
            GetOrganization(s.BuyerId);
            if (s.Id <= 0 || s.BuyerId == e.EmployerId || s.StartHour < e.StartHour || s.EndHour > e.EndHour ||
                s.EndHour <= s.StartHour || s.RequiredHours <= 0 || s.Price <= 0 ||
                (s.Completed && s.EndHour > Hour) || s.RequiredHours > checked((Int128)e.People * (s.EndHour - s.StartHour)))
                throw new ArgumentException("Invalid service continuation.");
            Int128 used = 0;
            foreach (var other in _services.Values.Where(x => x.EmploymentId == e.Id))
            {
                used = checked(used + other.RequiredHours);
                if (other.Id != s.Id && other.StartHour < s.EndHour && s.StartHour < other.EndHour)
                    throw new ArgumentException("Overlapping service capacity.");
            }
            if (used > checked((Int128)e.People * e.HoursPerPerson)) throw new ArgumentException("Service hours exceed employment.");
        }
        var pledges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in _loans.Values)
        {
            ValidateCreditAccounts(l.Accounts);
            if (l.Id <= 0 || l.OriginalPrincipal <= 0 || l.Principal < 0 || l.Principal > l.OriginalPrincipal ||
                l.Interest < 0 || l.Interest > l.OriginalPrincipal ||
                l.DueHour <= 0 || l.CollateralValue < l.OriginalPrincipal || string.IsNullOrWhiteSpace(l.CollateralId) ||
                !Enum.IsDefined(l.Status) || (l.Status == LoanStatus.Current && l.DueHour < Hour) ||
                (l.Status == LoanStatus.Defaulted && l.DueHour >= Hour) ||
                ((l.Status is LoanStatus.Repaid or LoanStatus.WrittenDown) != (l.Principal == 0 && l.Interest == 0)))
                throw new ArgumentException("Invalid loan continuation.");
            if ((l.Principal > 0 || l.Interest > 0) && !pledges.Add(l.CollateralId)) throw new ArgumentException("Double pledged collateral.");
        }
        foreach (var group in _loans.Values.GroupBy(l => l.Accounts))
        {
            Int128 principal = 0;
            foreach (var l in group) principal = checked(principal + l.Principal);
            if (Finance.GetAccount(group.Key.DepositLiability).Balance != Finance.GetAccount(group.Key.BorrowerDeposit).Balance)
                throw new ArgumentException("Bank deposit assets and liabilities do not reconcile.");
            if (Finance.GetAccount(group.Key.LoanReceivable).Balance != principal || Finance.GetAccount(group.Key.BorrowerPayable).Balance != principal)
                throw new ArgumentException("Credit principal does not reconcile to FinanceBook.");
        }
        foreach (var bank in _loans.Values.GroupBy(l => l.Accounts.BankId))
        {
            Int128 deposits = 0;
            foreach (var control in bank.Select(l => l.Accounts.DepositLiability).Distinct())
                deposits = checked(deposits + Finance.GetAccount(control).Balance);
            if (deposits < 0 || deposits > Finance.GetAccount(bank.First().Accounts.ReserveAsset).Balance)
                throw new ArgumentException("Registered deposits exceed bank reserve backing.");
        }
        foreach (var o in _organizations.Values.Where(o => o.Status == FirmStatus.Closed))
        {
            if (o.Kind != OrganizationKind.Firm ||
                _employment.Values.Any(e => e.EmployerId == o.Id && (e.EndHour > Hour || e.PaidWages < e.WageBudget)) ||
                _services.Values.Any(s => !s.Completed && (s.BuyerId == o.Id || _employment[s.EmploymentId].EmployerId == o.Id)) ||
                _loans.Values.Any(l => l.Accounts.BorrowerId == o.Id && (l.Principal > 0 || l.Interest > 0)) ||
                _owners.Values.Where(a => a.OwnerId == o.Id).Any(a => Finance.GetAccount(a.AccountId).Kind == Ultfront.Simulation.Finance.AccountKind.Liability && Finance.GetAccount(a.AccountId).Balance > 0))
                throw new ArgumentException("Closed firm has unfinished obligations.");
        }
    }
}
