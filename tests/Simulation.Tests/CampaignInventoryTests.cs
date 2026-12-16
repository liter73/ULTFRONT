using Ultfront.Simulation.Inventory;
using Ultfront.Simulation.Primitives;
using Xunit;

namespace Ultfront.Simulation.Tests;

public sealed class CampaignInventoryTests
{
    private static InventorySetup Setup(long outputCapacity = 100) => new(
        [new("ore", "Ore", "g", 1), new("metal", "Metal", "g", 1)],
        [new(new(1), "Input", new(1), new(1), 100),
         new(new(2), "Output", new(1), new(1), outputCapacity),
         new(new(3), "Remote", new(2), new(2), 100)],
        [new(new(1), "ore", 100, "opening evidence")]);
    private static CampaignOperationContext Context(long id, params long[] owners) =>
        new(new(id), default, "campaign coordinator", Array.AsReadOnly(owners.Select(n => new Id<OrganizationTag>(n)).ToArray()));
    private static void Accept(InventoryBook b, long id, CampaignInventoryOperation op, params long[] owners) =>
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(op, Context(id, owners.Length == 0 ? [1] : owners)).Status);
    private static BeginProduction Plan(long grams = 60, long loss = 10) => new("job-1", [new(1)], [],
        [new("metal", grams, new(2), new("batch-1", "spec-v1", "passed"))], loss, new("smelt-v1", "production evidence"));
    private static InventoryBook Prepared(long capacity = 100)
    {
        var b = new InventoryBook(Setup(capacity)); b.EnableCampaign();
        Accept(b, 1, new CampaignStockAction(new ReserveStock(new(1), new(1), 70, "production")));
        return b;
    }
    private static byte[] Canonical(InventoryBook b, bool campaign = true)
    {
        using var s = new MemoryStream(); using var w = new BinaryWriter(s);
        if (campaign) b.WriteCampaignCanonical(w); else b.WriteCanonical(w);
        w.Flush(); return s.ToArray();
    }
    [Fact] public void ConsumedInputsRemainInEscrowUntilEvidenceBackedCompletion()
    {
        var b = Prepared(); Accept(b, 2, Plan());
        var state = b.ExportState();
        Assert.Equal(30, Assert.Single(state.Inventory.Lots).Quantity);
        Assert.Equal(70, Assert.Single(state.Production).InputGrams);
        Assert.Equal(ReservationState.Consumed, Assert.Single(state.Inventory.Reservations).State);
        Assert.Empty(state.Metadata);
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(state)));
        Accept(b, 3, new CompleteProduction("job-1"));
        state = b.ExportState();
        Assert.Equal(90, state.Inventory.Lots.Sum(l => l.Quantity));
        Assert.Equal(10, Assert.Single(state.Production).LossGrams);
        Assert.Equal("spec-v1", Assert.Single(state.Metadata).Batch.Specification);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(new CompleteProduction("job-1"), Context(4, 1)).Status);
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(state)));
    }
    [Fact] public void OutputCapacityIsReservedAndFailedPlansAreAtomic()
    {
        var b = Prepared(59); var before = Canonical(b);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(Plan(), Context(2, 1)).Status);
        Assert.Equal(before, Canonical(b));
        b = Prepared(60); Accept(b, 2, Plan());
        Accept(b, 3, new CampaignStockAction(new ReserveStock(new(2), new(1), 30, "handling")));
        Accept(b, 4, new CampaignStockAction(new DispatchStock(new(2))));
        before = Canonical(b);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(new CampaignStockAction(new ReceiveStock(new(2), new(2))), Context(5, 1)).Status);
        Assert.Equal(before, Canonical(b));
        Accept(b, 6, new CompleteProduction("job-1"));
        Assert.Equal(60, b.Snapshot().Warehouses.Single(w => w.Definition.Id.Value == 2).UsedGrams);
    }
    [Fact] public void TransitAndOwnershipRequireBothExplicitAuthorityAndCapacity()
    {
        var b = new InventoryBook(Setup()); b.EnableCampaign();
        Accept(b, 1, new CampaignStockAction(new ReserveStock(new(1), new(1), 40, "transport")));
        Accept(b, 2, new CampaignStockAction(new DispatchStock(new(1))));
        var before = Canonical(b);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(new TransferStockOwnership(new(2), new(2), "sale"), Context(3, 1)).Status);
        Assert.Equal(before, Canonical(b));
        Accept(b, 4, new TransferStockOwnership(new(2), new(2), "sale"), 1, 2);
        Accept(b, 5, new BeginStockTransit(new(2), new(3), new(3), "shipment"), 2, 3);
        before = Canonical(b);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(new CampaignStockAction(new WriteOffStock(new(2), 1, "loss")), Context(6, 2)).Status);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(new CompleteStockTransit(new(2), "arrival"), Context(7, 2)).Status);
        Assert.Equal(before, Canonical(b));
        Accept(b, 8, new CompleteStockTransit(new(2), "arrival"), 2, 3);
        var lot = b.Snapshot().Lots.Single(l => l.Id.Value == 2);
        Assert.Equal(2, lot.Site.Value); Assert.Equal(2, lot.Owner.Value); Assert.Equal(3, lot.Warehouse!.Value.Value);
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(b.ExportState())));
    }
    [Fact] public void FiniteDepositEvidenceAndAbortLossConserveMass()
    {
        var b = new InventoryBook(Setup());
        b.EnableCampaign([new("deposit", "ore", new(1), new(1), 80, "survey")]);
        var plan = Plan(60, 20) with { Inputs = [], Extractions = [new("deposit", 80, "extraction-1")] };
        Accept(b, 1, plan);
        Assert.Equal(0, Assert.Single(b.ExportState().Deposits).RemainingGrams);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(plan with { Job = "job-2" }, Context(2, 1)).Status);
        Accept(b, 3, new AbortProduction("job-1", "failed batch disposed"));
        Assert.Equal(100, b.Snapshot().Lots.Sum(l => l.Quantity));
        Assert.Equal(ProductionState.Aborted, Assert.Single(b.ExportState().Production).State);
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(b.ExportState())));
    }
    [Fact] public void RestoreRejectsTamperedBalancesCountersHistoryAndEvidence()
    {
        var b = Prepared(); Accept(b, 2, Plan()); var s = b.ExportState();
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { NextLot = 77 }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Inventory = s.Inventory with { Lots = [s.Inventory.Lots[0] with { Quantity = 31 }] } }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Inventory = s.Inventory with { Reservations = [s.Inventory.Reservations[0] with { State = ReservationState.Active }] } }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Inventory = s.Inventory with { History = [] } }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Production = [s.Production[0] with { InputGrams = 71 }] }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Opening = s.Opening with { Stock = [s.Opening.Stock[0] with { Source = "forged" }] } }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { CampaignHistory = [] }));
    }
    [Fact] public void LegacyCanonicalIsUnaffectedByUnusedCampaignExtensionAndRestores()
    {
        var a = new InventoryBook(Setup()); var bytes = Canonical(a, false);
        var b = InventoryBook.Restore(a.ExportState()); Assert.Equal(bytes, Canonical(b, false));
        b.EnableCampaign(); Assert.Equal(bytes, Canonical(b, false));
        Assert.NotEqual(Canonical(a), Canonical(b));
        Assert.Equal(InventoryStatus.Invalid, b.Apply(new WriteOffStock(new(1), 1, "bypass"), default, new(1)).Status);
        Assert.Equal(bytes, Canonical(b, false));
        var result = a.Apply(new ReserveStock(new(1), new(1), 20, "legacy"), default, new(1));
        Assert.Equal(InventoryStatus.Accepted, result.Status);
        Assert.Equal(Canonical(a, false), Canonical(InventoryBook.Restore(a.ExportState()), false));
    }
    [Fact] public void CampaignTimeIsExactMonotonicAndRejectedCallsDoNotConsumeIds()
    {
        var b = Prepared();
        var time = new SimInstant(long.MaxValue - 1);
        var context = Context(2, 1) with { Time = time };
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(Plan(), context).Status);
        var before = Canonical(b);
        Assert.Equal(InventoryStatus.Invalid, b.ApplyCampaign(new CompleteProduction("job-1"), Context(3, 1)).Status);
        Assert.Equal(before, Canonical(b));
        var completion = Context(3, 1) with { Time = new(long.MaxValue) };
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(new CompleteProduction("job-1"), completion).Status);
        var state = b.ExportState();
        Assert.Equal(long.MaxValue, state.Transactions[^1].Time.Hour);
        Assert.Equal(long.MaxValue - 1, state.CampaignHistory[^2].Time.Hour);
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(state)));
    }

    [Fact] public void CampaignTimeCannotPrecedeLegacyBoundaryButLegacyContractIsUnchanged()
    {
        var b = new InventoryBook(Setup());
        Assert.Equal(InventoryStatus.Accepted, b.Apply(new ReserveStock(new(1), new(1), 70, "production"), new(50), new(1)).Status);
        b.EnableCampaign();
        var before = Canonical(b);
        Assert.Equal(InventoryStatus.Invalid, b.ApplyCampaign(Plan(), Context(2, 1) with { Time = new(49) }).Status);
        Assert.Equal(before, Canonical(b));
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(Plan(), Context(2, 1) with { Time = new(50) }).Status);
    }

    [Fact] public void RestoreRejectsBackdatedCampaignEvenWithMatchingRedundantEvidence()
    {
        var b = new InventoryBook(Setup()); b.EnableCampaign();
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(
            new CampaignStockAction(new ReserveStock(new(1), new(1), 70, "production")),
            Context(1, 1) with { Time = new(10) }).Status);
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(Plan(), Context(2, 1) with { Time = new(11) }).Status);
        var s = b.ExportState();
        var backdated = new SimInstant(9);
        var changed = s.Transactions[1] with { Time = backdated, Context = s.Transactions[1].Context! with { Time = backdated } };
        var forged = s with
        {
            Transactions = [s.Transactions[0], changed],
            Inventory = s.Inventory with { History = s.Inventory.History.Select(h => h.Command == new Id<CommandTag>(2) ? h with { Time = backdated } : h).ToArray() },
            CampaignHistory = s.CampaignHistory.Select(h => h.Command == new Id<CommandTag>(2) ? h with { Time = backdated } : h).ToArray()
        };
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(forged));
    }

    [Fact] public void CommandReuseIncludingLegacyIdsRejectsWithoutMutation()
    {
        var b = new InventoryBook(Setup());
        Assert.Equal(InventoryStatus.Accepted, b.Apply(new ReserveStock(new(1), new(1), 70, "production"), default, new(41)).Status);
        b.EnableCampaign();
        var before = Canonical(b);
        Assert.Equal(InventoryStatus.Invalid, b.ApplyCampaign(Plan(), Context(41, 1)).Status);
        Assert.Equal(before, Canonical(b));
        Accept(b, 42, Plan());
        before = Canonical(b);
        Assert.Equal(InventoryStatus.Invalid, b.ApplyCampaign(new CompleteProduction("job-1"), Context(42, 1)).Status);
        Assert.Equal(before, Canonical(b));
    }

    [Fact] public void RestoreRejectsReusedCommandsInvalidPlansAndDepositEvidence()
    {
        var b = Prepared(); Accept(b, 2, Plan());
        var s = b.ExportState();
        var repeated = s.Transactions[1] with { Command = new(1), Context = Context(1, 1) };
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Transactions = [s.Transactions[0], repeated] }));
        var mint = s.Transactions[1] with { Campaign = Plan(71, 0) };
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Transactions = [s.Transactions[0], mint] }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Production = [s.Production[0] with { State = ProductionState.Completed }] }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Inventory = s.Inventory with { History = [s.Inventory.History[0] with { Time = new(1) }] } }));
        b = new InventoryBook(Setup());
        b.EnableCampaign([new("deposit", "ore", new(1), new(1), 80, "survey")]);
        Accept(b, 1, Plan(60, 20) with { Inputs = [], Extractions = [new("deposit", 80, "extraction-1")] });
        s = b.ExportState();
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { Deposits = [s.Deposits[0] with { RemainingGrams = 1 }] }));
        Assert.Throws<ArgumentException>(() => InventoryBook.Restore(s with { InitialDeposits = [s.InitialDeposits[0] with { InitialEvidence = "forged survey" }] }));
    }

    [Fact] public void MultipleReservationsOnOneLotConserveMassAndCannotBeConsumedTwice()
    {
        var b = Prepared();
        Accept(b, 2, new CampaignStockAction(new ReserveStock(new(2), new(1), 30, "second input")));
        Accept(b, 3, Plan(90, 10) with { Inputs = [new(1), new(2)] });
        Assert.Equal(0, Assert.Single(b.Snapshot().Lots).Quantity);
        Assert.All(b.Snapshot().Reservations, r => Assert.Equal(ReservationState.Consumed, r.State));
        var before = Canonical(b);
        Assert.Equal(InventoryStatus.Invalid, b.ApplyCampaign(Plan() with { Job = "another-job" }, Context(4, 1)).Status);
        Assert.Equal(before, Canonical(b));
        Accept(b, 5, new CompleteProduction("job-1"));
        Assert.Equal(90, b.Snapshot().Lots.Sum(l => l.Quantity));
        Assert.Equal(Canonical(b), Canonical(InventoryBook.Restore(b.ExportState())));
    }

    [Fact] public void ExportAndContextCollectionsCannotMutateTheBook()
    {
        var b = Prepared();
        var owners = new[] { new Id<OrganizationTag>(1) };
        var inputs = new[] { new Id<ReservationTag>(1) };
        Assert.Equal(InventoryStatus.Accepted, b.ApplyCampaign(Plan() with { Inputs = inputs }, Context(2, 1) with { AuthorizedOwners = owners }).Status);
        var before = Canonical(b);
        owners[0] = new(99); inputs[0] = new(99);
        var state = b.ExportState();
        Assert.Throws<NotSupportedException>(() => ((IList<InventoryTransaction>)state.Transactions).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<Id<OrganizationTag>>)state.Transactions[^1].Context!.AuthorizedOwners).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<StockLot>)state.Inventory.Lots).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<ConsumedStock>)state.Production[0].Consumed).Clear());
        Assert.Equal(before, Canonical(b));
        var restored = InventoryBook.Restore(state);
        Accept(restored, 3, new CompleteProduction("job-1"));
        Assert.Equal(before, Canonical(b));
    }

    [Fact] public void InvalidProductionCannotMintAndCallerCollectionsAreFrozen()
    {
        var b = Prepared(); var before = Canonical(b);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(Plan(71, 0), Context(2, 1)).Status);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(Plan() with { Provenance = new("", "") }, Context(3, 1)).Status);
        Assert.NotEqual(InventoryStatus.Accepted, b.ApplyCampaign(Plan() with { Inputs = [] }, Context(4, 1)).Status);
        Assert.Equal(before, Canonical(b));
        var outputs = Plan().Outputs.ToArray(); Accept(b, 5, Plan() with { Outputs = outputs });
        outputs[0] = outputs[0] with { Grams = 1000 };
        Assert.Equal(60, Assert.Single(b.ExportState().Production).Outputs[0].Grams);
        Assert.Throws<NotSupportedException>(() => ((IList<ProductionOutput>)b.ExportState().Production[0].Outputs).Clear());
    }
}
