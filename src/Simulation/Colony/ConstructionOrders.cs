using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Ultfront.Simulation.Colony;

public enum SupplyWait { None, Stock, Money, Held, Capacity, Truck, Driver, Fuel, Loading, Quality, Expiry, Deadline, Policy, Ramp, Terminal, Crossing, Workshop, Access }
public enum LineState { Reserved, Shipped, Received, Released, WrittenOff }

/// <summary>Physical demand. A line identifies a particular allocation independently of the source lot.</summary>
public sealed class GoodsOrder
{
    public long Id { get; init; }
    public long PlacedHour { get; init; }
    public long Deadline { get; set; }
    public long Budget { get; set; }
    public long BuyerId { get; init; }
    public BuyerKind Kind { get; init; }
    public long CityId { get; init; }
    public Dir Address { get; init; }
    public int Good { get; init; }
    public long Grams { get; init; }
    public long Supplier { get; set; }
    public int MinQuality { get; set; }
    public int FreshHours { get; set; }
    public bool HardDeadline { get; set; }
    public bool Hold { get; set; }
    public SupplyWait Wait { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
    [JsonIgnore] public IEnumerable<OrderLine> Pending => Lines.Where(l => l.State == LineState.Reserved);
    [JsonIgnore] public long ReservedGrams => Pending.Sum(l => l.Grams);
    [JsonIgnore] public long ReservedCost => Pending.Sum(l => checked(l.PricePaid + l.Fee));
}

public sealed class OrderLine
{
    public int SoldGood { get; init; }
    public List<long> Shipments { get; set; } = [];
    public long FreightPaymentId { get; set; }
    public long ReceivedGrams { get; set; }
    public long LostGrams { get; set; }
    public long[] LotIds { get; set; } = [];
    public long TripId { get; set; }
    public LineState State { get; set; }
    public long SellerId { get; init; }
    public long Grams { get; init; }
    public long UnitPrice { get; init; }
    public long PricePaid { get; init; }
    public long Fee { get; set; }
    public List<StockLot> Lots { get; set; } = [];
    public long PaymentId { get; set; }
    public long ShipmentId { get; set; }
    public long ArrivalHour { get; set; }
}

public sealed partial class ColonyWorld
{
    public CommandResult HoldSteel(long projectId, bool hold)
    {
        var p = State.Projects.FirstOrDefault(x => x.Id == projectId);
        if (p is not { Owner: Owner.State, Cancelled: false, Order: { } order } || p.SteelDelivered >= p.SteelRequired)
            return CommandResult.Fail("Нет активного заказа стали.");
        order.Hold = hold;
        if (hold)
            foreach (var line in order.Pending.Where(l => l.TripId != 0))
            {
                AbortPickup(line);
                line.TripId = 0;
            }
        order.Wait = hold ? SupplyWait.Held : SupplyWait.None;
        return new(true, hold ? "Сталь останется в резерве у поставщика." : "Отгрузка разрешена.");
    }

    private static long OpenGrams(Project p) =>
        p.SteelRequired - p.SteelDelivered - p.SteelInTransit - (p.Order?.ReservedGrams ?? 0);

    // The existing project account already holds the money. Earmark only the free portion,
    // excluding work and all previous quotes. The single writer publishes the lot and money together.
    private OrderLine ReserveSteel(Project p, Seller seller, long grams, long price, long pay, long fee)
    {
        var order = p.Order!;
        long cash = State.Ledger.Balance(Ledger.ProjectAccount(p.Id)) - (p.WorkCost - p.WorkPaid) - order.ReservedCost;
        if (grams <= 0 || grams > OpenGrams(p) || grams > seller.Stock(steel) || checked(pay + fee) > cash)
            throw new InvalidOperationException("Steel reservation exceeds order, inventory or escrow.");
        var line = new OrderLine
        {
            SoldGood = steel, SellerId = seller.Id, Grams = grams, UnitPrice = price, PricePaid = pay, Fee = fee,
            Lots = seller.Firm is { } e ? TakeStock(e.Stock, e.Lots, steel, grams, l => Qualifies(l, steel, order, Hour + RouteFor(e.Position, p.Position).Hours)) : TakeSteel(seller.Site!, grams)
        };
        order.Budget = Math.Max(order.Budget, order.Lines.Where(x => x.State != LineState.Released).Sum(x => x.PricePaid + x.Fee) + pay + fee);
        order.Lines.Add(line);
        order.Wait = order.Hold ? SupplyWait.Held : SupplyWait.None;
        return line;
    }

    // Liquidation lots go directly to dispatch and can never be held across hours.
    private void ReleaseSteel(OrderLine line)
    {
        if (line.State != LineState.Reserved) return;
        if (line.TripId != 0) AbortPickup(line);
        var e = State.Enterprises.Single(e => e.Id == line.SellerId);
        foreach (var lot in line.Lots) AddStock(e.Stock, e.Lots, steel, lot);
        line.Lots = [];
        line.State = LineState.Released;
    }

    private void DispatchReservations()
    {
        foreach (var p in State.Projects)
        {
            if (p.Cancelled || p.Order is not { } order) continue;
            foreach (var line in order.Pending)
            {
                if (line.Lots.Any(l => Expired(l, steel))) { ReleaseSteel(line); continue; }
                if (order.Hold) continue;
                var seller = new Seller(State.Enterprises.Single(e => e.Id == line.SellerId));
                var route = RouteFor(seller.Position, p.Position);
                // A changed network invalidates the quote. Reoffer its stock on this hour's market.
                bool dedicated = FleetOrder(p) || line.TripId != 0;
                if (dedicated && (TransportFee(line.Grams, route) != line.Fee || WaterOn(route, seller.Position, p.Position))) { ReleaseSteel(line); continue; }
                TruckTrip? trip = null;
                if (dedicated)
                {
                    if (line.TripId == 0) { AssignTruck(p, line, seller, route); continue; }
                    trip = State.Fleet!.Trips.Single(t => t.Id == line.TripId);
                    if (trip.CargoFuel != FuelFor(route) || trip.Arrival - trip.Depart != route.Hours)
                    {
                        ReleaseSteel(line);
                        continue;
                    }
                    if (trip.Depart > Hour) continue;
                }
                var buyer = new Buyer { Kind = BuyerKind.Project, Id = p.Id, Position = p.Position,
                    Account = Ledger.ProjectAccount(p.Id), Demand = line.Grams, Site = p };
                if (trip == null)
                {
                    var quote = QuoteFreight(buyer, seller, steel, route, order);
                    if (quote == null || quote.Booking?.Room < line.Grams) continue;
                    route = quote;
                }
                long eta = Hour + route.Preparation + route.Hours;
                if (order.HardDeadline && eta > order.Deadline || line.Lots.Any(l => !Qualifies(l, steel, order, eta)) ||
                    TransportFee(line.Grams, route) != line.Fee)
                { ReleaseSteel(line); continue; }
                if (RoadRoom(route) < line.Grams || trip != null &&
                    (RampLeft(Capital.Hub, Hour) < line.Grams || RampLeft(CityById(p.CityId)!.Hub, trip.Arrival) < line.Grams))
                {
                    if (trip != null) { trip.Depart++; trip.Arrival++; trip.ReturnStart++; trip.Free++; }
                    order.Wait = SupplyWait.Capacity;
                    continue;
                }
                if (trip != null)
                {
                    BookRamp(Capital.Hub, Hour, line.Grams);
                    BookRamp(CityById(p.CityId)!.Hub, trip.Arrival, line.Grams);
                }
                Settle(steel, buyer, seller, route, line.Grams, line.UnitPrice, line.PricePaid, line.Fee, line);
                order.Wait = SupplyWait.None;
            }
        }
    }

    private void CheckOrders()
    {
        foreach (var p in State.Projects.Where(p => p.SteelRequired > 0))
        {
            var order = p.Order ?? throw new InvalidOperationException("Missing steel order.");
            if (OpenGrams(p) < 0 || (p.Cancelled && order.ReservedGrams != 0) ||
                order.ReservedCost > State.Ledger.Balance(Ledger.ProjectAccount(p.Id)) - (p.WorkCost - p.WorkPaid))
                throw new InvalidOperationException("Invalid construction reservation.");
            long shipped = 0;
            for (int i = 0; i < order.Lines.Count; i++)
            {
                var line = order.Lines[i];
                if (line.Grams <= 0 || line.PricePaid < 0 || line.Fee < 0 || !Enum.IsDefined(line.State) ||
                    (line.State != LineState.Reserved && line.Lots.Count != 0) ||
                    (line.State == LineState.Reserved && !State.Enterprises.Any(e => e.Id == line.SellerId && !e.Closing)))
                    throw new InvalidOperationException("Invalid steel order line.");
                if (line.State != LineState.Shipped) continue;
                long outstanding = line.Grams - line.ReceivedGrams - line.LostGrams;
                shipped += outstanding;
                if (State.Shipments.Where(s => line.Shipments.Contains(s.Id) && s.OrderLine == i + 1 && s.Good == steel &&
                    s.BuyerKind == BuyerKind.Project && s.BuyerId == p.Id).Sum(s => s.Grams) != outstanding)
                    throw new InvalidOperationException("Order line has no matching cargo.");
            }
            if (shipped != p.SteelInTransit) throw new InvalidOperationException("Steel shipment total mismatch.");
        }
    }
}
