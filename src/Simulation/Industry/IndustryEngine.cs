using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;

namespace Ultfront.Simulation.Industry;

/// <summary>Single-threaded deterministic domain. Inventory escrow and atomic cross-domain commits belong to the coordinator.</summary>
public sealed class IndustryEngine
{
    private sealed class Machine(EquipmentSeed seed, long installedAt)
    {
        internal EquipmentDefinition Definition = seed.Definition;
        internal EquipmentState State = seed.State;
        internal long WorkHours = seed.WorkHours;
        internal long InstalledAt = installedAt;
    }
    private sealed record Job(RunRequest Request, Recipe Recipe, RunReceipt Receipt);
    private readonly IndustrySetup setup;
    private readonly SortedDictionary<string, Recipe> recipes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Machine> machines = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, ResourceBudget> budgets = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, long> consumed = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Cohort> cohorts = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, TrainingView> training = new(StringComparer.Ordinal);
    private readonly HashSet<string> usedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> allocations = new(StringComparer.Ordinal);
    private readonly HashSet<string> cohortIds = new(StringComparer.Ordinal);
    private readonly List<IndustryEvent> events = [];
    private readonly List<OutputIntent> outputs = [];
    public long Hour { get; private set; }
    public long Revision => events.Count;
    public ImmutableArray<OutputIntent> CompletedOutputs => outputs.ToImmutableArray();
    public ImmutableArray<RunReceipt> ActiveRuns => jobs.Values.Select(j => j.Receipt).ToImmutableArray();
    public ImmutableArray<Cohort> Workforce => cohorts.Values.ToImmutableArray();
    public ImmutableArray<TrainingView> ActiveTraining => training.Values.ToImmutableArray();
    public ImmutableArray<ResourceUsage> Resources => budgets.Values.Select(b => new ResourceUsage(b, consumed[b.Id])).ToImmutableArray();
    public ImmutableArray<EquipmentView> Equipment => machines.Values.Select(m => new EquipmentView(m.Definition, m.State,
        m.WorkHours, FinancialValue(m), jobs.Values.Count(j => j.Request.EquipmentId == m.Definition.Id))).ToImmutableArray();

    public IndustryEngine(IndustrySetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        Rules.Array(setup.Recipes); Rules.Array(setup.Equipment); Rules.Array(setup.Budgets); Rules.Array(setup.Cohorts);
        Rules.Unique(setup.Recipes, r => r.Id); Rules.Unique(setup.Equipment, m => m.Definition.Id);
        Rules.Unique(setup.Budgets, b => b.Id); Rules.Unique(setup.Cohorts, c => c.Id);
        foreach (var b in setup.Budgets)
        {
            Rules.Require(Enum.IsDefined(b.Kind) && b.Limit >= 0, "Invalid resource budget.");
            budgets.Add(b.Id, b); consumed.Add(b.Id, 0);
        }
        foreach (var r in setup.Recipes)
        {
            Rules.Recipe(r);
            foreach (var demand in r.Resources)
                Rules.Require(budgets.TryGetValue(demand.BudgetId, out var budget) && budget.Kind == demand.Kind, "Recipe references absent or mismatched budget.");
            Rules.Require(!r.Labor.IsEmpty, "Every process requires explicit qualified labor.");
            if (r.Kind == ProcessKind.Repair)
                Rules.Require(!r.Inputs.IsEmpty && r.Labor.Any(l => l.Qualification == Qualification.Technician), "Repair requires real spare materials and technicians.");
            if (r.Kind == ProcessKind.Construction)
                Rules.Require(!r.Inputs.IsEmpty, "Construction requires materials.");
            recipes.Add(r.Id, r);
        }
        foreach (var seed in setup.Equipment)
        {
            Rules.Equipment(seed.Definition);
            Rules.Require(Enum.IsDefined(seed.State) && seed.State != EquipmentState.Repair && seed.WorkHours >= 0, "Invalid initial equipment state.");
            Rules.Require(seed.State != EquipmentState.Operational || seed.WorkHours < seed.Definition.ServiceAfterWorkHours, "Operational equipment is already service due.");
            Rules.Require(seed.WorkHours < seed.Definition.BreakAfterWorkHours || seed.State is EquipmentState.Broken or EquipmentState.Retired, "Broken wear threshold requires broken state.");
            machines.Add(seed.Definition.Id, new Machine(seed, 0));
        }
        foreach (var c in setup.Cohorts) { Rules.Cohort(c); cohorts.Add(c.Id, c); cohortIds.Add(c.Id); }
        this.setup = setup;
    }

    private long FinancialValue(Machine m)
    {
        Int128 depreciation = (Int128)(Hour - m.InstalledAt) * m.Definition.DepreciationPerHour;
        return depreciation >= m.Definition.PurchaseValue ? 0 : checked(m.Definition.PurchaseValue - (long)depreciation);
    }

    public RunPlan PlanRun(RunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var blocked = ImmutableArray.CreateBuilder<Constraint>();
        void Block(string code, string detail) => blocked.Add(new(code, detail));
        try { ValidateRequest(request, Block); }
        catch (OverflowException) { Block("overflow", "Requested amount or completion hour exceeds Int64 range."); }
        catch (ArgumentException e) { Block("invalid", e.Message); }
        return new(Revision, request, blocked.ToImmutable());
    }

    private void ValidateRequest(RunRequest q, Action<string, string> block)
    {
        Rules.Id(q.Id); Rules.Id(q.RecipeId); Rules.Id(q.EquipmentId);
        Rules.Array(q.Inputs); Rules.Array(q.Labor);
        Rules.Require(q.Batches > 0, "Batch count must be positive.");
        if (usedIds.Contains(q.Id)) block("run.used", $"Job identifier {q.Id} was already committed.");
        if (!recipes.TryGetValue(q.RecipeId, out var r)) { block("recipe.missing", q.RecipeId); return; }
        long duration = Rules.Multiply(r.DurationHours, q.Batches);
        long end = checked(Hour + duration);
        long mass = Rules.Multiply(Rules.Sum(r.Outputs.Select(o => o.Grams)), q.Batches);
        foreach (var o in r.Outputs) _ = Rules.Multiply(o.Grams, q.Batches);
        if (r.Kind == ProcessKind.Construction)
        {
            Rules.Require(q.Construction is not null, "Construction requires equipment definition.");
            Rules.Equipment(q.Construction!);
            if (q.Construction!.Id != q.EquipmentId || q.Construction.Type != r.EquipmentType) block("construction.type", "Equipment identity/type does not match construction recipe.");
            if (machines.ContainsKey(q.EquipmentId) || jobs.Values.Any(j => j.Request.EquipmentId == q.EquipmentId)) block("equipment.exists", q.EquipmentId);
        }
        else
        {
            Rules.Require(q.Construction is null, "Only construction accepts new equipment.");
            if (!machines.TryGetValue(q.EquipmentId, out var m)) block("equipment.missing", q.EquipmentId);
            else
            {
                if (m.Definition.Type != r.EquipmentType) block("equipment.type", $"Requires {r.EquipmentType}.");
                var active = jobs.Values.Where(j => j.Request.EquipmentId == q.EquipmentId).ToArray();
                if (r.Kind == ProcessKind.Repair)
                {
                    if (active.Length != 0) block("equipment.busy", "Repair requires all slots idle.");
                    if (m.State is EquipmentState.Repair or EquipmentState.Retired) block("equipment.state", m.State.ToString());
                    if (q.Batches != 1) block("repair.batches", "Repair is one timed service operation.");
                }
                else
                {
                    if (m.State != EquipmentState.Operational) block("equipment.state", m.State.ToString());
                    if (active.Length >= m.Definition.Slots) block("equipment.slots", "All machine slots are occupied.");
                    long scheduledWear = Rules.Sum(active.Where(j => j.Recipe.Kind is ProcessKind.Production or ProcessKind.Extraction)
                        .Select(j => j.Receipt.CompletesAt - Hour));
                    if ((Int128)m.WorkHours + scheduledWear + duration > m.Definition.BreakAfterWorkHours)
                        block("equipment.wear", "Reserved work would exceed safe lifetime; repair is required.");
                }
                if (mass > m.Definition.CapacityGramsPerRun) block("equipment.capacity", $"Run mass {mass} exceeds {m.Definition.CapacityGramsPerRun} grams.");
            }
        }
        Rules.Unique(q.Inputs, x => x.Id);
        foreach (var a in q.Inputs)
        {
            Rules.Id(a.LotId); Rules.Id(a.Material); Rules.Quality(a.Quality);
            Rules.Require(a.Grams > 0, "Allocation mass must be positive.");
            if (allocations.Contains(a.Id)) block("input.used", $"Allocation {a.Id} was already consumed.");
            var ingredient = r.Inputs.FirstOrDefault(i => i.Material == a.Material);
            if (ingredient is null) { block("input.unexpected", a.Material); continue; }
            foreach (var spec in ingredient.Quality)
            {
                var value = a.Quality.FirstOrDefault(v => v.Attribute == spec.Attribute);
                if (value is null || value.Value < spec.Minimum || value.Value > spec.Maximum)
                    block("input.quality", $"Lot {a.LotId}: {spec.Attribute} must be in [{spec.Minimum},{spec.Maximum}].");
            }
        }
        foreach (var i in r.Inputs)
        {
            long wanted = Rules.Multiply(i.Grams, q.Batches);
            long supplied = Rules.Sum(q.Inputs.Where(a => a.Material == i.Material).Select(a => a.Grams));
            if (supplied != wanted) block("input.mass", $"{i.Material}: requires exactly {wanted} g, supplied {supplied} g.");
        }
        foreach (var d in r.Resources)
        {
            long amount = Rules.Multiply(d.Amount, q.Batches);
            if ((Int128)consumed[d.BudgetId] + amount > budgets[d.BudgetId].Limit)
                block("resource." + d.Kind, $"{d.BudgetId}: requires {amount}, remaining {budgets[d.BudgetId].Limit - consumed[d.BudgetId]}.");
        }
        Rules.Unique(q.Labor, l => l.CohortId);
        foreach (var a in q.Labor)
        {
            Rules.Require(a.People > 0 && Enum.IsDefined(a.Qualification), "Invalid labor allocation.");
            if (!cohorts.TryGetValue(a.CohortId, out var c)) { block("labor.cohort", a.CohortId); continue; }
            if (c.Qualification != a.Qualification) block("labor.qualification", a.CohortId);
            if (c.ContractStartsAt > Hour || c.ContractEndsAt < end) block("labor.contract", $"{c.Id}: contract must cover [{Hour},{end}).");
            int busy = jobs.Values.SelectMany(j => j.Request.Labor).Where(l => l.CohortId == c.Id).Sum(l => l.People);
            int studying = training.Values.Where(t => t.Request.CohortId == c.Id).Sum(t => t.Request.People);
            if ((long)busy + studying + a.People > c.People) block("labor.capacity", $"{c.Id}: {c.People - busy - studying} people available throughout the run.");
            if (!r.Labor.Any(l => l.Qualification == a.Qualification)) block("labor.unexpected", a.Qualification.ToString());
        }
        foreach (var demand in r.Labor)
        {
            // Batches are sequential: duration scales, required simultaneous headcount does not.
            long supplied = Rules.Sum(q.Labor.Where(a => a.Qualification == demand.Qualification).Select(a => (long)a.People));
            if (supplied != demand.People) block("labor.required", $"{demand.Qualification}: requires exactly {demand.People} people; supplied {supplied}.");
        }
    }

    public RunReceipt Commit(RunPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Revision != Revision) throw new InvalidOperationException("Stale plan; replan after any state mutation.");
        var verified = PlanRun(plan.Request);
        if (!verified.CanCommit) throw new InvalidOperationException(string.Join("; ", verified.Blocked.Select(b => b.Code + ": " + b.Detail)));
        var q = plan.Request;
        var r = recipes[q.RecipeId];
        var receipt = new RunReceipt(q.Id, Hour, checked(Hour + Rules.Multiply(r.DurationHours, q.Batches)));
        // Everything capable of rejecting a command has been computed before this mutation boundary.
        foreach (var a in q.Inputs) allocations.Add(a.Id);
        foreach (var d in r.Resources) consumed[d.BudgetId] = checked(consumed[d.BudgetId] + Rules.Multiply(d.Amount, q.Batches));
        usedIds.Add(q.Id);
        jobs.Add(q.Id, new(q, r, receipt));
        if (r.Kind == ProcessKind.Repair) machines[q.EquipmentId].State = EquipmentState.Repair;
        events.Add(new(IndustryEventKind.Commit, Run: q));
        return receipt;
    }

    /// <summary>Completes jobs in (completion hour, ordinal job ID) order; no output exists earlier.</summary>
    public ImmutableArray<OutputIntent> AdvanceTo(long hour)
    {
        Rules.Require(hour >= Hour, "Time cannot move backwards.");
        int before = outputs.Count;
        // Merge process and training completion times so graduated people exist only at their true completion time.
        var times = jobs.Values.Select(j => j.Receipt.CompletesAt).Concat(training.Values.Select(t => t.CompletesAt))
            .Where(t => t <= hour).Distinct().Order().ToArray();
        foreach (long time in times)
        {
            AccrueWorkTo(time);
            foreach (var j in jobs.Values.Where(j => j.Receipt.CompletesAt == time).OrderBy(j => j.Request.Id, StringComparer.Ordinal).ToArray())
                Complete(j);
            foreach (var t in training.Values.Where(t => t.CompletesAt == time).OrderBy(t => t.Request.Id, StringComparer.Ordinal).ToArray())
            {
                var source = cohorts[t.Request.CohortId];
                int remaining = source.People - t.Request.People;
                if (remaining == 0) cohorts.Remove(source.Id); else cohorts[source.Id] = source with { People = remaining };
                cohorts.Add(t.Request.GraduateCohortId, new(t.Request.GraduateCohortId, t.Request.Target,
                    t.Request.People, time, source.ContractEndsAt));
                training.Remove(t.Request.Id);
            }
        }
        AccrueWorkTo(hour);
        events.Add(new(IndustryEventKind.Advance, Hour: hour));
        return outputs.Skip(before).ToImmutableArray();
    }

    private void AccrueWorkTo(long hour)
    {
        foreach (var m in machines.Values)
        {
            int slotsWorking = jobs.Values.Count(j => j.Request.EquipmentId == m.Definition.Id &&
                j.Recipe.Kind is ProcessKind.Production or ProcessKind.Extraction);
            m.WorkHours = checked(m.WorkHours + Rules.Multiply(hour - Hour, slotsWorking));
            if (slotsWorking > 0)
            {
                if (m.WorkHours >= m.Definition.BreakAfterWorkHours) m.State = EquipmentState.Broken;
                else if (m.WorkHours >= m.Definition.ServiceAfterWorkHours) m.State = EquipmentState.ServiceDue;
            }
        }
        Hour = hour;
    }

    private void Complete(Job j)
    {
        var q = j.Request;
        if (j.Recipe.Kind == ProcessKind.Construction)
            machines.Add(q.EquipmentId, new(new(q.Construction!, EquipmentState.Standby), Hour));
        else
        {
            var m = machines[q.EquipmentId];
            if (j.Recipe.Kind == ProcessKind.Repair) { m.WorkHours = 0; m.State = EquipmentState.Standby; }
        }
        var provenance = q.Inputs.Select(a => a.LotId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
        for (int i = 0; i < j.Recipe.Outputs.Length; i++)
        {
            var o = j.Recipe.Outputs[i];
            outputs.Add(new($"{q.Id}/{i}", q.Id, o.Material, Rules.Multiply(o.Grams, q.Batches), o.Kind, o.Quality, provenance, Hour));
        }
        jobs.Remove(q.Id);
    }

    public void SetEquipmentState(string equipmentId, EquipmentState state)
    {
        if (!machines.TryGetValue(equipmentId, out var m)) throw new ArgumentException("Unknown equipment.");
        Rules.Require(!jobs.Values.Any(j => j.Request.EquipmentId == equipmentId), "Equipment is busy.");
        Rules.Require(m.State != EquipmentState.Retired && state is EquipmentState.Operational or EquipmentState.Standby or EquipmentState.Broken or EquipmentState.Retired, "Invalid equipment transition.");
        if (state is EquipmentState.Operational or EquipmentState.Standby)
            Rules.Require(m.State is EquipmentState.Operational or EquipmentState.Standby && m.WorkHours < m.Definition.ServiceAfterWorkHours, "Service due/broken equipment requires timed repair.");
        m.State = state;
        events.Add(new(IndustryEventKind.EquipmentState, EquipmentId: equipmentId, State: state));
    }

    public void Hire(Cohort contract)
    {
        Rules.Cohort(contract);
        Rules.Require(contract.ContractStartsAt >= Hour && !cohortIds.Contains(contract.Id), "Hiring requires a new contract/cohort identifier, not an overwrite.");
        cohorts.Add(contract.Id, contract); cohortIds.Add(contract.Id);
        events.Add(new(IndustryEventKind.Hire, Hire: contract));
    }

    public void StartTraining(TrainingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Rules.Id(request.Id); Rules.Id(request.CohortId); Rules.Id(request.GraduateCohortId);
        Rules.Require(!usedIds.Contains(request.Id) && !cohortIds.Contains(request.GraduateCohortId), "Training or graduate ID already used.");
        Rules.Require(Enum.IsDefined(request.Target) && request.People > 0 && request.DurationHours > 0, "Training requires people and positive duration.");
        Rules.Require(cohorts.TryGetValue(request.CohortId, out var c), "Unknown training cohort.");
        long end = checked(Hour + request.DurationHours);
        Rules.Require(c!.Qualification != request.Target && c.ContractStartsAt <= Hour && c.ContractEndsAt > end, "Invalid qualification or training contract window.");
        long busy = Rules.Sum(jobs.Values.SelectMany(j => j.Request.Labor).Where(l => l.CohortId == c.Id).Select(l => (long)l.People));
        long studying = Rules.Sum(training.Values.Where(t => t.Request.CohortId == c.Id).Select(t => (long)t.Request.People));
        Rules.Require((Int128)busy + studying + request.People <= c.People, "People are already allocated to labor or training.");
        training.Add(request.Id, new(request, Hour, end)); usedIds.Add(request.Id); cohortIds.Add(request.GraduateCohortId);
        events.Add(new(IndustryEventKind.Train, Training: request));
    }

    public IndustryState ExportState() => new(setup, events.ToImmutableArray());
    public static IndustryEngine Restore(IndustryState state)
    {
        ArgumentNullException.ThrowIfNull(state); Rules.Array(state.Events);
        var engine = new IndustryEngine(state.Setup);
        foreach (var e in state.Events)
        {
            switch (e.Kind)
            {
                case IndustryEventKind.Commit: engine.Commit(engine.PlanRun(e.Run ?? throw new ArgumentException("Missing run event."))); break;
                case IndustryEventKind.Advance: engine.AdvanceTo(e.Hour); break;
                case IndustryEventKind.EquipmentState: engine.SetEquipmentState(e.EquipmentId ?? throw new ArgumentException("Missing equipment event."), e.State); break;
                case IndustryEventKind.Hire: engine.Hire(e.Hire ?? throw new ArgumentException("Missing hiring event.")); break;
                case IndustryEventKind.Train: engine.StartTraining(e.Training ?? throw new ArgumentException("Missing training event.")); break;
                default: throw new ArgumentException("Unknown industry event.");
            }
            // Reject surplus fields too, rather than silently normalizing tampered state.
            Rules.Require(engine.events[^1] == e, "Non-canonical industry event.");
        }
        return engine;
    }
}
