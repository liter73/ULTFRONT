using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed class FreightHub
{
    public int RatePermille { get; set; } = 1000;
    public long OperatingCost { get; set; }
    public long Revenue { get; set; }
    public int Trucks { get; set; }
    public int Drivers { get; set; }
    public long PurchaseCost { get; set; }
    public long EmptyKg { get; set; }
    public long[] Stock { get; set; } = [];
    public long[] Incoming { get; set; } = [];
    public List<StockLot> Lots { get; set; } = [];
    public int WarehouseGood { get; set; } = -1;
    public long SubsidizedFrom { get; set; }
    public long MileageM { get; set; }
    public long Burned { get; set; }
    public long MaintenancePaid { get; set; }
    public List<long> Workshop { get; set; } = [];
    public List<HaulRun> Runs { get; set; } = [];
    public SortedDictionary<long, long> Ramp { get; set; } = new();
}

public sealed class HaulRun
{
    public long Id { get; init; }
    public Dir From { get; init; }
    public Dir To { get; init; }
    public long Start { get; init; }
    public long Pickup { get; init; }
    public long Depart { get; set; }
    public long Arrival { get; set; }
    public long Return { get; set; }
    public long Free { get; set; }
    public long AccessFuel { get; init; }
    public long Resumed { get; set; }
    public long BurnAtNode { get; set; }
    public long CargoFuel { get; set; }
    public long BackFuel { get; set; }
    public long Burned { get; set; }
    public bool Feeder { get; init; }
    public long[] EmptyRoads { get; set; } = [];
    public long Load { get; set; }
    public int Good { get; init; }
    public bool Express { get; init; }
    public List<long> Manifest { get; set; } = [];
    public long Held() => AccessFuel + CargoFuel + BackFuel - Burned;
}

internal sealed record FreightBooking(long Hub, long Receiver, int Delay, int Access, int ReturnHours,
    long AccessFuel, long CargoFuel, long ReturnFuel, long[] EmptyRoads, long Room, bool Express, bool Public, long Share, int Discount);

public sealed record HubView(long CityId, int Trucks, int Drivers, int Busy, int Repair, long FuelKg, long IncomingKg,
    long UsedKg, long ServiceCost, int Bin, long StoredKg, long SubsidyFrom, long RampKg, RunView[] Trips);
public sealed record RunView(long Id, long Start, long Depart, long Arrival, long Free, Dir At, long Kg, int Loads);

public sealed partial class ColonyWorld
{
    private void OpenHub(City city)
    {
        // The arriving expedition pays for a finite fleet and first fill. No debit to settlers' cash.
        int count = Trucks.LocalTrucks;
        var hub = city.Hub = new FreightHub { Trucks = count, EmptyKg = count * Trucks.EmptyKg,
            PurchaseCost = Credits(count * Trucks.TruckCost), Stock = Goods(), Incoming = Goods() };
        long fuel = Kg(count * Trucks.FuelBatchKg), price = Value(fuel, Trucks.FuelPrice);
        Pay(Ledger.Galaxy, Ledger.Transit, hub.PurchaseCost + price + Credits(count * Trucks.WorkingCapital), MoneyReason.Endowment);
        Pay(Ledger.Transit, Ledger.Galaxy, hub.PurchaseCost, MoneyReason.VehiclePurchase);
        Pay(Ledger.Transit, Ledger.Galaxy, price, MoneyReason.Import, Fuel, fuel);
        AddStock(hub.Stock, hub.Lots, Fuel, NewLot(Fuel, fuel, 0, 1000, price));
        State.ExternalInflow[Fuel] += fuel;
        State.ImportedToday[Fuel] += fuel;
        State.ImportSpendToday += price;
    }

    public CommandResult BuildWarehouse(long cityId, int good)
    {
        var city = CityById(cityId);
        if (city == null || city.Hub.WarehouseGood >= 0 || good < 0 || good >= goodCount || IsService(good) || good == Fuel || good == steel)
            return CommandResult.Fail("Требуется свободная площадка и складской товар.");
        long cost = Credits(Trucks.WarehouseCost);
        if (State.Ledger.Balance(Ledger.Treasury) < cost) return CommandResult.Fail("Не хватает денег на склад.");
        Pay(Ledger.Treasury, Ledger.Galaxy, cost, MoneyReason.Warehouse);
        city.Hub.WarehouseGood = good;
        return new(true, "Модульный склад заказан. Запас будет закуплен на местном рынке.");
    }

    public CommandResult SubsidizeRoute(long from, long to)
    {
        if (CityById(to) is not { } target || from == to || (from != 0 && CityById(from) == null))
            return CommandResult.Fail("Выберите два разных узла.");
        target.Hub.SubsidizedFrom = from;
        return new(true, from == 0 ? "Субсидия снята." : "Казна компенсирует часть тарифа по этому направлению.");
    }

    private long RampLeft(FreightHub hub, long hour) => Math.Max(0, Kg(Trucks.RampKgPerHour) - hub.Ramp.GetValueOrDefault(hour));
    private static void BookRamp(FreightHub hub, long hour, long grams) =>
        hub.Ramp[hour] = checked(hub.Ramp.GetValueOrDefault(hour) + grams);

    private Route LocalAccess(City city, Route path)
    {
        if (city.StreetLevel == 0 || path.RoadKm > 0 || path.OffroadKm == 0) return path;
        var access = AccessOf(city);
        double local = Math.Min(path.OffroadKm, access.ReachKm);
        double effective = path.OffroadKm - local + local * 1000 / access.SpeedPermille;
        return path with { Hours = Math.Max(1, (int)Math.Ceiling(effective / Config.Transport.OffroadKmh)) };
    }

    private Route? QuoteGround(Buyer buyer, Seller? seller, int g, Route path, GoodsOrder order)
    {
        var from = seller?.Position ?? Capital.Position;
        var home = CityById(seller?.CityId ?? Capital.Id)!;
        var receiver = buyer.Kind == BuyerKind.Foreign ? null : CityById(order.CityId);
        var hub = home.Hub;
        if (buyer.Kind == BuyerKind.Hub && seller == null || DistanceKm(from, buyer.Position) < 0.001)
            return path; // On-site handover. An external fuel drum lands directly in the receiving hub.
        bool express = buyer.Policy == Procurement.Express;
        bool usePublic = !express && State.Fleet != null && seller != null &&
            (buyer.Kind == BuyerKind.Depot || (buyer.Kind == BuyerKind.Enterprise && Config.Goods[g].Id == "oil"));
        if (usePublic) home = Capital;
        hub = home.Hub;
        long lead = seller == null ? Config.Galactic.DeliveryHours : 0;
        var access = LocalAccess(home, RouteFor(home.Position, from));
        var back = LocalAccess(home, RouteFor(buyer.Position, home.Position));
        if (usePublic && (WaterOn(access, home.Position, from) || WaterOn(back, buyer.Position, home.Position)))
        { order.Wait = SupplyWait.Crossing; return null; }
        path = LocalAccess(home, path);
        int pickup = access.RoadKm + access.OffroadKm < .001 ? 0 : access.Hours;
        int delay = pickup + (express ? 0 : Trucks.HandlingHours);
        long depart = Hour + lead + delay;
        long due = depart + path.Hours;
        long ramp = RampLeft(hub, depart);
        if (receiver != null) ramp = Math.Min(ramp, RampLeft(receiver.Hub, due));
        if (ramp <= 0) { order.Wait = SupplyWait.Ramp; return null; }
        long go = FuelFor(access), load = FuelFor(path), ret = FuelFor(back);
        long per = go + load + ret;
        int free;
        long available;
        HaulRun? share = null;
        if (usePublic)
        {
            var fleet = State.Fleet!;
            free = Math.Min(fleet.Trucks - fleet.Workshop.Count, fleet.Drivers) - fleet.Trips.Count;
            available = fleet.Stock[Fuel] - fleet.Trips.Sum(t => t.CommittedFuel());
        }
        else
        {
            free = Math.Min(hub.Drivers, hub.Trucks - hub.Workshop.Count) - hub.Runs.Count;
            available = AvailableFuel(home);
            share = hub.Runs.FirstOrDefault(t => t.Start == Hour + lead && t.From == from && t.To == buyer.Position &&
                t.Depart == depart && t.Arrival == due && t.Good == g && t.Load < Kg(Trucks.PayloadKg));
            if (!express && hub.Trucks > 1 && hub.Runs.All(r => !r.Express)) free--; // One reserve vehicle is available for urgent dispatch.
        }
        if (share == null && free <= 0)
        {
            order.Wait = (usePublic ? State.Fleet!.Workshop : hub.Workshop).Count > 0 ? SupplyWait.Workshop :
                (usePublic ? State.Fleet!.Drivers < State.Fleet.Trucks : hub.Drivers < hub.Trucks) ? SupplyWait.Driver : SupplyWait.Truck;
            return null;
        }
        if (share == null && available < per) { order.Wait = SupplyWait.Fuel; return null; }
        long room = share != null ? Kg(Trucks.PayloadKg) - share.Load :
            Kg(Trucks.PayloadKg) * Math.Min(usePublic ? 1 : free, per == 0 ? int.MaxValue : available / per);
        int discount = receiver?.Hub.SubsidizedFrom == home.Id ? Trucks.SubsidyPermille : 0;
        double rate = path.CostPerKg * (usePublic ? 1 : hub.RatePermille / 1000.0) * (express ? Trucks.ExpressPermille / 1000.0 : 1);
        if (discount > 0 && State.Ledger.Balance(Ledger.Treasury) < Math.Ceiling(Math.Min(ramp, room) * rate / 1000))
            discount = 0;
        var booking = new FreightBooking(home.Id, receiver?.Id ?? 0, delay, pickup, ret == 0 ? 0 : back.Hours,
            go, load, ret, [..access.Roads, ..back.Roads], Math.Min(ramp, room), express, usePublic, share?.Id ?? 0, discount);
        return path with { Booking = booking, CostPerKg = rate * (1000 - discount) / 1000 };
    }

    private long ReserveRun(FreightBooking b, Shipment s)
    {
        var hub = CityById(b.Hub)!.Hub;
        long start = s.DepartHour - b.Delay;
        if (b.Share != 0)
        {
            var shared = hub.Runs.Single(t => t.Id == b.Share);
            shared.Manifest.Add(s.Id);
            shared.Load += s.Grams;
            return shared.Id;
        }
        long leave = s.ArriveHour + Trucks.HandlingHours;
        long id = NextId();
        if (b.Public)
        {
            State.Fleet!.Trips.Add(new TruckTrip { Source = s.From, Destination = s.To, Id = id, Start = start, Pickup = start + b.Access, Depart = s.DepartHour,
                Arrival = s.ArriveHour, ReturnStart = leave, Free = leave + b.ReturnHours, EmptyFuel = b.AccessFuel,
                CargoFuel = b.CargoFuel, ReturnFuel = b.ReturnFuel, ReturnRoads = b.EmptyRoads, ShipmentId = s.Id });
        }
        else
        {
            hub.Runs.Add(new HaulRun { Id = id, Start = start, Pickup = start + b.Access, Depart = s.DepartHour,
                From = s.From, To = s.To, Arrival = s.ArriveHour, Return = leave, Free = leave + b.ReturnHours,
                AccessFuel = b.AccessFuel, CargoFuel = b.CargoFuel, BackFuel = b.ReturnFuel, EmptyRoads = b.EmptyRoads,
                Load = s.Grams, Good = s.Good, Express = b.Express, Manifest = [s.Id] });
        }
        return id;
    }

    private void ShipParts(Shipment original, Route route, OrderLine line)
    {
        var b = route.Booking;
        if (b != null)
        {
            BookRamp(CityById(b.Hub)!.Hub, original.DepartHour, original.Grams);
            if (b.Receiver != 0) BookRamp(CityById(b.Receiver)!.Hub, original.ArriveHour, original.Grams);
        }
        long remaining = original.Grams;
        long[]? stock = null;
        var lots = original.Lots;
        var shares = original.FamilyShares.ToArray();
        while (remaining > 0)
        {
            var s = original;
            long take = b == null ? remaining : Math.Min(remaining, Kg(Trucks.PayloadKg));
            if (stock != null || take < remaining)
            {
                if (stock == null) { stock = Goods(); stock[original.Good] = original.Grams; }
                s = original with { Id = remaining == original.Grams ? original.Id : NextId(), Grams = take,
                    Lots = TakeStock(stock, lots, original.Good, take) };
                if (shares.Length > 0)
                {
                    s.FamilyShares = Split(take, shares);
                    for (int i = 0; i < shares.Length; i++) shares[i] -= s.FamilyShares[i];
                }
            }
            if (b != null) s.TripId = ReserveRun(b, s);
            line.Shipments.Add(s.Id);
            State.Shipments.Add(s);
            remaining -= take;
        }
    }

    private void Service(City city, List<long> workshop, ref long meters, int available, long account)
    {
        long interval = Trucks.ServiceKm * 1000L;
        while (meters >= interval && available-- > 0)
        {
            long cost = Credits(Trucks.ServiceCost);
            if (State.Ledger.Balance(account) < cost) break;
            var shop = State.Enterprises.FirstOrDefault(e => e.CityId == city.Id && e.Type == "repair-shop" && !e.Suspended && e.Workers > 0);
            Pay(account, shop == null ? Ledger.Galaxy : Ledger.EnterpriseAccount(shop.Id), cost, MoneyReason.VehicleService);
            if (shop != null) shop.RevenueToday += cost;
            workshop.Add(Hour + Trucks.ServiceHours);
            city.Hub.MaintenancePaid += cost;
            if (account == Ledger.Transit) city.Hub.OperatingCost += cost;
            meters -= interval;
        }
    }

    private void AdvanceFreight()
    {
        foreach (var city in State.Cities)
        {
            var h = city.Hub;
            h.Ramp.Remove(Hour - 1);
            h.Workshop.RemoveAll(t => t <= Hour);
            long meter = h.MileageM;
            int moving = 0;
            foreach (var r in h.Runs)
            {
                if (r.Start >= Hour) continue;
                moving++;
                long total = FuelUsed(r.AccessFuel, r.Start, r.Pickup) + r.BurnAtNode + FuelUsed(r.CargoFuel - r.BurnAtNode, Math.Max(r.Depart, r.Resumed), r.Arrival) +
                    FuelUsed(r.BackFuel, r.Return, r.Free);
                long burn = total - r.Burned;
                if (burn == 0) continue;
                h.OperatingCost += LotCost(TakeStock(h.Stock, h.Lots, Fuel, burn));
                h.Burned += burn;
                r.Burned = total;
                meter += burn * 1000 / Trucks.FuelGramsPerKm;
                State.Consumed[Fuel] += burn;
            }
            h.Runs.RemoveAll(t => t.Free <= Hour);
            Service(city, h.Workshop, ref meter, h.Trucks - h.Workshop.Count - h.Runs.Count, Ledger.Transit);
            h.MileageM = meter;
            long bill = moving * Math.Max(LegalWage(city), CityWage(city));
            h.OperatingCost += bill;
            if (Hour % HoursPerDay == 0)
            {
                // Cost recovery per unit of actual traffic. Smooth over the same window as sales.
                int days = Config.Market.SalesMemoryDays;
                if (h.Revenue > 0)
                {
                    long target = (long)Math.Min(100_000, Math.Ceiling(h.RatePermille * (double)h.OperatingCost / h.Revenue));
                    h.RatePermille = (int)Math.Max(1000, (h.RatePermille * (days - 1) + target) / days);
                }
                h.Revenue = h.OperatingCost = 0;
            }
            long paid = Math.Min(bill, State.Ledger.Balance(Ledger.Transit));
            long tax = paid * PolicyValue(PolicyKind.IncomeTax) / 1000;
            Pay(Ledger.Transit, Ledger.CityAccount(city.Id), paid - tax, MoneyReason.Wages);
            Pay(Ledger.Transit, Ledger.Treasury, tax, MoneyReason.IncomeTax);
            city.IncomeToday += paid - tax;
            Attribute(city, IncomeSource.Labor, paid - tax);
            State.StateIncomeToday += tax;
        }
    }

    private long FuelUsed(long grams, long start, long end) => Hour <= start ? 0 : Hour >= end ? grams :
        (long)((Int128)grams * (Hour - start) / (end - start));

    private HubView[] FreightPicture() => State.Cities.Select(c =>
    {
        var h = c.Hub;
        var runs = h.Runs.Select(r =>
        {
            Dir At(Dir a, Dir b, long begin, long end) => Geography.Between(a, b, Math.Clamp((Hour - begin) / (double)Math.Max(1, end - begin), 0, 1));
            Dir pos = Hour < r.Depart ? At(c.Position, r.From, r.Start, r.Pickup) : Hour <= r.Arrival ?
                At(r.From, r.To, r.Depart, r.Arrival) : At(r.To, c.Position, r.Return, r.Free);
            if (!r.Feeder && Hour >= r.Depart && Hour < r.Arrival && State.Shipments.FirstOrDefault(x => x.TripId == r.Id) is { } cargo)
                pos = CargoView(cargo).Position;
            return new RunView(r.Id, r.Start, r.Depart, r.Arrival, r.Free, pos, r.Load / 1000, r.Manifest.Count);
        }).ToArray();
        return new HubView(c.Id, h.Trucks, h.Drivers, h.Runs.Count, h.Workshop.Count, h.Stock[Fuel] / 1000, h.Incoming[Fuel] / 1000,
            h.Burned / 1000, h.MaintenancePaid, h.WarehouseGood, h.WarehouseGood < 0 ? 0 : h.Stock[h.WarehouseGood] / 1000,
            h.SubsidizedFrom, h.Ramp.GetValueOrDefault(Hour) / 1000, runs);
    }).ToArray();

    private void CheckFreight()
    {
        foreach (var city in State.Cities)
        {
            var h = city.Hub;
            if (h.Stock.Length != goodCount || h.Incoming.Length != goodCount || h.Incoming.Any(x => x < 0) ||
                h.Runs.Count + h.Workshop.Count > h.Trucks || h.Drivers > h.Trucks || AvailableFuel(city) < 0 ||
                h.Ramp.Any(x => x.Value < 0 || x.Value > Kg(Trucks.RampKgPerHour)) ||
                h.Runs.Select(t => t.Id).Distinct().Count() != h.Runs.Count)
                throw new InvalidOperationException("Transport capacity exceeded.");
            foreach (var r in h.Runs)
                if (r.Load > Kg(Trucks.PayloadKg) || r.Load <= 0 || r.Held() < 0 || r.Pickup < r.Start || r.Depart < r.Pickup ||
                    r.Arrival <= r.Depart || r.Return < r.Arrival || r.Free <= Hour || r.Free < r.Return || r.Manifest.Count == 0 ||
                    (!r.Feeder && r.Arrival > Hour && r.Manifest.Sum(id => State.Shipments.Single(s => s.Id == id && s.TripId == r.Id).Grams) != r.Load))
                    throw new InvalidOperationException("Invalid freight manifest.");
        }
    }
}
