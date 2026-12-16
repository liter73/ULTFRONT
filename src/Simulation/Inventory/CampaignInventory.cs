using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using System.Text.Json;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Inventory;

public sealed partial class InventoryBook
{
    private readonly InventorySetup openingSetup;
    private readonly List<InventoryTransaction> transactions = new();
    private bool campaignEnabled;
    private readonly SortedDictionary<string, DepositStock> deposits = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, ProductionEscrow> production = new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, StockTransit> transit = new();
    private readonly SortedDictionary<long, ProducedLotMetadata> metadata = new();
    private readonly List<CampaignInventoryEntry> campaignHistory = new();
    private static IReadOnlyList<T> Frozen<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
    private static InventorySetup CopySetup(InventorySetup setup) => new(Frozen(setup.Products), Frozen(setup.Warehouses), Frozen(setup.Stock));

    /// <summary>One-time finite deposit definition. There is no runtime replenishment API.</summary>
    public void EnableCampaign(IReadOnlyList<DepositDefinition>? initialDeposits = null)
    {
        if (campaignEnabled) throw new InvalidOperationException("Campaign already enabled.");
        var definitions = initialDeposits ?? [];
        if (definitions.Count > 4096) throw new ArgumentException("Too many deposits.");
        var pending = new SortedDictionary<string, DepositStock>(StringComparer.Ordinal);
        foreach (var d in definitions)
        {
            if (d is null || !Text(d.Id) || !Text(d.InitialEvidence) || d.Product is null ||
                !products.ContainsKey(d.Product) || !d.Owner.IsValid || !d.Site.IsValid || d.InitialGrams <= 0 ||
                !pending.TryAdd(d.Id, new(d, d.InitialGrams)))
                throw new ArgumentException("Deposits require unique IDs, product, owner, site, positive mass and initial evidence.");
        }
        foreach (var pair in pending) deposits.Add(pair.Key, pair.Value);
        campaignEnabled = true;
    }

    public InventoryState ExportState() => new(1, CopySetup(openingSetup), campaignEnabled,
        Frozen(deposits.Values.Select(d => d.Definition)), Frozen(transactions), nextLot, Snapshot(),
        Frozen(deposits.Values), Frozen(production.Values), Frozen(transit.Values), Frozen(metadata.Values), Frozen(campaignHistory));

    public static InventoryBook Restore(InventoryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            if (state.Version != 1 || state.Transactions.Count > 104096 || state.NextLot <= 0)
                throw new ArgumentException("Invalid inventory state version, counter or history size.");
            var book = new InventoryBook(state.Opening);
            bool enteredCampaign = false;
            var commands = new HashSet<long>();
            foreach (var t in state.Transactions)
            {
                InventoryResult result;
                if (t is null || !t.Command.IsValid) throw new ArgumentException("Invalid transaction.");
                if (t.Legacy is not null && t.Context is null && t.Campaign is null && !enteredCampaign)
                    result = book.Apply(t.Legacy, t.Time, t.Command);
                else if (t.Legacy is null && t.Context is not null && t.Campaign is not null && state.CampaignEnabled)
                {
                    if (!enteredCampaign) { book.EnableCampaign(state.InitialDeposits); enteredCampaign = true; }
                    if (t.Context.Command != t.Command || t.Context.Time != t.Time || !commands.Add(t.Command.Value) ||
                        book.transactions.Any(previous => previous.Command == t.Command))
                        throw new ArgumentException("Campaign transaction context or command collision.");
                    var context = CopyContext(t.Context);
                    var operation = CopyOperation(t.Campaign);
                    result = book.ApplyCampaignCore(operation, context);
                    if (result.Status == InventoryStatus.Accepted) book.transactions.Add(new(context.Time, context.Command, null, context, operation));
                }
                else throw new ArgumentException("Invalid transaction shape or order.");
                if (result.Status != InventoryStatus.Accepted) throw new ArgumentException("History cannot be replayed: " + result.Reason);
            }
            if (state.CampaignEnabled && !enteredCampaign) book.EnableCampaign(state.InitialDeposits);
            if (!state.CampaignEnabled && state.InitialDeposits.Count != 0) throw new ArgumentException("Legacy state contains deposits.");
            book.ValidateMass();
            if (!StateBytes(book.ExportState()).AsSpan().SequenceEqual(StateBytes(state)))
                throw new ArgumentException("State evidence, lots, reservations, counters or history disagree with replay.");
            return book;
        }
        catch (Exception e) when (e is OverflowException or InvalidOperationException or NullReferenceException or KeyNotFoundException)
        { throw new ArgumentException("Invalid inventory state.", nameof(state), e); }
    }

    /// <summary>Atomic single-writer transaction: execute on an isolated replay, then adopt only on success.</summary>
    public InventoryResult ApplyCampaign(CampaignInventoryOperation operation, CampaignOperationContext context)
    {
        if (!campaignEnabled) return Reject(InventoryStatus.Invalid, "Enable campaign before campaign operations.");
        try
        {
            var frozenContext = CopyContext(context);
            var frozenOperation = CopyOperation(operation);
            if (transactions.Any(t => t.Command == frozenContext.Command))
                return Reject(InventoryStatus.Invalid, "Command ID already used; campaign calls are not replay retries.");
            var candidate = Restore(ExportState());
            var result = candidate.ApplyCampaignCore(frozenOperation, frozenContext);
            if (result.Status != InventoryStatus.Accepted) return result;
            candidate.transactions.Add(new(context.Time, context.Command, null, frozenContext, frozenOperation));
            candidate.ValidateMass();
            Adopt(candidate);
            return result;
        }
        catch (Exception e) when (e is ArgumentException or OverflowException or InvalidOperationException or NullReferenceException)
        { return Reject(InventoryStatus.Invalid, "Invalid campaign operation: " + e.Message); }
    }

    private static CampaignOperationContext CopyContext(CampaignOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Command.IsValid || !Text(context.Authority) || context.AuthorizedOwners is null ||
            context.AuthorizedOwners.Count == 0 || context.AuthorizedOwners.Count > 4096 ||
            context.AuthorizedOwners.Any(o => !o.IsValid) || context.AuthorizedOwners.Distinct().Count() != context.AuthorizedOwners.Count)
            throw new ArgumentException("Explicit authority, command and unique authorized owner IDs required.");
        return context with { AuthorizedOwners = Frozen(context.AuthorizedOwners) };
    }
    private static CampaignInventoryOperation CopyOperation(CampaignInventoryOperation operation) => operation switch
    {
        BeginProduction p => p with { Inputs = Frozen(p.Inputs), Extractions = Frozen(p.Extractions), Outputs = Frozen(p.Outputs) },
        CampaignStockAction s when Supports(s.Operation) => s,
        CompleteProduction or AbortProduction or TransferStockOwnership or BeginStockTransit or CompleteStockTransit => operation,
        _ => throw new ArgumentException("Unsupported campaign operation.")
    };
    private static void Require(bool condition, string reason)
    { if (!condition) throw new ArgumentException(reason); }
    private static void Authorized(CampaignOperationContext c, Id<OrganizationTag> owner) =>
        Require(c.AuthorizedOwners.Contains(owner), "Owner or carrier authorization missing.");
    private long SpaceHeld(Id<WarehouseTag> warehouse) => checked(
        production.Values.Where(p => p.State == ProductionState.InProgress).SelectMany(p => p.Outputs)
            .Where(o => o.Warehouse == warehouse).Sum(o => o.Grams) +
        transit.Values.Where(t => !t.Completed && t.Destination == warehouse).Sum(t => t.Grams));
    private void RequireSpace(Id<WarehouseTag> warehouse, long grams) =>
        Require(grams <= warehouses[warehouse.Value].CapacityGrams - Used(warehouse) - SpaceHeld(warehouse), "Destination capacity including output/transit reservations exceeded.");
    private void CampaignEntry(CampaignOperationContext c, string kind, string reference, long grams, string evidence) =>
        campaignHistory.Add(new(campaignHistory.Count + 1L, c.Time, c.Command, c.Authority, kind, reference, grams, evidence));

    private InventoryResult ApplyCampaignCore(CampaignInventoryOperation operation, CampaignOperationContext c)
    {
        Require(campaignHistory.Count < 104096 && history.Count < 104096, "Inventory history is full.");
        // Campaign chronology must not move backwards, including across the legacy boundary.
        // Equal instants are allowed: a coordinator can commit several operations in one hour.
        Require(transactions.Count == 0 || c.Time.CompareTo(transactions[^1].Time) >= 0,
            "Campaign time precedes the last accepted transaction.");
        switch (operation)
        {
            case CampaignStockAction action:
            {
                var lotId = action.Operation switch
                {
                    ReserveStock r => r.Lot,
                    WriteOffStock w => w.Lot,
                    ReceiveStock r => r.Lot,
                    ReleaseStock r when reservations.TryGetValue(r.Reservation.Value, out var held) => held.Lot,
                    DispatchStock d when reservations.TryGetValue(d.Reservation.Value, out var held) => held.Lot,
                    _ => default
                };
                Require(lots.TryGetValue(lotId.Value, out var lot), "Stock action lot not found.");
                Authorized(c, lot!.Owner);
                Require(!transit.TryGetValue(lotId.Value, out var moving) || moving.Completed, "Stock in transit cannot be changed.");
                if (action.Operation is ReceiveStock receive)
                {
                    Require(warehouses.ContainsKey(receive.Warehouse.Value), "Destination not found.");
                    RequireSpace(receive.Warehouse, lot.Quantity);
                }
                var result = ApplyCore(action.Operation, c.Time, c.Command);
                if (result.Status != InventoryStatus.Accepted) return result;
                // Dispatch preserves batch lineage without changing the legacy stock representation.
                if (action.Operation is DispatchStock && metadata.TryGetValue(lotId.Value, out var batch))
                    metadata.Add(nextLot - 1, batch with { Lot = new(nextLot - 1) });
                CampaignEntry(c, result.Code, lotId.ToString(), 0, "Authorized stock operation");
                return result;
            }
            case BeginProduction p:
            {
                Require(Text(p.Job) && !production.ContainsKey(p.Job) && p.Provenance is not null &&
                    Text(p.Provenance.Process) && Text(p.Provenance.Evidence), "Unique job and explicit production provenance required.");
                Require(p.Inputs.Count <= 4096 && p.Extractions.Count <= 4096 && p.Outputs.Count is > 0 and <= 4096 &&
                    p.Inputs.Distinct().Count() == p.Inputs.Count && p.LossGrams >= 0, "Invalid production plan.");
                var first = p.Outputs[0];
                Require(first is not null && warehouses.TryGetValue(first.Warehouse.Value, out _), "Output warehouse missing.");
                var destination = warehouses[first!.Warehouse.Value];
                Authorized(c, destination.Owner);
                long inputMass = 0, outputMass = 0;
                var consumed = new List<ConsumedStock>();
                foreach (var id in p.Inputs)
                {
                    Require(reservations.TryGetValue(id.Value, out var r) && r.State == ReservationState.Active, "Active input reservation required.");
                    var lot = lots[r!.Lot.Value];
                    Require(lot.Location == LotLocation.Stored && lot.Site == destination.Site && lot.Owner == destination.Owner,
                        "Production inputs must be stored at the production site with the same owner.");
                    inputMass = checked(inputMass + r.Quantity);
                    consumed.Add(new(lot.Id, r.Id, r.Quantity));
                }
                var extractionEvidence = new HashSet<string>(production.Values.SelectMany(j => j.Extractions).Select(e => e.Evidence), StringComparer.Ordinal);
                var extractionTotals = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var e in p.Extractions)
                {
                    Require(e is not null && Text(e.Deposit) && Text(e.Evidence) && e.Grams > 0 && extractionEvidence.Add(e.Evidence) &&
                        deposits.ContainsKey(e.Deposit), "Finite deposit and unique extraction evidence required.");
                    var deposit = deposits[e!.Deposit];
                    Require(deposit.Definition.Owner == destination.Owner && deposit.Definition.Site == destination.Site, "Extraction custody/site mismatch.");
                    extractionTotals.TryGetValue(e.Deposit, out long total);
                    total = checked(total + e.Grams);
                    Require(total <= deposit.RemainingGrams, "Deposit exhausted.");
                    extractionTotals[e.Deposit] = total;
                    inputMass = checked(inputMass + e.Grams);
                }
                var spaces = new Dictionary<long, long>();
                foreach (var o in p.Outputs)
                {
                    Require(o is not null && o.Product is not null && products.ContainsKey(o.Product) && o.Grams > 0 &&
                        o.Batch is not null && Text(o.Batch.Batch) && Text(o.Batch.Specification) && Text(o.Batch.Quality) &&
                        warehouses.ContainsKey(o.Warehouse.Value), "Output requires product, grams, warehouse and batch specification/quality.");
                    var w = warehouses[o!.Warehouse.Value];
                    Require(w.Owner == destination.Owner && w.Site == destination.Site, "Output warehouse owner/site mismatch.");
                    outputMass = checked(outputMass + o.Grams);
                    spaces.TryGetValue(w.Id.Value, out long space);
                    spaces[w.Id.Value] = checked(space + o.Grams);
                }
                Require(inputMass > 0 && inputMass == checked(outputMass + p.LossGrams), "Consumed/extracted mass must equal output plus declared loss.");
                // Capacity is checked after physical input consumption, but before the candidate commits.
                foreach (var used in consumed)
                {
                    var lot = lots[used.Lot.Value];
                    lots[lot.Id.Value] = lot with { Quantity = lot.Quantity - used.Grams };
                    var r = reservations[used.Reservation.Value];
                    reservations[r.Id.Value] = r with { State = ReservationState.Consumed };
                    Add(c.Time, c.Command, "stock.consumed", lot, used.Grams, r.Id, p.Job);
                }
                foreach (var pair in extractionTotals)
                    deposits[pair.Key] = deposits[pair.Key] with { RemainingGrams = deposits[pair.Key].RemainingGrams - pair.Value };
                foreach (var pair in spaces) RequireSpace(new(pair.Key), pair.Value);
                production.Add(p.Job, new(p.Job, destination.Owner, destination.Site, inputMass, p.LossGrams,
                    Frozen(consumed), Frozen(p.Extractions), Frozen(p.Outputs), p.Provenance!, ProductionState.InProgress, Frozen<Id<LotTag>>([])));
                CampaignEntry(c, "production.consumed", p.Job, inputMass, p.Provenance!.Evidence);
                break;
            }
            case CompleteProduction complete:
            {
                Require(Text(complete.Job) && production.TryGetValue(complete.Job, out _), "Production job missing.");
                var job = production[complete.Job];
                Authorized(c, job.Owner);
                Require(job.State == ProductionState.InProgress, "Production is not in progress.");
                var created = new List<Id<LotTag>>();
                foreach (var output in job.Outputs)
                {
                    var w = warehouses[output.Warehouse.Value];
                    var lot = new StockLot(new(nextLot), output.Product, output.Grams, job.Owner, job.Site,
                        w.Id, LotLocation.Stored, null, job.Provenance.Evidence);
                    nextLot = checked(nextLot + 1);
                    lots.Add(lot.Id.Value, lot);
                    metadata.Add(lot.Id.Value, new(lot.Id, job.Job, output.Batch));
                    created.Add(lot.Id);
                    Add(c.Time, c.Command, "stock.produced", lot, lot.Quantity, null, job.Job);
                }
                production[job.Job] = job with { State = ProductionState.Completed, CreatedLots = Frozen(created) };
                CampaignEntry(c, "production.completed", job.Job, job.LossGrams, job.Provenance.Evidence);
                break;
            }
            case AbortProduction abort:
            {
                Require(Text(abort.Job) && Text(abort.Reason) && production.ContainsKey(abort.Job), "Job and abort loss reason required.");
                var job = production[abort.Job];
                Authorized(c, job.Owner);
                Require(job.State == ProductionState.InProgress, "Production is not in progress.");
                production[job.Job] = job with { State = ProductionState.Aborted };
                CampaignEntry(c, "production.aborted", job.Job, job.InputGrams, abort.Reason);
                break;
            }
            case TransferStockOwnership transfer:
            {
                Require(Text(transfer.Evidence) && transfer.NewOwner.IsValid && lots.ContainsKey(transfer.Lot.Value), "Ownership transfer evidence and lot required.");
                var lot = lots[transfer.Lot.Value];
                Authorized(c, lot.Owner); Authorized(c, transfer.NewOwner);
                Require(lot.Location == LotLocation.Issued && lot.Quantity > 0 && lot.Owner != transfer.NewOwner &&
                    (!transit.TryGetValue(lot.Id.Value, out var t) || t.Completed), "Only positive issued stock outside active transit can transfer ownership.");
                lots[lot.Id.Value] = lot with { Owner = transfer.NewOwner };
                CampaignEntry(c, "stock.ownership", lot.Id.ToString(), lot.Quantity, transfer.Evidence);
                break;
            }
            case BeginStockTransit move:
            {
                Require(Text(move.Evidence) && move.Carrier.IsValid && lots.ContainsKey(move.Lot.Value) &&
                    warehouses.ContainsKey(move.Destination.Value), "Lot, destination, carrier and transport evidence required.");
                var lot = lots[move.Lot.Value]; var destination = warehouses[move.Destination.Value];
                Authorized(c, lot.Owner); Authorized(c, move.Carrier);
                Require(lot.Location == LotLocation.Issued && lot.Quantity > 0 && destination.Owner == lot.Owner &&
                    (!transit.TryGetValue(lot.Id.Value, out var t) || t.Completed), "Transit requires issued stock, matching destination owner and no active transit.");
                RequireSpace(destination.Id, lot.Quantity);
                transit[lot.Id.Value] = new(lot.Id, lot.Site, destination.Id, lot.Owner, move.Carrier, lot.Quantity, move.Evidence, false);
                CampaignEntry(c, "stock.transit_started", lot.Id.ToString(), lot.Quantity, move.Evidence);
                break;
            }
            case CompleteStockTransit arrive:
            {
                Require(Text(arrive.Evidence) && transit.TryGetValue(arrive.Lot.Value, out _), "Transit and arrival evidence required.");
                var leg = transit[arrive.Lot.Value];
                Authorized(c, leg.Owner); Authorized(c, leg.Carrier);
                Require(!leg.Completed, "Transit already completed.");
                var lot = lots[arrive.Lot.Value]; var w = warehouses[leg.Destination.Value];
                var received = lot with { Site = w.Site, Warehouse = w.Id, Location = LotLocation.Stored };
                lots[lot.Id.Value] = received;
                transit[lot.Id.Value] = leg with { Completed = true };
                Add(c.Time, c.Command, "stock.transit_received", received, received.Quantity, null, arrive.Evidence);
                CampaignEntry(c, "stock.transit_completed", lot.Id.ToString(), lot.Quantity, arrive.Evidence);
                break;
            }
            default: throw new ArgumentException("Unsupported campaign operation.");
        }
        Require(history.Count <= 104096 && campaignHistory.Count <= 104096, "Inventory history is full.");
        return new(InventoryStatus.Accepted, "campaign.accepted", "Campaign inventory operation committed.");
    }

    private void ValidateMass()
    {
        BigInteger initial = openingSetup.Stock.Aggregate(BigInteger.Zero, (n, s) => n + s.Quantity);
        BigInteger extracted = deposits.Values.Aggregate(BigInteger.Zero, (n, d) => n + d.Definition.InitialGrams - d.RemainingGrams);
        BigInteger current = lots.Values.Aggregate(BigInteger.Zero, (n, l) => n + l.Quantity);
        BigInteger wip = production.Values.Where(j => j.State == ProductionState.InProgress).Aggregate(BigInteger.Zero, (n, j) => n + j.InputGrams);
        BigInteger losses = history.Where(h => h.Kind == "stock.written_off").Aggregate(BigInteger.Zero, (n, h) => n + h.Quantity);
        losses += production.Values.Aggregate(BigInteger.Zero, (n, j) => n + (j.State == ProductionState.Completed ? j.LossGrams : j.State == ProductionState.Aborted ? j.InputGrams : 0));
        Require(initial + extracted == current + wip + losses, "Physical mass is not conserved.");
        foreach (var lot in lots.Values) Require(lot.Quantity >= 0 && Reserved(lot.Id) <= lot.Quantity, "Invalid lot or stock reservation balance.");
        foreach (var w in warehouses.Values) Require(Used(w.Id) <= w.CapacityGrams - SpaceHeld(w.Id), "Invalid warehouse/reservation capacity.");
    }
    private void Adopt(InventoryBook other)
    {
        lots.Clear(); foreach (var p in other.lots) lots.Add(p.Key, p.Value);
        reservations.Clear(); foreach (var p in other.reservations) reservations.Add(p.Key, p.Value);
        history.Clear(); history.AddRange(other.history); nextLot = other.nextLot;
        deposits.Clear(); foreach (var p in other.deposits) deposits.Add(p.Key, p.Value);
        production.Clear(); foreach (var p in other.production) production.Add(p.Key, p.Value);
        transit.Clear(); foreach (var p in other.transit) transit.Add(p.Key, p.Value);
        metadata.Clear(); foreach (var p in other.metadata) metadata.Add(p.Key, p.Value);
        campaignHistory.Clear(); campaignHistory.AddRange(other.campaignHistory);
        transactions.Clear(); transactions.AddRange(other.transactions);
    }

    public void WriteCampaignCanonical(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write("campaign-inventory-1");
        writer.Write(StateBytes(ExportState()));
    }
    private static byte[] StateBytes(InventoryState s)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(s.Version); w.Write(JsonSerializer.Serialize(s.Opening)); w.Write(s.CampaignEnabled);
        w.Write(JsonSerializer.Serialize(s.InitialDeposits)); w.Write(s.NextLot);
        w.Write(JsonSerializer.Serialize(s.Inventory)); w.Write(JsonSerializer.Serialize(s.Deposits));
        w.Write(JsonSerializer.Serialize(s.Production)); w.Write(JsonSerializer.Serialize(s.Transit));
        w.Write(JsonSerializer.Serialize(s.Metadata)); w.Write(JsonSerializer.Serialize(s.CampaignHistory));
        w.Write(s.Transactions.Count);
        foreach (var t in s.Transactions)
        {
            w.Write(t.Time.Hour); w.Write(t.Command.Value); w.Write(JsonSerializer.Serialize(t.Context));
            w.Write(t.Legacy is not null);
            if (t.Legacy is not null) WriteOperation(w, t.Legacy);
            w.Write(t.Campaign is not null);
            if (t.Campaign is CampaignStockAction a) { w.Write(nameof(CampaignStockAction)); WriteOperation(w, a.Operation); }
            else if (t.Campaign is not null) { w.Write(t.Campaign.GetType().Name); w.Write(JsonSerializer.Serialize(t.Campaign, t.Campaign.GetType())); }
        }
        w.Flush(); return stream.ToArray();
    }
}
