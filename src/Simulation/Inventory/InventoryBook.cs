using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Inventory;

/// <summary>Single-writer physical stock book. Quantities in this slice are integer grams only.</summary>
public sealed partial class InventoryBook
{
    private readonly SortedDictionary<string, StockProduct> products = new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, WarehouseDefinition> warehouses = new();
    private readonly SortedDictionary<long, StockLot> lots = new();
    private readonly SortedDictionary<long, StockReservation> reservations = new();
    private readonly List<InventoryEntry> history = new();
    private long nextLot = 1;

    public InventoryBook(InventorySetup? setup = null)
    {
        openingSetup = CopySetup(setup ?? new InventorySetup([], [], []));
        if (setup is null) return;
        ArgumentNullException.ThrowIfNull(setup.Products);
        ArgumentNullException.ThrowIfNull(setup.Warehouses);
        ArgumentNullException.ThrowIfNull(setup.Stock);
        if (setup.Products.Count > 4096 || setup.Warehouses.Count > 4096 || setup.Stock.Count > 4096)
            throw new ArgumentException("Scenario inventory definition exceeds 4096 entries per collection.");
        foreach (var p in setup.Products)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Id) || p.Id.Length > 128 || !Text(p.Name) ||
                p.Unit != "g" || p.GramsPerUnit != 1 || !products.TryAdd(p.Id, p))
                throw new ArgumentException("Products require unique IDs, names and gram units (g, 1 gram per unit).");
        }
        foreach (var w in setup.Warehouses)
        {
            if (w is null || !w.Id.IsValid || !w.Site.IsValid || !w.Owner.IsValid || !Text(w.Name) ||
                w.CapacityGrams <= 0 || !warehouses.TryAdd(w.Id.Value, w))
                throw new ArgumentException("Warehouse IDs, owner, site, name and positive capacity are required.");
        }
        foreach (var stock in setup.Stock)
        {
            if (stock is null || stock.Product is null || !products.ContainsKey(stock.Product) || stock.Quantity <= 0 ||
                !Text(stock.Source) || !warehouses.TryGetValue(stock.Warehouse.Value, out var w) ||
                stock.Quantity > w.CapacityGrams - Used(w.Id))
                throw new ArgumentException("Initial stock requires a known product/store, positive mass, source and free capacity.");
            var lot = new StockLot(new(nextLot++), stock.Product, stock.Quantity, w.Owner, w.Site, w.Id,
                LotLocation.Stored, null, stock.Source);
            lots.Add(lot.Id.Value, lot);
            Add(default, null, "stock.initial", lot, stock.Quantity, null, stock.Source);
        }
    }

    public static bool Supports(InventoryOperation? operation) => operation is
        ReserveStock or ReleaseStock or DispatchStock or ReceiveStock or WriteOffStock;
    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
    private long Used(Id<WarehouseTag> id) => lots.Values.Where(l => l.Warehouse == id).Sum(l => l.Quantity);
    private long Reserved(Id<LotTag> id) => reservations.Values.Where(r => r.Lot == id && r.State == ReservationState.Active).Sum(r => r.Quantity);
    private static InventoryResult Reject(InventoryStatus status, string reason) => new(status, "stock.rejected", reason);
    private void Add(SimInstant time, Id<CommandTag>? command, string kind, StockLot lot, long quantity,
        Id<ReservationTag>? reservation, string reason) => history.Add(new(history.Count + 1L, time, command,
            kind, lot.Id, quantity, lot.Warehouse, reservation, lot.Parent, reason));

    public InventoryResult Apply(InventoryOperation operation, SimInstant time, Id<CommandTag> command)
    {
        if (campaignEnabled) return Reject(InventoryStatus.Invalid, "Campaign stock requires an authorized campaign context.");
        var result = ApplyCore(operation, time, command);
        if (result.Status == InventoryStatus.Accepted)
            transactions.Add(new(time, command, operation, null, null));
        return result;
    }

    private InventoryResult ApplyCore(InventoryOperation operation, SimInstant time, Id<CommandTag> command)
    {
        if (!command.IsValid) return Reject(InventoryStatus.Invalid, "Positive command ID required.");
        // Session command-history capacity bounds successful operations; independent callers are bounded too.
        if (history.Count >= 104096) return Reject(InventoryStatus.CapacityExceeded, "Inventory operation history is full.");
        switch (operation)
        {
            case ReserveStock reserve:
                if (!reserve.Reservation.IsValid || reserve.Quantity <= 0 || !Text(reserve.Purpose) || reservations.ContainsKey(reserve.Reservation.Value))
                    return Reject(InventoryStatus.Invalid, "Reservation requires an unused positive ID, positive grams and purpose.");
                if (!lots.TryGetValue(reserve.Lot.Value, out var lot)) return Reject(InventoryStatus.NotFound, "Lot not found.");
                if (lot.Location != LotLocation.Stored || reserve.Quantity > lot.Quantity - Reserved(lot.Id))
                    return Reject(InventoryStatus.InsufficientStock, "Not enough unreserved stock in storage.");
                reservations.Add(reserve.Reservation.Value, new(reserve.Reservation, lot.Id, reserve.Quantity, reserve.Purpose, ReservationState.Active));
                Add(time, command, "stock.reserved", lot, reserve.Quantity, reserve.Reservation, reserve.Purpose);
                return new(InventoryStatus.Accepted, "stock.reserved", $"Reserved {reserve.Quantity} g from lot #{lot.Id}.");
            case ReleaseStock release:
                if (!reservations.TryGetValue(release.Reservation.Value, out var held)) return Reject(InventoryStatus.NotFound, "Reservation not found.");
                if (held.State != ReservationState.Active) return Reject(InventoryStatus.Invalid, "Reservation is no longer active.");
                reservations[held.Id.Value] = held with { State = ReservationState.Released };
                Add(time, command, "stock.released", lots[held.Lot.Value], held.Quantity, held.Id, held.Purpose);
                return new(InventoryStatus.Accepted, "stock.released", $"Reservation #{held.Id} released.");
            case DispatchStock dispatch:
                if (!reservations.TryGetValue(dispatch.Reservation.Value, out var reservation)) return Reject(InventoryStatus.NotFound, "Reservation not found.");
                if (reservation.State != ReservationState.Active) return Reject(InventoryStatus.Invalid, "Reservation is no longer active.");
                var source = lots[reservation.Lot.Value];
                // Split even a full dispatch: ancestry stays explicit, exhausted parents remain visible.
                var issued = source with { Id = new(nextLot), Quantity = reservation.Quantity, Warehouse = null,
                    Location = LotLocation.Issued, Parent = source.Id };
                long followingLot = checked(nextLot + 1);
                lots[source.Id.Value] = source with { Quantity = source.Quantity - reservation.Quantity };
                lots.Add(issued.Id.Value, issued); nextLot = followingLot;
                reservations[reservation.Id.Value] = reservation with { State = ReservationState.Dispatched };
                Add(time, command, "stock.dispatched", issued, issued.Quantity, reservation.Id, reservation.Purpose);
                return new(InventoryStatus.Accepted, "stock.dispatched", $"Issued lot #{issued.Id}, {issued.Quantity} g; parent #{source.Id}, site #{source.Site}.");
            case ReceiveStock receive:
                if (!lots.TryGetValue(receive.Lot.Value, out var incoming) || !warehouses.TryGetValue(receive.Warehouse.Value, out var destination))
                    return Reject(InventoryStatus.NotFound, "Lot or destination warehouse not found.");
                if (incoming.Location != LotLocation.Issued || incoming.Quantity == 0)
                    return Reject(InventoryStatus.Invalid, "Only a positive issued lot can be received.");
                if (incoming.Site != destination.Site || incoming.Owner != destination.Owner)
                    return Reject(InventoryStatus.Invalid, "Receipt requires the same site and owner; transport and ownership transfer are not implemented.");
                if (incoming.Quantity > destination.CapacityGrams - Used(destination.Id))
                    return Reject(InventoryStatus.CapacityExceeded, "Destination capacity exceeded.");
                var stored = incoming with { Warehouse = destination.Id, Location = LotLocation.Stored };
                lots[incoming.Id.Value] = stored;
                Add(time, command, "stock.received", stored, stored.Quantity, null, "Receipt within the same site.");
                return new(InventoryStatus.Accepted, "stock.received", $"Received lot #{stored.Id} into warehouse #{destination.Id}.");
            case WriteOffStock loss:
                if (loss.Quantity <= 0 || !Text(loss.Reason)) return Reject(InventoryStatus.Invalid, "Write-off requires positive grams and a reason.");
                if (!lots.TryGetValue(loss.Lot.Value, out var damaged)) return Reject(InventoryStatus.NotFound, "Lot not found.");
                if (loss.Quantity > damaged.Quantity - Reserved(damaged.Id)) return Reject(InventoryStatus.InsufficientStock, "Cannot write off reserved or absent stock.");
                lots[damaged.Id.Value] = damaged with { Quantity = damaged.Quantity - loss.Quantity };
                Add(time, command, "stock.written_off", damaged, loss.Quantity, null, loss.Reason);
                return new(InventoryStatus.Accepted, "stock.written_off", $"Written off {loss.Quantity} g from lot #{damaged.Id}: {loss.Reason}");
            default: return Reject(InventoryStatus.Invalid, "Unsupported inventory operation.");
        }
    }

    public InventorySnapshot Snapshot() => new(Array.AsReadOnly(products.Values.ToArray()),
        Array.AsReadOnly(warehouses.Values.Select(w => new WarehouseStock(w, Used(w.Id))).ToArray()),
        Array.AsReadOnly(lots.Values.ToArray()), Array.AsReadOnly(reservations.Values.ToArray()), Array.AsReadOnly(history.ToArray()));

    public void WriteCanonical(BinaryWriter writer)
    {
        writer.Write(nextLot);
        writer.Write(products.Count);
        foreach (var p in products.Values) { writer.Write(p.Id); writer.Write(p.Name); writer.Write(p.Unit); writer.Write(p.GramsPerUnit); }
        writer.Write(warehouses.Count);
        foreach (var w in warehouses.Values) { writer.Write(w.Id.Value); writer.Write(w.Name); writer.Write(w.Site.Value); writer.Write(w.Owner.Value); writer.Write(w.CapacityGrams); }
        writer.Write(lots.Count);
        foreach (var l in lots.Values) { writer.Write(l.Id.Value); writer.Write(l.Product); writer.Write(l.Quantity); writer.Write(l.Owner.Value); writer.Write(l.Site.Value); writer.Write(l.Warehouse?.Value ?? 0); writer.Write((int)l.Location); writer.Write(l.Parent?.Value ?? 0); writer.Write(l.Origin); }
        writer.Write(reservations.Count);
        foreach (var r in reservations.Values) { writer.Write(r.Id.Value); writer.Write(r.Lot.Value); writer.Write(r.Quantity); WriteText(writer, r.Purpose); writer.Write((int)r.State); }
        writer.Write(history.Count);
        foreach (var e in history) { writer.Write(e.Sequence); writer.Write(e.Time.Hour); writer.Write(e.Command?.Value ?? 0); writer.Write(e.Kind); writer.Write(e.Lot.Value); writer.Write(e.Quantity); writer.Write(e.Warehouse?.Value ?? 0); writer.Write(e.Reservation?.Value ?? 0); writer.Write(e.Parent?.Value ?? 0); writer.Write(e.Reason); }
    }
    private static void WriteText(BinaryWriter writer, string? text) { writer.Write(text is not null); if (text is not null) writer.Write(text); }
    public static void WriteOperation(BinaryWriter writer, InventoryOperation operation)
    {
        switch (operation)
        {
            case ReserveStock r: writer.Write("reserve"); writer.Write(r.Reservation.Value); writer.Write(r.Lot.Value); writer.Write(r.Quantity); WriteText(writer, r.Purpose); break;
            case ReleaseStock r: writer.Write("release"); writer.Write(r.Reservation.Value); break;
            case DispatchStock d: writer.Write("dispatch"); writer.Write(d.Reservation.Value); break;
            case ReceiveStock r: writer.Write("receive"); writer.Write(r.Lot.Value); writer.Write(r.Warehouse.Value); break;
            case WriteOffStock w: writer.Write("write-off"); writer.Write(w.Lot.Value); writer.Write(w.Quantity); WriteText(writer, w.Reason); break;
            default: throw new InvalidOperationException("Unregistered inventory operation.");
        }
    }
}
