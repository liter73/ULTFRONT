using System.Collections.Immutable;
using Ultfront.Simulation.Industry;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class IndustryTests
{
    private static readonly ImmutableArray<QualityRange> Specs = [new("purity", 8000, 10000)];
    private static readonly ImmutableArray<QualityValue> Good = [new("purity", 9000)];
    private static EquipmentDefinition Machine(string id = "mill", int slots = 2) => new(id, "mill", slots, 10000, 4, 20, 1000, 10);
    private static Recipe Production() => new("steel", ProcessKind.Production, "mill", 2,
        [new("ore", 80, Specs), new("coal", 20, [])],
        [new("steel", 85, OutputKind.Product, Good), new("slag", 25, OutputKind.Waste, [])],
        [new("energy", ResourceKind.EnergyJoules, 50), new("water", ResourceKind.WaterGrams, 10), new("air", ResourceKind.EmissionGrams, 5)],
        [new(Qualification.Operator, 1)]);
    private static IndustrySetup Setup() => new([Production(),
        new("repair", ProcessKind.Repair, "mill", 3, [new("spare", 10, [])], [new("spent-spare", 10, OutputKind.Waste, [])], [], [new(Qualification.Technician, 1)]),
        new("build", ProcessKind.Construction, "mill", 4, [new("frame", 100, [])], [new("frame", 100, OutputKind.Installed, [])], [], [new(Qualification.General, 1)]),
        new("mine", ProcessKind.Extraction, "mill", 1, [], [new("ore", 100, OutputKind.Product, Good)], [new("deposit", ResourceKind.DepositGrams, 100)], [new(Qualification.Operator, 1)])],
        [new(Machine(), EquipmentState.Operational)],
        [new("energy", ResourceKind.EnergyJoules, 1000), new("water", ResourceKind.WaterGrams, 1000), new("air", ResourceKind.EmissionGrams, 10), new("deposit", ResourceKind.DepositGrams, 100)],
        [new("operators", Qualification.Operator, 2, 0, 100), new("technicians", Qualification.Technician, 1, 0, 100), new("general", Qualification.General, 2, 0, 100)]);
    private static RunRequest Run(string id = "run") => new(id, "steel", "mill", 1,
        [new(id + "-ore", "lot-ore", "ore", 80, Good), new(id + "-coal", "lot-coal", "coal", 20, [])],
        [new("operators", Qualification.Operator, 1)]);
    private static void Commit(IndustryEngine e, RunRequest q)
    {
        var plan = e.PlanRun(q);
        Assert.True(plan.CanCommit, string.Join(";", plan.Blocked.Select(b => b.Detail)));
        e.Commit(plan);
    }
    [Fact] public void RecipesAreGramBalancedIncludingWaterDepositAndWaste()
    {
        var s = Setup();
        Assert.Throws<ArgumentException>(() => new IndustryEngine(s with { Recipes = [Production() with { Outputs = [new("steel", 100, OutputKind.Product, Good)] }] }));
        Assert.Throws<ArgumentException>(() => new IndustryEngine(s with { Recipes = [Production() with { DurationHours = 0 }] }));
        _ = new IndustryEngine(s);
    }
    [Theory] [InlineData(0)] [InlineData(1)]
    public void EveryInputIsAnIndependentBottleneck(int index)
    {
        var e = new IndustryEngine(Setup()); var q = Run();
        var a = q.Inputs.ToArray(); a[index] = a[index] with { Grams = a[index].Grams - 1 };
        Assert.Contains(e.PlanRun(q with { Inputs = [.. a] }).Blocked, b => b.Code == "input.mass");
        Assert.Empty(e.ActiveRuns); Assert.All(e.Resources, r => Assert.Equal(0, r.Consumed));
    }
    [Fact] public void QualityIsCheckedForEachInputLot()
    {
        var e = new IndustryEngine(Setup()); var q = Run();
        Assert.Contains(e.PlanRun(q with { Inputs = [q.Inputs[0] with { Quality = [new("purity", 7999)] }, q.Inputs[1]] }).Blocked, b => b.Code == "input.quality");
        Assert.Contains(e.PlanRun(q with { Inputs = [q.Inputs[0] with { Quality = [] }, q.Inputs[1]] }).Blocked, b => b.Code == "input.quality");
    }
    [Fact] public void OutputIsDelayedAndKeepsProvenanceAndExactMass()
    {
        var e = new IndustryEngine(Setup()); Commit(e, Run());
        Assert.Empty(e.CompletedOutputs); Assert.Empty(e.AdvanceTo(1));
        Assert.Equal(1, Assert.Single(e.Equipment).WorkHours);
        var result = e.AdvanceTo(2);
        Assert.Equal(110, result.Sum(o => o.Grams));
        Assert.All(result, o => { Assert.Equal(2, o.AvailableAt); Assert.Equal(new[] { "lot-coal", "lot-ore" }, o.InputLotIds); });
        Assert.Empty(e.AdvanceTo(2)); Assert.Empty(e.ActiveRuns);
    }
    [Fact] public void TokensLaborSlotsAndStalePlansCannotBeUsedTwice()
    {
        var e = new IndustryEngine(Setup()); var first = e.PlanRun(Run()); var stale = e.PlanRun(Run("two"));
        e.Commit(first);
        Assert.Throws<InvalidOperationException>(() => e.Commit(stale));
        Assert.Contains(e.PlanRun(Run("two") with { Inputs = Run().Inputs }).Blocked, b => b.Code == "input.used");
        Commit(e, Run("two"));
        var blocked = e.PlanRun(Run("three"));
        Assert.Contains(blocked.Blocked, b => b.Code == "labor.capacity");
        Assert.Contains(blocked.Blocked, b => b.Code == "equipment.slots");
        e.AdvanceTo(2);
        Assert.Equal(EquipmentState.ServiceDue, Assert.Single(e.Equipment).State);
    }
    [Fact] public void EachFiniteBudgetCanIndependentlyBlockProduction()
    {
        foreach (var id in new[] { "energy", "water", "air" })
        {
            var s = Setup();
            var e = new IndustryEngine(s with { Budgets = [.. s.Budgets.Select(b => b.Id == id ? b with { Limit = 0 } : b)] });
            Assert.Contains(e.PlanRun(Run()).Blocked, b => b.Code.StartsWith("resource.", StringComparison.Ordinal));
            Assert.All(e.Resources, r => Assert.Equal(0, r.Consumed));
        }
    }
    [Fact] public void DepositsAndEmissionAllowancesDepleteWithoutRefill()
    {
        var e = new IndustryEngine(Setup());
        RunRequest mine = new("dig", "mine", "mill", 1, [], [new("operators", Qualification.Operator, 1)]);
        Commit(e, mine); e.AdvanceTo(1);
        Assert.Contains(e.PlanRun(mine with { Id = "dig-again" }).Blocked, b => b.Code == "resource.DepositGrams");
        Commit(e, Run()); e.AdvanceTo(3);
        Commit(e, Run("second")); e.AdvanceTo(5);
        Assert.Equal(10, e.Resources.Single(r => r.Budget.Id == "air").Consumed);
        Assert.Contains(e.PlanRun(Run("third")).Blocked, b => b.Code == "resource.EmissionGrams");
    }
    [Fact] public void RepairConsumesSparePartsTakesTimeAndDoesNotRestoreFinancialValue()
    {
        var e = new IndustryEngine(Setup()); Commit(e, Run()); e.AdvanceTo(2); Commit(e, Run("two")); e.AdvanceTo(4);
        Assert.Equal(EquipmentState.ServiceDue, Assert.Single(e.Equipment).State);
        Assert.Contains(e.PlanRun(Run("three")).Blocked, b => b.Code == "equipment.state");
        RunRequest repair = new("service", "repair", "mill", 1, [new("spare-token", "spare-lot", "spare", 10, [])], [new("technicians", Qualification.Technician, 1)]);
        Commit(e, repair); Assert.Equal(EquipmentState.Repair, Assert.Single(e.Equipment).State);
        Assert.Throws<ArgumentException>(() => e.SetEquipmentState("mill", EquipmentState.Operational));
        e.AdvanceTo(6); Assert.Equal(EquipmentState.Repair, Assert.Single(e.Equipment).State);
        e.AdvanceTo(7); var machine = Assert.Single(e.Equipment);
        Assert.Equal(EquipmentState.Standby, machine.State); Assert.Equal(0, machine.WorkHours); Assert.Equal(930, machine.FinancialValue);
        e.SetEquipmentState("mill", EquipmentState.Operational);
    }
    [Fact] public void ConstructionRequiresAllocatedMaterialsAndCompletesOnlyAfterDuration()
    {
        var e = new IndustryEngine(Setup());
        RunRequest q = new("install", "build", "new", 1, [new("frame-token", "frame-lot", "frame", 100, [])], [new("general", Qualification.General, 1)], Machine("new"));
        Assert.Contains(e.PlanRun(q with { Inputs = [] }).Blocked, b => b.Code == "input.mass");
        Commit(e, q); e.AdvanceTo(3); Assert.Single(e.Equipment);
        var output = Assert.Single(e.AdvanceTo(4)); Assert.Equal(OutputKind.Installed, output.Kind);
        Assert.Equal(EquipmentState.Standby, e.Equipment.Single(m => m.Definition.Id == "new").State);
        Assert.Equal(1000, e.Equipment.Single(m => m.Definition.Id == "new").FinancialValue);
    }
    [Fact] public void TrainingConservesPeopleAndReservesTheirHourlyCapacity()
    {
        var e = new IndustryEngine(Setup());
        e.StartTraining(new("training", "operators", "graduates", 2, Qualification.Technician, 3));
        Assert.Contains(e.PlanRun(Run()).Blocked, b => b.Code == "labor.capacity");
        Assert.Equal(5, e.Workforce.Sum(c => c.People));
        e.AdvanceTo(2); Assert.DoesNotContain(e.Workforce, c => c.Id == "graduates");
        e.AdvanceTo(3); Assert.Equal(5, e.Workforce.Sum(c => c.People));
        Assert.Equal(Qualification.Technician, e.Workforce.Single(c => c.Id == "graduates").Qualification);
        Assert.DoesNotContain(e.Workforce, c => c.Id == "operators");
        e.Hire(new("new-contract", Qualification.Operator, 1, 3, 100));
        Assert.Equal(6, e.Workforce.Sum(c => c.People));
    }
    [Fact] public void RestoreContinuesIdenticallyAndRejectsInvalidHistory()
    {
        var original = new IndustryEngine(Setup()); Commit(original, Run()); original.AdvanceTo(1);
        var restored = IndustryEngine.Restore(original.ExportState());
        var a = original.AdvanceTo(2); var b = restored.AdvanceTo(2);
        Assert.Equal(a.Select(o => (o.Id, o.Grams, o.AvailableAt)), b.Select(o => (o.Id, o.Grams, o.AvailableAt)));
        Assert.Equal(original.Equipment, restored.Equipment);
        Assert.Equal(original.Resources, restored.Resources);
        Assert.Contains(restored.PlanRun(Run("other") with { Inputs = Run().Inputs }).Blocked, c => c.Code == "input.used");
        var state = original.ExportState();
        Assert.Throws<ArgumentException>(() => IndustryEngine.Restore(state with { Events = state.Events.Add(new(IndustryEventKind.Advance, Hour: -1)) }));
    }
    [Fact] public void OverflowAndMachineCapacityAreBlockedBeforeMutation()
    {
        var e = new IndustryEngine(Setup());
        Assert.Contains(e.PlanRun(Run() with { Batches = long.MaxValue }).Blocked, b => b.Code == "overflow");
        var s = Setup(); var small = Machine() with { CapacityGramsPerRun = 109 };
        var constrained = new IndustryEngine(s with { Equipment = [new(small, EquipmentState.Operational)] });
        Assert.Contains(constrained.PlanRun(Run()).Blocked, b => b.Code == "equipment.capacity");
        Assert.Empty(e.ActiveRuns);
    }
}
