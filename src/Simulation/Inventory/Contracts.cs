using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ultfront.Simulation.Primitives;

namespace Ultfront.Simulation.Inventory;

public sealed record StockProduct(string Id, string Name, string Unit, long GramsPerUnit);
public sealed record WarehouseDefinition(Id<WarehouseTag> Id, string Name, Id<SiteTag> Site,
    Id<OrganizationTag> Owner, long CapacityGrams);
public sealed record InitialStock(Id<WarehouseTag> Warehouse, string Product, long Quantity, string Source);
public sealed record InventorySetup(IReadOnlyList<StockProduct> Products,
    IReadOnlyList<WarehouseDefinition> Warehouses, IReadOnlyList<InitialStock> Stock);
public enum LotLocation { Stored, Issued }
public sealed record StockLot(Id<LotTag> Id, string Product, long Quantity, Id<OrganizationTag> Owner,
    Id<SiteTag> Site, Id<WarehouseTag>? Warehouse, LotLocation Location, Id<LotTag>? Parent, string Origin);
public enum ReservationState { Active, Released, Dispatched, Consumed }
public sealed record StockReservation(Id<ReservationTag> Id, Id<LotTag> Lot, long Quantity,
    string Purpose, ReservationState State);
public sealed record InventoryEntry(long Sequence, SimInstant Time, Id<CommandTag>? Command,
    string Kind, Id<LotTag> Lot, long Quantity, Id<WarehouseTag>? Warehouse,
    Id<ReservationTag>? Reservation, Id<LotTag>? Parent, string Reason);
public sealed record WarehouseStock(WarehouseDefinition Definition, long UsedGrams);
public sealed record InventorySnapshot(IReadOnlyList<StockProduct> Products,
    IReadOnlyList<WarehouseStock> Warehouses, IReadOnlyList<StockLot> Lots,
    IReadOnlyList<StockReservation> Reservations, IReadOnlyList<InventoryEntry> History)
{
    public long Reserved(Id<LotTag> lot) => Reservations.Where(r => r.Lot == lot && r.State == ReservationState.Active).Sum(r => r.Quantity);
    public long Available(StockLot lot) => checked(lot.Quantity - Reserved(lot.Id));
}

public abstract record InventoryOperation;
public sealed record ReserveStock(Id<ReservationTag> Reservation, Id<LotTag> Lot, long Quantity, string Purpose) : InventoryOperation;
public sealed record ReleaseStock(Id<ReservationTag> Reservation) : InventoryOperation;
public sealed record DispatchStock(Id<ReservationTag> Reservation) : InventoryOperation;
public sealed record ReceiveStock(Id<LotTag> Lot, Id<WarehouseTag> Warehouse) : InventoryOperation;
public sealed record WriteOffStock(Id<LotTag> Lot, long Quantity, string Reason) : InventoryOperation;
public enum InventoryStatus { Accepted, Invalid, NotFound, InsufficientStock, CapacityExceeded }
public sealed record InventoryResult(InventoryStatus Status, string Code, string Reason);
