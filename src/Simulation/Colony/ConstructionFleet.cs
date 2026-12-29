using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed class ConstructionFleet
{
    public List<long> Workshop { get; set; } = [];
    public long MileageM { get; set; }
    public int Trucks { get; set; }
    public int Drivers { get; set; }
    public long PurchaseCost { get; set; }
    public long EmptyKg { get; set; }
    public long[] Stock { get; set; } = [];
    public List<StockLot> Lots { get; set; } = [];
    public long InTransit { get; set; }
    public long UsedFuel { get; set; }
    public List<TruckTrip> Trips { get; set; } = [];
}

public sealed class TruckTrip
{
    public long Id { get; init; }
    public long ProjectId { get; init; }
    public long[] PickupRoads { get; init; } = [];
    public long[] ReturnRoads { get; set; } = [];
    public Dir Source { get; init; }
    public Dir Destination { get; init; }
    public long Start { get; init; }
    public long Pickup { get; init; }
    public long Depart { get; set; }
    public long Arrival { get; set; }
    public long ReturnStart { get; set; }
    public long Free { get; set; }
    public long EmptyFuel { get; init; }
    public long Resumed { get; set; }
    public long BurnAtNode { get; set; }
    public long CargoFuel { get; set; }
    public long ReturnFuel { get; set; }
    public long Burned { get; set; }
    public long ShipmentId { get; set; }
    public bool Aborted { get; set; }
    public long RemainingFuel() => EmptyFuel + CargoFuel + ReturnFuel - Burned;
    public long CommittedFuel() => !Aborted && ShipmentId == 0
        ? EmptyFuel + Math.Max(EmptyFuel, CargoFuel + ReturnFuel) - Burned : RemainingFuel();
}

public sealed record FleetView(int Trucks, int Drivers, int Busy, long? FreeAt, long StockKg, long CommittedKg,
    long IncomingKg, long UsedKg, long Cash, long PurchasePrice, long RefillPrice, int InService, RunView[] Runs);

public sealed partial class ColonyWorld
{
    private FleetRules Trucks => Config.Transport.Fleet;
    private int Fuel => Config.GoodIndex("fuel");
    private long RefillCost => Value(Kg(Trucks.FuelBatchKg), Trucks.FuelPrice);
    private long TruckPackage => Credits(Trucks.TruckCost + Trucks.WorkingCapital) + RefillCost;

    public CommandResult BuyTruck()
    {
        if (State.Ledger.Balance(Ledger.Treasury) < TruckPackage)
            return CommandResult.Fail("В казне не хватает средств на машину, топливо и оборотный капитал.");
        if (State.Fleet is null)
        {
            // Old, unshipped quotes may exceed the new payload. Rebid them under the new conditions.
            foreach (var p in State.Projects.Where(p => p.Owner == Owner.State && p.Order != null))
                foreach (var line in p.Order!.Pending) ReleaseSteel(line);
            State.Fleet = new ConstructionFleet { Stock = Goods() };
        }
        var depot = State.Fleet;
        Pay(Ledger.Treasury, Ledger.Carrier, TruckPackage, MoneyReason.WorkingCapital);
        Pay(Ledger.Carrier, Ledger.Galaxy, Credits(Trucks.TruckCost), MoneyReason.VehiclePurchase);
        depot.Trucks++;
        depot.PurchaseCost += Credits(Trucks.TruckCost);
        depot.EmptyKg += Trucks.EmptyKg;
        long grams = Kg(Trucks.FuelBatchKg);
        Pay(Ledger.Carrier, Ledger.Galaxy, RefillCost, MoneyReason.Import, Fuel, grams);
        AddStock(depot.Stock, depot.Lots, Fuel, NewLot(Fuel, grams, 0, 1000, RefillCost));
        State.ExternalInflow[Fuel] += grams;
        State.ImportedToday[Fuel] += grams;
        State.ImportSpendToday += RefillCost;
        AllocateLabor(Capital);
        Log($"Строительное депо в столице. Машин в парке — {depot.Trucks}.");
        return new(true, "Машина с топливом поступила в депо. Парк обслуживает стройки, скважины и подвоз топлива.");
    }

    public CommandResult ImportDepotFuel()
    {
        if (State.Fleet is not { } depot) return CommandResult.Fail("Сначала приобретите грузовик.");
        if (State.Shipments.Any(s => s.BuyerKind == BuyerKind.Depot && s.Galactic))
            return CommandResult.Fail("Внешняя поставка топлива уже в пути.");
        long subsidy = Math.Max(0, RefillCost - State.Ledger.Balance(Ledger.Carrier));
        if (subsidy > State.Ledger.Balance(Ledger.Treasury)) return CommandResult.Fail("Не хватает денег на топливо.");
        SubsidizeDepot(subsidy);
        long grams = Kg(Trucks.FuelBatchKg);
        Settle(Fuel, DepotBuyer(grams), null, MakeRoute(0, 0, []), grams, Trucks.FuelPrice, RefillCost, 0);
        return new(true, $"Топливо прибудет через {Config.Galactic.DeliveryHours + 1} ч.");
    }

    private void SubsidizeDepot(long amount)
    {
        State.SubsidiesToday += PayUpTo(Ledger.Treasury, Ledger.Carrier, amount, MoneyReason.Subsidy);
    }

    private Buyer DepotBuyer(long grams) => new() { Kind = BuyerKind.Depot, Id = Capital.Id, Account = Ledger.Carrier,
        Position = Capital.Position, Demand = grams };

    private long FuelFor(Route route) => (long)Math.Ceiling((route.OffroadKm + route.RoadKm) * Trucks.FuelGramsPerKm);

    private bool FleetOrder(Project? site) => State.Fleet != null && site is { Owner: Owner.State } && State.Lines.All(l => l.Closed || !Serves(l, Capital.Position, site.Position));

    private bool AssignTruck(Project p, OrderLine line, Seller seller, Route route)
    {
        var depot = State.Fleet!;
        var order = p.Order!;
        if (depot.Trips.Count + depot.Workshop.Count >= depot.Trucks && depot.Workshop.Count > 0)
        { order.Wait = SupplyWait.Workshop; return false; }
        if (depot.Trips.Count >= depot.Drivers)
        {
            order.Wait = depot.Drivers < depot.Trucks ? SupplyWait.Driver : SupplyWait.Truck;
            return false;
        }
        var pickup = RouteFor(Capital.Position, seller.Position);
        var back = RouteFor(p.Position, Capital.Position);
        long go = FuelFor(pickup), loaded = FuelFor(route), home = FuelFor(back);
        // Also cover an empty return from the pickup point if the order is cancelled.
        if (go + Math.Max(go, loaded + home) > depot.Stock[Fuel] - depot.Trips.Sum(t => t.CommittedFuel()))
        {
            order.Wait = SupplyWait.Fuel;
            return false;
        }
        long arrive = Hour + (go == 0 ? 0 : pickup.Hours);
        long start = arrive + Trucks.HandlingHours;
        long unload = start + route.Hours;
        if (RampLeft(Capital.Hub, start) < line.Grams || RampLeft(CityById(p.CityId)!.Hub, unload) < line.Grams)
        { order.Wait = SupplyWait.Ramp; return false; }
        long leave = unload + Trucks.HandlingHours;
        var trip = new TruckTrip
        {
            Source = seller.Position, Destination = p.Position, Id = NextId(), ProjectId = p.Id, Start = Hour, Pickup = arrive, Depart = start, Arrival = unload,
            PickupRoads = pickup.Roads, ReturnRoads = back.Roads,
            ReturnStart = leave, Free = leave + (home == 0 ? 0 : back.Hours),
            EmptyFuel = go, CargoFuel = loaded, ReturnFuel = home
        };
        depot.Trips.Add(trip);
        line.TripId = trip.Id;
        order.Wait = SupplyWait.Loading;
        return true;
    }

    private void AbortPickup(OrderLine line)
    {
        var trip = State.Fleet!.Trips.Single(t => t.Id == line.TripId);
        trip.Aborted = true;
        trip.CargoFuel = 0;
        trip.ReturnFuel = trip.EmptyFuel;
        trip.ReturnStart = Math.Max(trip.Pickup, Hour);
        trip.Arrival = trip.Depart = trip.ReturnStart;
        trip.Free = trip.ReturnStart + (trip.Pickup - trip.Start);
        if (trip.Free <= Hour) State.Fleet.Trips.Remove(trip);
    }

    private void AdvanceFleet()
    {
        if (State.Fleet is not { } depot) return;
        // Difference of cumulative totals avoids a rounding loss on every simulated hour.
        long Used(long grams, long start, long end) => Hour <= start ? 0 : Hour >= end ? grams :
            (long)((Int128)grams * (Hour - start) / (end - start));
        foreach (var t in depot.Trips)
        {
            long total = Used(t.EmptyFuel, t.Start, t.Pickup) + t.BurnAtNode + Used(t.CargoFuel - t.BurnAtNode, Math.Max(t.Depart, t.Resumed), t.Arrival)
                + Used(t.ReturnFuel, t.ReturnStart, t.Free);
            long burn = total - t.Burned;
            if (burn == 0) continue;
            State.Oil.Burned += TakeStock(depot.Stock, depot.Lots, Fuel, burn).Sum(l => l.DomesticFuel);
            State.Consumed[Fuel] += burn;
            depot.UsedFuel += burn;
            depot.MileageM += burn * 1000 / Trucks.FuelGramsPerKm;
            t.Burned = total;
        }
        depot.Workshop.RemoveAll(at => at <= Hour);
        long bill = depot.Trips.Count * Math.Max(LegalWage(Capital), CityWage(Capital));
        long cash = State.Ledger.Balance(Ledger.Carrier);
        if (bill > cash) SubsidizeDepot(bill - cash);
        long paid = Math.Min(bill, State.Ledger.Balance(Ledger.Carrier));
        long tax = paid * PolicyValue(PolicyKind.IncomeTax) / 1000;
        Pay(Ledger.Carrier, Ledger.CityAccount(Capital.Id), paid - tax, MoneyReason.Wages);
        Pay(Ledger.Carrier, Ledger.Treasury, tax, MoneyReason.IncomeTax);
        Capital.IncomeToday += paid - tax;
        Attribute(Capital, IncomeSource.Labor, paid - tax);
        State.StateIncomeToday += tax;
        depot.Trips.RemoveAll(t => t.Free <= Hour);
        long meter = depot.MileageM;
        Service(Capital, depot.Workshop, ref meter, depot.Trucks - depot.Trips.Count - depot.Workshop.Count, Ledger.Carrier);
        depot.MileageM = meter;
    }

    private FleetView FleetPicture()
    {
        var d = State.Fleet;
        return new FleetView(d?.Trucks ?? 0, d?.Drivers ?? 0, d?.Trips.Count ?? 0, d?.Trips.Min(t => (long?)t.Free),
            (d?.Stock[Fuel] ?? 0) / 1000, (d?.Trips.Sum(t => t.CommittedFuel()) ?? 0) / 1000, (d?.InTransit ?? 0) / 1000,
            (d?.UsedFuel ?? 0) / 1000, State.Ledger.Balance(Ledger.Carrier), TruckPackage, RefillCost,
            d?.Workshop.Count ?? 0, d?.Trips.Select(t =>
            {
                Dir Position(Dir a, Dir b, long first, long last) => Geography.Between(a, b, Math.Clamp((Hour - first) / (double)Math.Max(1, last - first), 0, 1));
                var at = Hour < t.Depart ? Position(Capital.Position, t.Source, t.Start, t.Pickup) :
                    Hour < t.Arrival ? Position(t.Source, t.Destination, t.Depart, t.Arrival) :
                    Position(t.Aborted ? t.Source : t.Destination, Capital.Position, t.ReturnStart, t.Free);
                if (Hour >= t.Depart && Hour < t.Arrival && State.Shipments.FirstOrDefault(x => x.TripId == t.Id) is { } cargo)
                    at = CargoView(cargo).Position;
                return new RunView(t.Id, t.Start, t.Depart, t.Arrival, t.Free, at,
                    (State.Shipments.FirstOrDefault(s => s.TripId == t.Id)?.Grams ?? 0) / 1000, 1);
            }).ToArray() ?? []);
    }

    private void CheckFleet()
    {
        if (State.Fleet is not { } d) return;
        if (d.Trucks < 1 || d.Drivers < 0 || d.Drivers > d.Trucks || d.Trips.Count + d.Workshop.Count > d.Trucks ||
            d.PurchaseCost <= 0 || d.EmptyKg <= 0 || d.InTransit < 0 || d.UsedFuel < 0 ||
            d.Stock[Fuel] < d.Trips.Sum(t => t.CommittedFuel()) || d.Trips.Select(t => t.Id).Distinct().Count() != d.Trips.Count)
            throw new InvalidOperationException("Invalid construction fleet.");
        foreach (var t in d.Trips)
            if (t.Id <= 0 || t.Start > Hour || t.Pickup < t.Start || t.Depart < t.Pickup || t.Arrival < t.Depart ||
                t.ReturnStart < t.Arrival || t.Free < t.ReturnStart || t.Free <= Hour || t.Burned < 0 || t.RemainingFuel() < 0 ||
                (!t.Aborted && t.ShipmentId == 0 && !State.Projects.Any(p => p.Id == t.ProjectId && p.Order!.Pending.Any(l => l.TripId == t.Id))) ||
                (t.ShipmentId != 0 && Hour < t.Arrival && !State.Shipments.Any(s => s.Id == t.ShipmentId && s.TripId == t.Id &&
                    s.ArriveHour == t.Arrival && s.Grams <= Kg(Trucks.PayloadKg))))
                throw new InvalidOperationException("Invalid truck trip.");
    }
}
