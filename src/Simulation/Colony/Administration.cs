using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public enum Priority { Market, Food, Extraction, Manufacturing }

public sealed class Region
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public Priority Priority { get; set; }
    public int DailyAid { get; set; }
    public long PaidYesterday { get; set; }
}

public sealed class Neighbor
{
    public string Name { get; set; } = "";
    public Dir Center { get; set; }
    public int Population { get; set; }
    public int Capacity { get; set; }
    public bool Trade { get; set; }
    public long ImportedKg { get; set; }
}

public sealed record NeighborView(string Name, Dir Center, int Population, double Radius, bool Trade, long ImportedKg);
public sealed record RegionView(long Id, string Name, Priority Priority, int DailyAid, long PaidYesterday,
    long[] Cities, long Population, long Jobs, int Firms, long Cash, int Wellbeing);
public sealed record District(long CityId, long RegionId, Dir Center, double Radius);
public sealed record Atlas(Geography Terrain, District[] Districts, RegionView[] Regions, NeighborView[] Neighbors)
{
    public static District? DistrictAt(District[] districts, Dir at, double radius)
    {
        District? best = null;
        double distance = double.MaxValue;
        foreach (var area in districts)
        {
            double km = area.Center.AngleTo(at)*radius;
            if (km <= area.Radius && km < distance) { distance = km; best = area; }
        }
        return best;
    }
}

public sealed partial class ColonyWorld
{
    public Geography Terrain { get; }
    private void NewRegion(City c)
    {
        c.RegionId = c.Id;
        State.Regions.Add(new Region { Id = c.Id, Name = State.Regions.Count == 0 ? "Столичный край" : $"Округ {c.Name}" });
    }
    private void InitNeighbors()
    {
        if (RadiusKm < 350) return;
        foreach (var name in new[] { "Союз Лирии", "Республика Вельт" })
        {
            for (int i = 0; i < 160; i++)
            {
                double angle = Math.Min(2.8,(550 + i*11)/RadiusKm);
                var site = Capital.Position.Offset((State.Neighbors.Count == 0 ? 1.24 : 4.7) + i*2.39996,angle);
                var land = Terrain.At(site);
                if (!land.Arable || State.Neighbors.Any(n => DistanceKm(n.Center,site) < 510) ||
                    State.Cities.Any(c => DistanceKm(c.Position,site) < 410) ||
                    State.Projects.Any(p => DistanceKm(p.Position,site) < 310)) continue;
                State.Neighbors.Add(new Neighbor { Name = name, Center = site, Population = 3700 + 500*State.Neighbors.Count,
                    Capacity = 5900 + land.Moisture*45 });
                break;
            }
        }
    }

    private static double Reach(Neighbor n) => 125 + 10*(n.Population/1000);
    private bool Foreign(Dir at) => State.Neighbors.Any(n => DistanceKm(n.Center,at) <= Reach(n));
    private Region RegionOf(City city) => State.Regions.First(r => r.Id == city.RegionId);
    private bool Favored(Enterprise e, Priority p) => p switch
    {
        Priority.Food => e.Type == "farm",
        Priority.Extraction => e.Cell != null,
        Priority.Manufacturing => types[e.Type].Inputs.Length != 0,
        _ => false
    };

    public CommandResult Govern(long id, Priority priority, int aid, string name)
    {
        var r = State.Regions.Find(x => x.Id == id);
        if (r == null || !Enum.IsDefined(priority) || aid is < 0 or > 1000 || string.IsNullOrWhiteSpace(name)
            || name.Trim().Length > 32 || name.Any(char.IsControl)) return CommandResult.Fail("Проверьте параметры региона.");
        if (State.Regions.Any(x => x != r && x.Name.Equals(name.Trim(),StringComparison.OrdinalIgnoreCase)))
            return CommandResult.Fail("Такой регион уже существует.");
        r.Name = name.Trim(); r.Priority = priority; r.DailyAid = aid;
        foreach (var c in State.Cities.Where(c => c.RegionId == id)) AllocateLabor(c);
        Log($"Обновлено управление регионом «{r.Name}».");
        return new(true,"Региональные настройки применены.");
    }

    public CommandResult MoveCity(long cityId, long destination)
    {
        if (CityById(cityId) is not City c) return CommandResult.Fail("Город не найден.");
        var previous = RegionOf(c);
        if (destination == 0)
        {
            if (State.Cities.Count(x => x.RegionId == previous.Id) < 2)
                return CommandResult.Fail("У города уже отдельный регион.");
            long next = NextId();
            State.Regions.Add(new Region { Id = next, Name = $"Округ №{next}" });
            destination = next;
        }
        if (!State.Regions.Any(r => r.Id == destination) || destination == previous.Id)
            return CommandResult.Fail("Выберите другой регион.");
        c.RegionId = destination;
        if (State.Cities.All(x => x.RegionId != previous.Id)) State.Regions.Remove(previous);
        AllocateLabor(c);
        Log($"Город «{c.Name}» входит в регион «{RegionOf(c).Name}».");
        return new(true,"Границы региона обновлены.");
    }

    public CommandResult SetTrade(int index, bool enabled)
    {
        if (index < 0 || index >= State.Neighbors.Count) return CommandResult.Fail("Государство не найдено.");
        State.Neighbors[index].Trade = enabled;
        return new(true,enabled ? "Открыт экспорт излишков стали." : "Экспорт остановлен.");
    }

    private void CloseRegions()
    {
        foreach (var r in State.Regions)
        {
            r.PaidYesterday = 0;
            if (r.DailyAid == 0) continue;
            var members = State.Cities.Where(c => c.RegionId == r.Id && c.Population > 0).ToArray();
            long count = members.Sum(c => c.Population), left = Math.Min(Credits(r.DailyAid),State.Ledger.Balance(Ledger.Treasury));
            foreach (var c in members)
            {
                long part = (long)((Int128)left*c.Population/count);
                Pay(Ledger.Treasury,Ledger.CityAccount(c.Id),part,MoneyReason.RegionalAid);
                c.IncomeToday += part; Attribute(c,IncomeSource.Transfer,part);
                State.StateSpendingYesterday += part;
                r.PaidYesterday += part; left -= part; count -= c.Population;
            }
        }
    }

    private void SettleExports()
    {
        double neighborSteel = OpeningPrices(Config)[steel]*4.0;
        foreach (var n in State.Neighbors)
        {
            // External states have an aggregate civilian economy. Only completed deliveries support growth.
            int limit = n.Capacity + (int)Math.Min(2500,n.ImportedKg/50);
            int next = n.Population + Math.Sign(limit-n.Population)*Math.Min(Math.Abs(limit-n.Population), Math.Max(1,n.Population/500));
            if (!State.Cities.Any(c => DistanceKm(c.Position,n.Center) <= 135+10*(next/1000)+CityRadius(c))
                && !State.Projects.Any(p => p.Kind == ProjectKind.City && DistanceKm(p.Position,n.Center) <= 285+10*(next/1000)))
                n.Population = next;
            if (!n.Trade) continue;
            long quota = Kg(n.Population/10);
            foreach (var e in State.Enterprises.Where(e => e.Price[steel] > 0))
            {
                long surplus = e.Stock[steel]-HourlyOutput(e,steel)*Config.Market.TargetStockHours;
                if (surplus <= 0 || quota <= 0) continue;
                var route = Usable(RouteFor(e.Position,n.Center), e.Position,n.Center);
                // Neighbours spend a fixed sum per head on steel: past their own cost of making it far from ore, they buy less.
                long demand = (long)(quota*Math.Min(1,neighborSteel/(e.Price[steel]+route.CostPerKg)));
                long amount = Math.Min(Math.Min(demand,surplus),RoadRoom(route))/1000*1000;
                if (amount <= 0) continue;
                Settle(steel,new Buyer { Kind = BuyerKind.Foreign, Id = State.Neighbors.IndexOf(n), Position = n.Center,
                    Account = Ledger.Galaxy, Demand = amount },e,route,amount,e.Price[steel],Value(amount,e.Price[steel]),TransportFee(amount,route));
                quota -= amount;
            }
        }
    }

    private double CityRadius(City c) => Math.Max(Config.City.CommuteKm+10,100+25*c.Tier);
    private Atlas AtlasView() => new(Terrain,
        State.Cities.Select(c => new District(c.Id,c.RegionId,c.Position,CityRadius(c))).ToArray(),
        State.Regions.Select(r => {
            var members = State.Cities.Where(c => c.RegionId == r.Id).ToArray();
            long population = members.Sum(c => c.Population);
            return new RegionView(r.Id,r.Name,r.Priority,r.DailyAid,r.PaidYesterday,members.Select(c => c.Id).ToArray(),population,
                members.Sum(c => c.Employed),State.Enterprises.Count(e => members.Any(c => e.CityId == c.Id)),
                members.Sum(c => State.Ledger.Balance(Ledger.CityAccount(c.Id))),
                (int)(members.Sum(c => c.Population*c.WellbeingPermille)/Math.Max(1,population)));
        }).ToArray(),
        State.Neighbors.Select(n => new NeighborView(n.Name,n.Center,n.Population,Reach(n),n.Trade,n.ImportedKg)).ToArray());
}
