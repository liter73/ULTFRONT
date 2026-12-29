using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed partial class ColonyWorld
{
    // An entry in the current hour has already happened. Let the vehicle leave that section.
    public CommandResult EmergencyCloseRoad(long id)
    {
        var road = State.Roads.FirstOrDefault(r => r.Id == id);
        if (road == null || road.Damaged || RepairFor(road) != null)
            return CommandResult.Fail("Участок недоступен.");
        road.Closed = road.Damaged = true;
        NetworkChanged();
        int affected = 0;
        foreach (var s in State.Shipments)
        {
            int stop = Array.FindIndex(s.Path, l => l.Road == id && s.DepartHour + (long)Math.Floor(l.Start) > Hour);
            if (stop < 0) continue;
            foreach (var l in s.Path.Skip(stop).Where(l => l.Road > 0))
            {
                var entries = State.Roads.Single(r => r.Id == l.Road).Entries;
                long at = s.DepartHour + (long)Math.Floor(l.Start);
                entries[at] -= s.Grams;
                if (entries[at] == 0) entries.Remove(at);
            }
            if (s.DivertAt == null && s.BuyerKind != BuyerKind.Foreign)
            {
                var ramp = CityById(OrderOf(s).CityId)!.Hub.Ramp;
                ramp[s.ArriveHour] -= s.Grams;
                if (ramp[s.ArriveHour] == 0) ramp.Remove(s.ArriveHour);
            }
            var leg = s.Path[stop];
            s.DivertAt = s.DepartHour + (long)Math.Ceiling(leg.Start);
            s.SafeNode = leg.From;
            s.Path = s.Path[..stop];
            affected++;
        }
        // Unpaid loads may be put back on the market. Pickup trips return empty.
        foreach (var p in State.Projects.Where(p => p.Order != null))
            foreach (var line in p.Order!.Pending)
                if (line.TripId != 0 && State.Fleet!.Trips.Single(t => t.Id == line.TripId).PickupRoads.Contains(id))
                    ReleaseSteel(line);
        string text = $"Авария на участке №{id}. Партий до безопасного узла — {affected}. Для открытия нужен ремонт.";
        Log(text);
        return new(true, text);
    }

    private void DivertShipments()
    {
        if (!State.Shipments.Any(s => s.DivertAt <= Hour)) return;
        foreach (var group in State.Shipments.Where(s => s.DivertAt <= Hour).GroupBy(s => s.TripId))
        {
            var first = group.First();
            long grams = group.Sum(s => s.Grams);
            var depot = State.Fleet;
            var truck = depot?.Trips.FirstOrDefault(t => t.Id == group.Key);
            var home = truck == null ? State.Cities.Single(c => c.Hub.Runs.Any(t => t.Id == group.Key)) : Capital;
            var run = truck == null ? home.Hub.Runs.Single(r => r.Id == group.Key) : null;
            var next = RouteFor(first.SafeNode, first.To);
            var back = RouteFor(first.To, home.Position);
            long prior = truck?.CargoFuel ?? run!.CargoFuel;
            long total = prior + (truck?.ReturnFuel ?? run!.BackFuel);
            long before = truck?.BurnAtNode ?? run!.BurnAtNode;
            long resumed = truck?.Resumed ?? run!.Resumed;
            long spent = before + FuelUsed(prior - before, Math.Max(first.DepartHour, resumed), first.ArriveHour);
            long free = truck == null ? AvailableFuel(home) : depot!.Stock[Fuel] - depot.Trips.Sum(t => t.CommittedFuel());
            long due = Hour + next.Hours;
            var arrivals = group.Where(s => s.BuyerKind != BuyerKind.Foreign).GroupBy(s => OrderOf(s).CityId).ToArray();
            bool canGo = !WaterOn(next, first.SafeNode, first.To) && !WaterOn(back, first.To, home.Position) &&
                FuelFor(next) + FuelFor(back) <= total - spent + free && RoadRoom(next) >= grams &&
                arrivals.All(a => RampLeft(CityById(a.Key)!.Hub, due) >= a.Sum(s => s.Grams));
            if (canGo)
            {
                foreach (var (road, at) in Entries(next, false))
                    road.Entries[at] = road.Entries.GetValueOrDefault(at) + grams;
                foreach (var a in arrivals) BookRamp(CityById(a.Key)!.Hub, due, a.Sum(s => s.Grams));
            }
            else due = Hour + 1; // Retry from rest on the following simulation hour.
            long cargo = spent + (canGo ? FuelFor(next) : 0);
            long ret = canGo ? FuelFor(back) : 0;
            long leave = due + Trucks.HandlingHours;
            long ready = leave + (ret > 0 ? back.Hours : 0);
            if (truck != null)
            {
                truck.CargoFuel = cargo;
                truck.BurnAtNode = spent;
                truck.Resumed = Hour;
                truck.ReturnFuel = ret;
                truck.ReturnRoads = canGo ? back.Roads : [];
                truck.Arrival = due;
                truck.ReturnStart = leave;
                truck.Free = ready;
            }
            else
            {
                run!.CargoFuel = cargo;
                run.BurnAtNode = spent;
                run.Resumed = Hour;
                run.BackFuel = ret;
                run.EmptyRoads = canGo ? back.Roads : [];
                run.Arrival = due;
                run.Return = leave;
                run.Free = ready;
            }
            foreach (var s in group)
            {
                s.ArriveHour = due;
                var line = OrderOf(s).Lines[s.OrderLine - 1];
                line.ArrivalHour = State.Shipments.Where(x => line.Shipments.Contains(x.Id)).Max(x => x.ArriveHour);
                if (!canGo) continue;
                long offset = Hour - s.DepartHour;
                var path = new List<JourneyLeg>(s.Path);
                double reached = path.Count == 0 ? 0 : path[^1].End;
                if (reached < offset) path.Add(new(s.SafeNode, s.SafeNode, reached, offset, 0));
                if (next.Legs.Length == 0) path.Add(new(s.SafeNode, s.To, offset, offset + next.Hours, 0));
                else path.AddRange(next.Legs.Select(l => l with { Start = l.Start + offset, End = l.End + offset }));
                s.Path = path.ToArray();
                s.ViaRoad = s.Path.Any(l => l.Road > 0);
                s.DivertAt = null;
            }
        }
    }

    public CommandResult RemoveRoad(long id)
    {
        var road = State.Roads.FirstOrDefault(r => r.Id == id);
        if (road is not { Closed: true } || RepairFor(road) != null || ClearAt(road) > Hour || road.Entries.Count != 0)
            return CommandResult.Fail("Нужен закрытый участок без ремонта и согласованных рейсов.");
        State.Roads.Remove(road);
        State.RoadNodes.RemoveAll(n => (n.Id == road.A || n.Id == road.B) && State.Roads.All(r => r.A != n.Id && r.B != n.Id));
        NetworkChanged();
        return new(true, "Участок исключён из сети.");
    }
}
