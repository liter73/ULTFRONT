using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public enum Priority { Market, Food, Extraction, Manufacturing }

public sealed class Region
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public Procurement Policy { get; set; }
    public List<LocalTrade> Markets { get; set; } = [];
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
    /// <summary>Delivered grams per good.</summary>
    public long[] Imported { get; set; } = [];
    /// <summary>Paid for goods and delivery on the last closed day, milli-credits.</summary>
    public long PaidYesterday { get; set; }
}

public sealed record NeighborView(string Name, Dir Center, int Population, double Radius, bool Trade, long ImportedKg,
    long[] ImportedByGoodKg, long PaidYesterday, long DailyBudget);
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
                State.Neighbors.Add(new Neighbor { Name = name, Center = site, Imported = Goods(), Population = 3700 + 500*State.Neighbors.Count,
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
        return new(true,enabled ? "Открыт экспорт излишков." : "Экспорт остановлен.");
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

    public CommandResult ImproveStreets(long cityId)
    {
        if (CityById(cityId) is not { } city || city.StreetLevel >= Config.Tiers.Length)
            return CommandResult.Fail("Подъезды уже достигли предельного уровня.");
        long price = Credits(Config.Transport.StreetCost * (1L + city.StreetLevel));
        if (price > State.Ledger.Balance(Ledger.Treasury)) return CommandResult.Fail("Недостаточно средств.");
        Pay(Ledger.Treasury, Ledger.Galaxy, price, MoneyReason.TransitLine);
        city.StreetLevel++;
        return new(true, "Местные подъезды улучшены.");
    }

    private AccessView AccessOf(City c)
    {
        double homes = Math.Min(1, (c.StateHomes + c.PrivateHomes) / (double)Math.Max(1, c.Population));
        double jobs = Math.Min(1, c.Employed / (double)Math.Max(1, c.LaborForce));
        double serviced = c.PublicPaidPermille / 1000.0;
        double reach = Config.City.CommuteKm * (1 + c.StreetLevel * homes * jobs * serviced / Config.Tiers.Length);
        int blocks = Math.Clamp((int)(Math.Min(c.Population, c.StateHomes + c.PrivateHomes) * jobs * serviced / Config.Population.Housing.Places), 1, 25);
        return new AccessView(c.Id, reach, blocks, c.StreetLevel, (int)Math.Ceiling(1000 * (1 + c.StreetLevel * homes / Config.Tiers.Length)));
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
        State.Neighbors.Select(n => new NeighborView(n.Name,n.Center,n.Population,Reach(n),n.Trade,n.ImportedKg,
            n.Imported.Select(x => x / 1000).ToArray(),n.PaidYesterday,ForeignBudget(n))).ToArray());
}
