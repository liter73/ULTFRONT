using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;

namespace Ultfront.Simulation.Industry;

public enum Qualification { General, Operator, Technician }
public enum EquipmentState { Operational, Standby, ServiceDue, Repair, Broken, Retired }
public enum ProcessKind { Production, Extraction, Repair, Construction }
public enum OutputKind { Product, Byproduct, Waste, Installed }
public enum ResourceKind { EnergyJoules, WaterGrams, EmissionGrams, DepositGrams }

public sealed record QualityRange(string Attribute, int Minimum, int Maximum);
public sealed record QualityValue(string Attribute, int Value);
public sealed record Ingredient(string Material, long Grams, ImmutableArray<QualityRange> Quality);
public sealed record Yield(string Material, long Grams, OutputKind Kind, ImmutableArray<QualityValue> Quality);
public sealed record ResourceDemand(string BudgetId, ResourceKind Kind, long Amount);
public sealed record LaborDemand(Qualification Qualification, int People);
/// <summary>Amounts are per batch; duration is positive integral simulation hours. All material, including waste, is accounted for.</summary>
public sealed record Recipe(string Id, ProcessKind Kind, string EquipmentType, long DurationHours,
    ImmutableArray<Ingredient> Inputs, ImmutableArray<Yield> Outputs,
    ImmutableArray<ResourceDemand> Resources, ImmutableArray<LaborDemand> Labor);
/// <summary>A unique inventory escrow token. LotId is provenance, not a second warehouse.</summary>
public sealed record InputAllocation(string Id, string LotId, string Material, long Grams, ImmutableArray<QualityValue> Quality);
public sealed record LaborAllocation(string CohortId, Qualification Qualification, int People);
public sealed record ResourceBudget(string Id, ResourceKind Kind, long Limit);
public sealed record EquipmentDefinition(string Id, string Type, int Slots, long CapacityGramsPerRun,
    long ServiceAfterWorkHours, long BreakAfterWorkHours, long PurchaseValue, long DepreciationPerHour);
public sealed record EquipmentSeed(EquipmentDefinition Definition, EquipmentState State, long WorkHours = 0);
public sealed record Cohort(string Id, Qualification Qualification, int People, long ContractStartsAt, long ContractEndsAt);
public sealed record IndustrySetup(ImmutableArray<Recipe> Recipes, ImmutableArray<EquipmentSeed> Equipment,
    ImmutableArray<ResourceBudget> Budgets, ImmutableArray<Cohort> Cohorts);
/// <summary>Construction supplies a new equipment definition; other jobs identify existing EquipmentId.</summary>
public sealed record RunRequest(string Id, string RecipeId, string EquipmentId, long Batches,
    ImmutableArray<InputAllocation> Inputs, ImmutableArray<LaborAllocation> Labor,
    EquipmentDefinition? Construction = null);
public sealed record Constraint(string Code, string Detail);
public sealed record RunPlan(long Revision, RunRequest Request, ImmutableArray<Constraint> Blocked)
{
    public bool CanCommit => Blocked.IsEmpty;
}
public sealed record RunReceipt(string Id, long StartedAt, long CompletesAt);
public sealed record OutputIntent(string Id, string RunId, string Material, long Grams, OutputKind Kind,
    ImmutableArray<QualityValue> Quality, ImmutableArray<string> InputLotIds, long AvailableAt);
public sealed record EquipmentView(EquipmentDefinition Definition, EquipmentState State, long WorkHours,
    long FinancialValue, int OccupiedSlots);
public sealed record ResourceUsage(ResourceBudget Budget, long Consumed);
public sealed record TrainingRequest(string Id, string CohortId, string GraduateCohortId, int People,
    Qualification Target, long DurationHours);
public sealed record TrainingView(TrainingRequest Request, long StartedAt, long CompletesAt);
public enum IndustryEventKind { Commit, Advance, EquipmentState, Hire, Train }
/// <summary>Replayable immutable state. Restore revalidates every event; no mutable collections are exposed.</summary>
public sealed record IndustryEvent(IndustryEventKind Kind, RunRequest? Run = null, long Hour = 0,
    string? EquipmentId = null, EquipmentState State = EquipmentState.Standby, Cohort? Hire = null, TrainingRequest? Training = null);
public sealed record IndustryState(IndustrySetup Setup, ImmutableArray<IndustryEvent> Events);

internal static class Rules
{
    internal static void Require(bool value, string message)
    {
        if (!value) throw new ArgumentException(message);
    }
    internal static void Id(string value) => Require(!string.IsNullOrWhiteSpace(value), "Identifiers must not be empty.");
    internal static void Array<T>(ImmutableArray<T> values) => Require(!values.IsDefault && values.All(x => x is not null), "Collections must be initialized and contain no nulls.");
    internal static void Unique<T>(IEnumerable<T> items, Func<T, string> key)
    {
        var ids = items.Select(key).ToArray();
        foreach (var id in ids) Id(id);
        Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Length, "Duplicate identifier.");
    }
    internal static long Multiply(long a, long b) => checked((long)((Int128)a * b));
    internal static long Sum(IEnumerable<long> items)
    {
        Int128 total = 0;
        foreach (long n in items) total += n;
        return checked((long)total);
    }
    internal static void Equipment(EquipmentDefinition e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Id(e.Id); Id(e.Type);
        Require(e.Slots > 0 && e.CapacityGramsPerRun > 0 && e.ServiceAfterWorkHours > 0 &&
            e.BreakAfterWorkHours > e.ServiceAfterWorkHours && e.PurchaseValue >= 0 && e.DepreciationPerHour >= 0, "Invalid equipment definition.");
    }
    internal static void Quality(ImmutableArray<QualityValue> quality)
    {
        Array(quality); Unique(quality, x => x.Attribute);
        Require(quality.All(q => q.Value >= 0 && q.Value <= 10000), "Quality must be in basis points [0,10000].");
    }
    internal static void Recipe(Recipe r)
    {
        ArgumentNullException.ThrowIfNull(r); Id(r.Id); Id(r.EquipmentType);
        Array(r.Inputs); Array(r.Outputs); Array(r.Resources); Array(r.Labor);
        Require(Enum.IsDefined(r.Kind) && r.DurationHours > 0 && !r.Outputs.IsEmpty, "Invalid process or duration.");
        Unique(r.Inputs, x => x.Material);
        foreach (var input in r.Inputs)
        {
            Require(input.Grams > 0, "Input mass must be positive."); Array(input.Quality); Unique(input.Quality, q => q.Attribute);
            Require(input.Quality.All(q => q.Minimum >= 0 && q.Maximum <= 10000 && q.Minimum <= q.Maximum), "Invalid quality threshold.");
        }
        foreach (var output in r.Outputs)
        {
            Id(output.Material); Quality(output.Quality);
            Require(output.Grams > 0 && Enum.IsDefined(output.Kind), "Invalid yield.");
        }
        Unique(r.Resources, x => x.BudgetId);
        Require(r.Resources.All(x => Enum.IsDefined(x.Kind) && x.Amount > 0), "Invalid resource demand.");
        Require(r.Labor.All(x => Enum.IsDefined(x.Qualification) && x.People > 0) &&
            r.Labor.Select(x => x.Qualification).Distinct().Count() == r.Labor.Length, "Invalid labor demand.");
        long deposits = Sum(r.Resources.Where(x => x.Kind == ResourceKind.DepositGrams).Select(x => x.Amount));
        long water = Sum(r.Resources.Where(x => x.Kind == ResourceKind.WaterGrams).Select(x => x.Amount));
        Require((Int128)Sum(r.Inputs.Select(x => x.Grams)) + deposits + water == Sum(r.Outputs.Select(x => x.Grams)), "Recipe is not gram-balanced, including extracted deposits, process water and waste.");
        Require(r.Kind == ProcessKind.Extraction || deposits == 0, "Only extraction may consume deposits.");
        Require(r.Kind != ProcessKind.Extraction || deposits > 0, "Extraction requires a finite deposit budget.");
        Require(r.Kind == ProcessKind.Construction || r.Outputs.All(x => x.Kind != OutputKind.Installed), "Installed yields require construction.");
        Require(r.Kind != ProcessKind.Construction || r.Outputs.Any(x => x.Kind == OutputKind.Installed), "Construction must account for installed material.");
    }
    internal static void Cohort(Cohort c)
    {
        ArgumentNullException.ThrowIfNull(c); Id(c.Id);
        Require(Enum.IsDefined(c.Qualification) && c.People > 0 && c.ContractStartsAt >= 0 && c.ContractEndsAt > c.ContractStartsAt, "Invalid hiring contract.");
    }
}
