using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Inventory;

/// <summary>Authorization supplied by the trusted campaign coordinator, not a user command payload.</summary>
public sealed record CampaignOperationContext(Id<CommandTag> Command, SimInstant Time,
    string Authority, IReadOnlyList<Id<OrganizationTag>> AuthorizedOwners);
public sealed record DepositDefinition(string Id, string Product, Id<OrganizationTag> Owner,
    Id<SiteTag> Site, long InitialGrams, string InitialEvidence);
public sealed record DepositStock(DepositDefinition Definition, long RemainingGrams);
public sealed record DepositExtraction(string Deposit, long Grams, string Evidence);
public sealed record BatchSpecification(string Batch, string Specification, string Quality);
public sealed record ProductionOutput(string Product, long Grams, Id<WarehouseTag> Warehouse,
    BatchSpecification Batch);
public sealed record ProductionProvenance(string Process, string Evidence);
public abstract record CampaignInventoryOperation;
public sealed record CampaignStockAction(InventoryOperation Operation) : CampaignInventoryOperation;
public sealed record BeginProduction(string Job, IReadOnlyList<Id<ReservationTag>> Inputs,
    IReadOnlyList<DepositExtraction> Extractions, IReadOnlyList<ProductionOutput> Outputs,
    long LossGrams, ProductionProvenance Provenance) : CampaignInventoryOperation;
public sealed record CompleteProduction(string Job) : CampaignInventoryOperation;
public sealed record AbortProduction(string Job, string Reason) : CampaignInventoryOperation;
public sealed record TransferStockOwnership(Id<LotTag> Lot, Id<OrganizationTag> NewOwner,
    string Evidence) : CampaignInventoryOperation;
public sealed record BeginStockTransit(Id<LotTag> Lot, Id<WarehouseTag> Destination,
    Id<OrganizationTag> Carrier, string Evidence) : CampaignInventoryOperation;
public sealed record CompleteStockTransit(Id<LotTag> Lot, string Evidence) : CampaignInventoryOperation;
public enum ProductionState { InProgress, Completed, Aborted }
public sealed record ConsumedStock(Id<LotTag> Lot, Id<ReservationTag> Reservation, long Grams);
public sealed record ProductionEscrow(string Job, Id<OrganizationTag> Owner, Id<SiteTag> Site,
    long InputGrams, long LossGrams, IReadOnlyList<ConsumedStock> Consumed,
    IReadOnlyList<DepositExtraction> Extractions, IReadOnlyList<ProductionOutput> Outputs,
    ProductionProvenance Provenance, ProductionState State, IReadOnlyList<Id<LotTag>> CreatedLots);
public sealed record StockTransit(Id<LotTag> Lot, Id<SiteTag> From, Id<WarehouseTag> Destination,
    Id<OrganizationTag> Owner, Id<OrganizationTag> Carrier, long Grams, string Evidence, bool Completed);
public sealed record ProducedLotMetadata(Id<LotTag> Lot, string Job, BatchSpecification Batch);
public sealed record CampaignInventoryEntry(long Sequence, SimInstant Time, Id<CommandTag> Command,
    string Authority, string Kind, string Reference, long Grams, string Evidence);
public sealed record InventoryTransaction(SimInstant Time, Id<CommandTag> Command,
    InventoryOperation? Legacy, CampaignOperationContext? Context, CampaignInventoryOperation? Campaign);
/// <summary>Replayable state plus redundant physical evidence; Restore validates both, never trusts balances.</summary>
public sealed record InventoryState(int Version, InventorySetup Opening, bool CampaignEnabled,
    IReadOnlyList<DepositDefinition> InitialDeposits, IReadOnlyList<InventoryTransaction> Transactions,
    long NextLot, InventorySnapshot Inventory, IReadOnlyList<DepositStock> Deposits,
    IReadOnlyList<ProductionEscrow> Production, IReadOnlyList<StockTransit> Transit,
    IReadOnlyList<ProducedLotMetadata> Metadata, IReadOnlyList<CampaignInventoryEntry> CampaignHistory);
