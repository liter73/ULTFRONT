using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Ultfront.Simulation.Core;

namespace Ultfront.Simulation.Colony;

public sealed record CommandResult(bool Ok, string Message)
{
    public static CommandResult Fail(string message) => new(false, message);
}

/// <summary>
/// Colony economy of one planet: cities, resource basins split into plots, enterprises, magistral roads and a market of direct deals.
/// Advances in whole game hours; daily processes run every 24th hour. No engine, frame or wall-clock dependency.
/// </summary>
public sealed partial class ColonyWorld
{
    public const int HoursPerDay = 24;
    private const int MaxEvents = 40;
    public ColonyConfig Config { get; }
    public ColonyState State { get; private set; }
    private readonly int goodCount;
    private readonly int steel;
    private readonly Dictionary<string, EnterpriseType> types;
    private readonly int[] needGood;

    private ColonyWorld(ColonyConfig config, ColonyState state)
    {
        config.Validate();
        Config = config;
        State = state;
        goodCount = config.Goods.Length;
        steel = config.GoodIndex("steel");
        types = config.Enterprises.ToDictionary(e => e.Id, StringComparer.Ordinal);
        needGood = config.Needs.Select(n => config.GoodIndex(n.Good)).ToArray();
        Grid = PlanetGrid.For(config.PlanetRadiusKm, config.Land.PlotKm);
        Terrain = new Geography(state.Seed, Dir.FromLatLon(config.Start.LatitudeDeg, config.Start.LongitudeDeg), RadiusKm, config.Climate,state.NaturalLandscape);
        fluids=new PlanetFluid(Terrain);
        State.Environment??=fluids.Initial(state.Hour);
        var saved=State.Environment;
        if(saved.Hour<0 || saved.Hour>state.Hour || saved.Columns?.Length!=PlanetFluid.Grid.CellCount ||
            saved.LakeVolumes?.Length!=Terrain.Waterways.Reservoirs.Length || saved.Spills?.Length!=saved.LakeVolumes.Length ||
            saved.Columns.Any(c=>!double.IsFinite(c.Air+c.Sea+c.Rain+c.PressurePa) || c.PressurePa<=0) ||
            saved.LakeVolumes.Any(v=>!double.IsFinite(v) || v<0))
            throw new ArgumentException("Повреждено сохранённое состояние атмосферы или водоёмов.");
        IndexPlots();
    }

    private readonly PlanetFluid fluids;
    public PlanetGrid Grid { get; }
    public long Hour => State.Hour;
    public double RadiusKm => Config.PlanetRadiusKm;
    public double DistanceKm(Dir a, Dir b) => a.AngleTo(b) * Config.PlanetRadiusKm;
    public EnterpriseType TypeOf(Enterprise e) => types[e.Type];
    public City? CityById(long id) => State.Cities.FirstOrDefault(c => c.Id == id);
    public City Capital => State.Cities[0];
    private long[] Goods() => new long[goodCount];
    private static long Kg(long kg) => checked(kg * ColonyConfig.GramsPerKg);
    private static long Credits(long credits) => checked(credits * ColonyConfig.MilliPerCredit);
    /// <summary>Price of a mass: grams times milli-credits per kg, rounded up so no deal is free.</summary>
    public static long Value(long grams, long pricePerKg) => (long)(((Int128)grams * pricePerKg + 999) / 1000);
    private long NextId() => State.NextId++;
    private void Log(string text)
    {
        State.Events.Add(new(State.Hour, text));
        if (State.Events.Count > MaxEvents) State.Events.RemoveAt(0);
    }

    /// <summary>New game: generated basins, the first colony, its starting enterprises and opening money.</summary>
    public static ColonyWorld Create(ColonyConfig config, ulong? seed = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ulong worldSeed = seed ?? config.Seed;
        var state = new ColonyState
        {
            NaturalLandscape = config.NaturalLandscape, Seed = worldSeed,
            GoodIds = config.Goods.Select(g => g.Id).ToArray()
        };
        var world = new ColonyWorld(config, state);
        world.InitializeArrays();
        var start = config.Start;
        Dir capitalAt = world.Terrain.LandingSite(Dir.FromLatLon(start.LatitudeDeg, start.LongitudeDeg));
        BasinGenerator.Generate(world, capitalAt, new RandomStreams(worldSeed));
        world.InitPolicies();
        var capital = world.AddCity(start.Name, capitalAt, start.Population);
        (capital.Children, capital.Elders) = world.SettledAges(capital.Population);
        world.Pay(Ledger.Galaxy, Ledger.Treasury, Credits(start.Treasury), MoneyReason.Endowment);
        world.Pay(Ledger.Galaxy, Ledger.Investors, Credits(config.Investors.StartCapital), MoneyReason.Endowment);
        world.Pay(Ledger.Galaxy, Ledger.CityAccount(capital.Id), Credits(start.HouseholdCash), MoneyReason.Endowment);
        foreach (var flow in start.Stock) world.Inflow(capital.Stock, capital.Lots, config.GoodIndex(flow.Good), Kg(flow.Kg));
        int ring = 0;
        foreach (string typeId in start.Enterprises)
        {
            var type = config.EnterpriseTypeById(typeId);
            Dir at; int? cell = null;
            if (type.Site == EnterpriseSite.Basin)
            {
                // The nearest free state plot of the guaranteed basin.
                int good = config.GoodIndex(type.Resource!);
                var plot = world.Plots.Where(p => p.Basin.Good == good && !world.Occupied(p.Cell))
                    .OrderBy(p => world.Grid.Center(p.Cell).AngleTo(capitalAt)).ThenBy(p => p.Cell).First();
                cell = plot.Cell; at = world.Grid.Survey(plot.Cell);
            }
            else
            {
                double bearing = ring++ * 2.1 + .6;
                var nearby = world.Plots.Select(p => world.Grid.Survey(p.Cell))
                    .Where(p => world.DistanceKm(p,capitalAt)<25).ToArray();
                // The nearest ring of dry land, for farms and forestry the nearest that suits them when there is one.
                var dry = Enumerable.Range(0,24).SelectMany(r => Enumerable.Range(0,32)
                    .Select(k => capitalAt.Offset(bearing+k*Math.Tau/32,(16+4*r)/world.RadiusKm))
                    .Where(p => !world.SiteTaken(p) && !world.Terrain.At(p,state.Environment!).Water)
                    .OrderByDescending(p => nearby.All(q => world.DistanceKm(p,q)>=7)));
                at = type.Renewable is { } rule && dry.Where(p => world.SuitableRenewable(p,rule)).Take(1).ToArray() is [var fit] ? fit : dry.First();
            }
            var e = world.AddEnterprise(type, Owner.State, capital.Id, at, cell);
            if (type.Site == EnterpriseSite.Basin) { e.Level = config.Land.StartMineLevel; world.ExpectSales(e, 1, 1); }
            // Starting plants arrive with a day of raw materials so the first hour does not trigger imports.
            foreach (var input in type.Inputs) world.Inflow(e.Stock, e.Lots, config.GoodIndex(input.Good), Kg(input.Kg) * e.Level * HoursPerDay / type.CycleHours);
            world.Pay(Ledger.Galaxy, Ledger.EnterpriseAccount(e.Id), Credits(type.WorkingCapital), MoneyReason.Endowment);
        }
        world.InitNeighbors();
        world.AllocateLabor(capital);
        // The founders arrive with settled jobs: the starting workforce counts as stable, later hires start recent.
        capital.StableWorkers += Recent(capital);
        Array.Clear(capital.RecentByDay);
        world.Regroup(capital);
        state.HiredToday = 0;
        world.PlanHouseholds();
        world.Log($"Основана колония «{capital.Name}», население {capital.Population}.");
        world.RecordSociety();
        world.CheckInvariants();
        return world;
    }

    private void InitializeArrays()
    {
        State.MarketPrice = OpeningPrices(Config);
        State.Shortage = Goods(); State.GalacticPressure = Goods();
        State.TradedToday = Goods(); State.TradedValueToday = Goods(); State.TradedYesterday = Goods();
        State.ImportedToday = Goods(); State.ImportedYesterday = Goods();
        State.ExternalInflow = Goods(); State.Consumed = Goods(); State.Produced = Goods();
        State.Spoiled = Goods(); State.Reclassified = Goods();
        State.StateIncomeLog = new long[Config.Society.InfluenceWindowDays];
        State.JournalBase = new long[SectorCount];
        State.CatalogVersion = Config.Catalog.Version;
        State.OpenJournalDay = 1;
        State.JournalAccountBase = new();
        State.PaymentHistory = new();
    }

    private City AddCity(string name, Dir at, long population)
    {
        var city = new City
        {
            Id = NextId(), Name = name, Position = at, Population = population, FoundedHour = State.Hour,
            Stock = Goods(), InTransit = Goods(), Planned = Goods(), RequiredToday = Goods(),
            ConsumedToday = Goods(), RequiredYesterday = Goods(), ConsumedYesterday = Goods(),
            LastPrice = State.MarketPrice.ToArray()
        };
        InitSociety(city);
        InitPopulation(city, population / 5, 0);
        State.Cities.Add(city);
        NewRegion(city);
        OpenHub(city);
        return city;
    }

    private Enterprise AddEnterprise(EnterpriseType type, Owner owner, long cityId, Dir at, int? cell)
    {
        var e = new Enterprise
        {
            Id = NextId(), Type = type.Id, Owner = owner, CityId = cityId, Position = at, Cell = cell,
            Wage = Config.Market.StartWagePerHour, Stock = Goods(), InTransit = Goods(), Price = Goods(),
            LastInputPrice = State.MarketPrice.ToArray(), Status = EnterpriseStatus.NoWorkers, UnmetToday = Goods(), UnmetYesterday = Goods(), SoldToday = Goods(), Orders = Goods(), UsualSales = Goods()
        };
        // A new plant is staffed for the sales it was built for; real ones correct this within days.
        ExpectSales(e, 1, 1);
        if (InCity(e)) e.Wage = CityWage(CityById(cityId)!);
        foreach (var output in type.Outputs) e.Price[Config.GoodIndex(output.Good)] = State.MarketPrice[Config.GoodIndex(output.Good)];
        InitializeRenewable(e, type);
        State.Enterprises.Add(e);
        return e;
    }

    // ---------- Player commands ----------

    private bool SiteTaken(Dir at) =>
        State.Cities.Any(c => DistanceKm(at,c.Position) < 4) ||
        State.Enterprises.Any(e => DistanceKm(at,e.Position) < 4) ||
        State.Projects.Any(p => p.Kind is ProjectKind.City or ProjectKind.Enterprise && DistanceKm(at,p.Position) < 4);

    public CommandResult FoundCity(Dir at, string name)
    {
        at = at.Normalized();
        if (string.IsNullOrWhiteSpace(name)) name = $"Колония {State.Cities.Count + 1}";
        var check = CanFound(at);
        if (!check.Ok) return check;
        var rules = Config.City;
        var result = StartProject(ProjectKind.City, "city", name, Owner.State, at, at, null, Credits(rules.FoundCost),
            Capital.Id, Kg(rules.FoundSteelKg), rules.FoundBuildHours, 0);
        if (result.Ok) Log($"Начато основание колонии «{name}».");
        return result;
    }

    private CommandResult CanFound(Dir at)
    {
        var rules = Config.City;
        double nearest = State.Cities.Select(c => DistanceKm(c.Position, at))
            .Concat(State.Projects.Where(p => p.Kind == ProjectKind.City).Select(p => DistanceKm(p.Position, at)))
            .DefaultIfEmpty(double.MaxValue).Min();
        if (nearest < rules.MinDistanceKm)
            return CommandResult.Fail($"Слишком близко к другому городу: {nearest:0} км, нужно не меньше {rules.MinDistanceKm:0} км.");
        if (Terrain.At(at,State.Environment!).Water || Terrain.At(at).Zone is Biome.Ice or Biome.Alpine)
            return CommandResult.Fail("Для поселения нужна пригодная суша.");
        if (State.Neighbors.Any(n => DistanceKm(at,n.Center) <= Reach(n)+150))
            return CommandResult.Fail("Слишком близко к границе другого государства.");
        if (SiteTaken(at)) return CommandResult.Fail("Площадка занята.");
        return new(true, "");
    }

    /// <summary>Player command: build a state enterprise. A mine goes on the state plot under the given point.</summary>
    public CommandResult BuildEnterprise(string typeId, Dir at) => BuildEnterprise(typeId, at, Owner.State);

    private CommandResult BuildEnterprise(string typeId, Dir at, Owner owner)
    {
        if (!types.TryGetValue(typeId, out var type)) return CommandResult.Fail("Неизвестный тип предприятия.");
        if (owner == Owner.Private && !type.PrivateAllowed) return CommandResult.Fail("Частникам это строить нельзя.");
        if (type.Site == EnterpriseSite.InCity && owner == Owner.State) return CommandResult.Fail("Услуги открывают сами жители и частный капитал.");
        at = at.Normalized();
        int? cell = null;
        if (type.Site == EnterpriseSite.Basin)
        {
            var plot = PlotAt(at);
            if (plot is not { } p || Config.Goods[p.Basin.Good].Id != type.Resource)
                return CommandResult.Fail($"{type.Name} строится только на участке бассейна: {Config.Goods[Config.GoodIndex(type.Resource!)].Name}.");
            if (p.Owner != owner) return CommandResult.Fail(owner == Owner.State ? "Участок принадлежит частному капиталу." : "Это не участок частного капитала.");
            if (Occupied(p.Cell)) return CommandResult.Fail("На участке уже есть предприятие или стройка.");
            if (p.Basin.RemainingGrams[p.Index] == 0) return CommandResult.Fail("Запас участка исчерпан.");
            cell = p.Cell;

        }
        if (Foreign(at) || Terrain.At(at,State.Environment!).Water || (type.Renewable is not null && !SuitableRenewable(at, type.Renewable)))
            return CommandResult.Fail("На этой территории строить нельзя.");
        if (type.Site != EnterpriseSite.InCity && SiteTaken(at)) return CommandResult.Fail("Площадка занята. Отступите не менее 4 км от зданий и строек.");
        var city = NearestCity(at);
        if (city is null || DistanceKm(city.Position, at) > AccessOf(city).ReachKm)
            return CommandResult.Fail($"Нужен город не дальше {Config.City.CommuteKm:0} км — иначе неоткуда взять рабочих.");
        var result = StartProject(ProjectKind.Enterprise, type.Id, type.Name, owner, at, at, cell, Credits(type.BuildCost),
            city.Id, Kg(type.BuildSteelKg), type.BuildHours, Credits(type.WorkingCapital));
        if (result.Ok && type.Site != EnterpriseSite.InCity) Log($"{(owner == Owner.State ? "Государство" : "Частный капитал")} начинает стройку: {type.Name} у города «{city.Name}».");
        return result;
    }

    public CommandResult BuildRoad(Dir from, Dir to) => PlanRoad(from, to, 0, true, out _);

    public RoadEstimate EstimateRoad(Dir from, Dir to, int tonnesPerDay)
    {
        if (tonnesPerDay is < 1 or > 100000) return new("Задайте от 1 до 100 000 т/сут.");
        var result = PlanRoad(from, to, tonnesPerDay, false, out var quote);
        return quote ?? new(result.Message);
    }

    private CommandResult PlanRoad(Dir from, Dir to, int tonnes, bool build, out RoadEstimate? quote)
    {
        quote = null;
        from = from.Normalized(); to = to.Normalized();
        var t = Config.Transport;
        Dir a = SnapToNode(from) ?? from, b = SnapToNode(to) ?? to;
        double km = DistanceKm(a, b);
        if (km < 2 * t.SnapKm) return CommandResult.Fail("Магистраль слишком короткая.");
        if (km > t.MaxRoadKm) return CommandResult.Fail($"Магистраль длиннее {t.MaxRoadKm:0} км — разбей её на участки.");
        if (State.Roads.Any(r => SameEnds(r, a, b)) || State.Projects.Any(p => p.Type == "road" && !p.Cancelled &&
            ((DistanceKm(p.Position, a) <= t.SnapKm && DistanceKm(p.End, b) <= t.SnapKm) || (DistanceKm(p.Position, b) <= t.SnapKm && DistanceKm(p.End, a) <= t.SnapKm))))
            return CommandResult.Fail("Такая магистраль уже есть или строится.");
        int spans = Math.Max(2,(int)Math.Ceiling(km / 5));
        double complexity = 0;
        for (int i=0; i<=spans; i++)
        {
            var point = Geography.Between(a,b,i/(double)spans);
            var land = Terrain.At(point,State.Environment!);
            if (Foreign(point)) return CommandResult.Fail("Трасса пересекает чужую границу.");
            if (land.Water) return CommandResult.Fail("Трасса пересекает воду. Выберите сухопутный маршрут.");
            complexity += land.Travel;
        }
        double weightedKm = km * complexity/(spans+1);
        // Masonry viaduct with short arches. Convert deck, abutment and pier volumes
        // to equivalent earthwork for a 7 m carriageway with a 0.3 m base.
        int bridges=0;
        foreach(var river in Terrain.Waterways.Crossings(a,b,State.Hour,State.Environment))
        {
            double length=river.Width+4*river.Bank;
            int arches=(int)Math.Ceiling(length/12);
            double clearance=Math.Max(river.Bank,river.Depth)+1;
            double masonry=7*(length*.6+(arches+1)*1.5*clearance);
            weightedKm+=masonry/(7*.3*1000);
            bridges++;
        }
        var city = NearestCity(a) ?? Capital;
        long steelKg = (long)Math.Ceiling(weightedKm * t.RoadSteelKgPerKm);
        long cost = (long)Math.Ceiling(weightedKm * t.RoadCostPerKm);
        int hours = Math.Max(1, (int)Math.Ceiling(weightedKm / 100 * t.RoadBuildHoursPer100Km));
        if (!build)
        {
            var old = RouteFor(a, b);
            bool water = WaterOn(old, a, b);
            var proposed = MakeRoute(0, km, []);
            long served = Math.Min(tonnes * 1000L, t.RoadCapacityKgPerHour * HoursPerDay);
            long prior = water ? 0 : TransportFee(Kg(served), old);
            long after = TransportFee(Kg(served), proposed);
            quote = new("", km, bridges, steelKg, hours, Credits(cost), Value(Kg(steelKg), State.MarketPrice[steel]),
                water ? null : old.Hours, proposed.Hours, prior, after, served, tonnes * 1000L - served,
                TransportFee(1_000_000, proposed), Credits((long)Math.Ceiling(weightedKm * t.RepairPermille / 1000 * t.RoadCostPerKm)));
            return new(true, "");
        }
        var result = StartProject(ProjectKind.Road, "road", $"Магистраль {km:0} км" + (bridges>0 ? $" · мостов {bridges}" : ""), Owner.State, a, b, null, Credits(cost),
            city.Id, Kg(steelKg), hours, 0);
        if (result.Ok)
        {
            State.Projects[^1].RoadWorkKm = weightedKm;
            State.Projects[^1].Bridges = bridges;
            Log($"Начата стройка магистрали длиной {km:0} км.");
        }
        return result;
    }

    /// <summary>The owner puts the money for work, steel and working capital on the site's account; builders are paid from it as they work.</summary>
    private CommandResult StartProject(ProjectKind kind, string type, string name, Owner owner, Dir at, Dir end, int? cell,
        long workCost, long cityId, long steelGrams, int hours, long workingCapital)
    {
        long ownerAccount = owner == Owner.State ? Ledger.Treasury : Ledger.Investors;
        long steelPrice = State.MarketPrice[steel];
        long total = checked(workCost + Value(steelGrams, steelPrice) * 3 / 2 + workingCapital);
        if (State.Ledger.Balance(ownerAccount) < total)
            return CommandResult.Fail($"Не хватает денег: нужно {total / ColonyConfig.MilliPerCredit:N0} кр., есть {State.Ledger.Balance(ownerAccount) / ColonyConfig.MilliPerCredit:N0} кр.");
        var project = new Project
        {
            Id = NextId(), Kind = kind, Type = type, Name = name, Owner = owner, Position = at, End = end, Cell = cell,
            SteelRequired = steelGrams, HoursLeft = hours, HoursTotal = hours, WorkCost = workCost, CityId = cityId
        };
        if (steelGrams > 0) project.Order = OpenOrder(BuyerKind.Project, project.Id, at, steel, steelGrams, total - workCost, cityId);
        State.Projects.Add(project);
        Pay(ownerAccount, Ledger.ProjectAccount(project.Id), total, MoneyReason.ConstructionReserve);
        return new(true, $"Стройка начата: {name}.");
    }

    public City? NearestCity(Dir at) => State.Cities.OrderBy(c => c.Position.AngleTo(at)).ThenBy(c => c.Id).FirstOrDefault();

    // ---------- Time ----------

    public void AdvanceHours(int hours)
    {
        for (int i = 0; i < hours; i++) AdvanceOneHour();
    }

    public void AdvanceOneHour()
    {
        State.Hour++;
        if(State.Hour%6==0) State.Environment=fluids.Step(State.Environment!,State.Hour);
        DivertShipments();
        AdvanceLines();
        AdvanceFreight();
        AdvanceFleet();
        DeliverShipments();
        ProgressProjects();
        if (Hour % 6 == 0) AgeInventories();
        Produce();
        TradeHour();
        SellServices();
        Consume();
        if (State.Hour % HoursPerDay == 0) SettleExports();
        foreach (var road in State.Roads)
            if (road.Entries.Remove(State.Hour,out var grams)) RecordRoadUse(road, grams);
        if (State.Hour % HoursPerDay == 0) RunDaily();
    }

    // ---------- Projects ----------

    private void ProgressProjects()
    {
        foreach (var p in State.Projects.ToArray())
        {
            if (p.Cancelled) { ClearSite(p); continue; }
            if (p.SteelDelivered < p.SteelRequired) continue;
            p.HoursLeft--;
            PayWork(p);
            if (p.HoursLeft > 0) continue;
            State.Consumed[steel] = checked(State.Consumed[steel] + p.SteelDelivered);
            State.Projects.Remove(p);
            completing = p;
            long account = Ledger.ProjectAccount(p.Id), ownerAccount = p.Owner == Owner.State ? Ledger.Treasury : Ledger.Investors;
            switch (p.Kind)
            {
                case ProjectKind.Enterprise:
                {
                    var type = types[p.Type];
                    var e = AddEnterprise(type, p.Owner, p.CityId, p.Position, p.Cell);
                    Pay(account, Ledger.EnterpriseAccount(e.Id), State.Ledger.Balance(account), MoneyReason.WorkingCapital);
                    AllocateLabor(CityById(p.CityId)!);
                    Log($"Построено: {type.Name} ({(p.Owner == Owner.State ? "государственное" : "частное")}).");
                    break;
                }
                case ProjectKind.City:
                {
                    var rules = Config.City;
                    var city = AddCity(p.Name, p.Position, rules.Colonists);
                    Pay(Ledger.Galaxy, Ledger.CityAccount(city.Id), Credits(checked(rules.Colonists * rules.ColonistCash)), MoneyReason.ColonistSavings);
                    foreach (var flow in rules.ColonistStock) Inflow(city.Stock, city.Lots, Config.GoodIndex(flow.Good), Kg(flow.Kg));
                    Pay(account, ownerAccount, State.Ledger.Balance(account), MoneyReason.ConstructionRefund);
                    AllocateLabor(city);
                    PlanCity(city);
                    Log($"Прибыли колонисты: основана колония «{city.Name}», {city.Population} человек.");
                    break;
                }
                case ProjectKind.Road:
                    if (p.Line != null) OpenLine(p.Line);
                    else if (p.RepairRoadId != 0) FinishRepair(p.RepairRoadId);
                    else AddRoad(p.Position, p.End, p.RoadWorkKm, p.Bridges);
                    Pay(account, ownerAccount, State.Ledger.Balance(account), MoneyReason.ConstructionRefund);
                    Log(p.RepairRoadId != 0 ? $"Магистраль №{p.RepairRoadId} отремонтирована и открыта." : $"Открыта {p.Name.ToLowerInvariant()}.");
                    break;
                case ProjectKind.Housing:
                {
                    var city = CityById(p.CityId)!;
                    if (p.Owner == Owner.State) city.StateHomes += Rules.Housing.Places; else city.PrivateHomes += Rules.Housing.Places;
                    Pay(account, ownerAccount, State.Ledger.Balance(account), MoneyReason.ConstructionRefund);
                    if (p.Owner == Owner.State) Log($"Заселён новый квартал в городе «{city.Name}»: {Rules.Housing.Places} мест.");
                    break;
                }
                case ProjectKind.Upgrade:
                {
                    Pay(account, ownerAccount, State.Ledger.Balance(account), MoneyReason.ConstructionRefund);
                    if (State.Enterprises.FirstOrDefault(x => x.Id == p.EnterpriseId) is not { } e) break;
                    e.Level++;
                    if (types[e.Type].Renewable is { } renewable) e.RenewableCapacity = RenewableCapacity(e, renewable);
                    AllocateLabor(CityById(e.CityId)!);
                    if (!InCity(e)) Log($"Расширено: {types[e.Type].Name}, уровень {e.Level}.");
                    break;
                }
                case ProjectKind.Demolition:
                    Dismantle(State.Enterprises.First(x => x.Id == p.EnterpriseId));
                    break;
            }
            completing = null;
        }
        foreach (var e in State.Enterprises.Where(e => e.SaleEnds > 0).ToArray()) FinishSale(e);
    }

    // ---------- Checks, hashing, saves ----------

    /// <summary>Money sums to zero; every gram is accounted for as stock, cargo, held construction steel or recorded flow.</summary>
    public void CheckInvariants()
    {
        CheckBalances(State.Ledger.Balances);
        foreach (var (account, balance) in State.Ledger.Balances)
            if (balance != 0) _ = SectorOf(account);
        if (State.Cities.Any(c => c.Stock.Any(v => v < 0) || c.InTransit.Any(v => v < 0)) ||
            State.Enterprises.Any(e => e.Stock.Any(v => v < 0) || e.InTransit.Any(v => v < 0)) ||
            State.Projects.Any(p => p.SteelDelivered < 0 || p.SteelInTransit < 0) ||
            State.Shipments.Any(s => s.Grams <= 0 || s.Good < 0 || s.Good >= goodCount) ||
            State.ExternalInflow.Any(v => v < 0) || State.Produced.Any(v => v < 0) || State.Consumed.Any(v => v < 0) ||
            State.Spoiled.Length != goodCount || State.Spoiled.Where((v, g) => v < 0 || v > State.Consumed[g]).Any())
            throw new InvalidOperationException("Invalid physical inventory, cargo or cumulative goods flow.");
        for (int g = 0; g < goodCount; g++)
        {
            long held = 0;
            foreach (var c in State.Cities) held = checked(held + c.Stock[g] + c.Hub.Stock[g]);
            foreach (var e in State.Enterprises) held = checked(held + e.Stock[g]);
            if (State.Fleet is { } depot) held = checked(held + depot.Stock[g]);
            foreach (var s in State.Shipments) if (s.Good == g) held = checked(held + s.Grams);
            if (g == steel) foreach (var p in State.Projects) held = checked(held + p.SteelDelivered + (p.Order?.ReservedGrams ?? 0));
            long expected = checked(State.ExternalInflow[g] + State.Produced[g] - State.Consumed[g] + State.Reclassified[g]);
            if (held != expected) throw new InvalidOperationException($"Good {Config.Goods[g].Id}: {held} g held, {expected} g expected.");
            long inTransit = 0;
            foreach (var c in State.Cities) inTransit += c.InTransit[g] + c.Hub.Incoming[g];
            foreach (var e in State.Enterprises) inTransit += e.InTransit[g];
            if (State.Fleet is { } fleet && g == Config.GoodIndex("fuel")) inTransit += fleet.InTransit;
            if (g == steel) foreach (var p in State.Projects) inTransit += p.SteelInTransit;
            inTransit += State.Shipments.Where(s => s.BuyerKind == BuyerKind.Foreign && s.Good == g).Sum(s => s.Grams);
            if (inTransit != State.Shipments.Where(s => s.Need == g).Sum(s => s.Grams))
                throw new InvalidOperationException($"Good {Config.Goods[g].Id}: buyers expect different cargo than is on the way.");
        }
        foreach (var b in State.Basins)
            for (int i = 0; i < b.Cells.Length; i++)
                if (b.RemainingGrams[i] < 0 || b.RemainingGrams[i] > b.InitialGrams[i]) throw new InvalidOperationException("Plot reserve out of range.");
        foreach (var e in State.Enterprises)
            if (e.Level < 1 || e.Level > types[e.Type].MaxLevel || (e.Cell is int c ? PlotAt(c) is null : types[e.Type].Site == EnterpriseSite.Basin))
                throw new InvalidOperationException($"Enterprise {e.Id} has a bad level or plot.");
            else if (e.ConditionPermille is < 0 or > 1000 || e.WearCarry is < 0 or >= 1000 ||
                e.RenewableGrams < 0 || e.RenewableCapacity < e.RenewableGrams || e.WorkCarry < 0 || e.WorkCostCarry < 0)
                throw new InvalidOperationException($"Enterprise {e.Id} has invalid productive capacity.");
        if (State.Enterprises.Where(e => e.Cell is not null).GroupBy(e => e.Cell).Any(g => g.Count() > 1))
            throw new InvalidOperationException("Two mines on one plot.");
        if (State.Roads.Any(r=>r.Entries.Any(e=>e.Key<=Hour || e.Value<=0 || e.Value>Config.Transport.RoadCapacityKgPerHour*1000)))
            throw new InvalidOperationException("Invalid road reservation.");
        CheckSociety();
        CheckJournal();
        CheckLots();
        CheckOrders();
        CheckTrade();
        CheckFreight();
        var oil = State.Oil;
        if (oil.Burned < 0 || oil.Burned > oil.ToDepot || oil.ToDepot > oil.Refined || oil.Refined > oil.TotalFuel ||
            oil.Local.Received > oil.Local.Ordered || oil.Import.Received > oil.Import.Ordered)
            throw new InvalidOperationException("Oil origin accounting diverged.");
        CheckLines();
        CheckFleet();
        CheckRoads();
    }

    public static JsonSerializerOptions SaveOptions() => new() { WriteIndented = false, IncludeFields = false };
    public string ExportJson() => JsonSerializer.Serialize(State, SaveOptions());
    public string StateHash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(State, SaveOptions())));

    public static ColonyWorld Restore(ColonyConfig config, ColonyState state)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(state);
        config.Validate();
        if (state.SchemaVersion != ColonyState.CurrentSchemaVersion)
            throw new ArgumentException("Unsupported colony save version.");
        if (state.Ledger is null || state.Ledger.Balances is null || state.DayOpening is null ||
            state.JournalToday is null || state.Journal is null || state.JournalBase is null ||
            state.JournalToday.Any(line => line is null) ||
            state.Journal.Any(day => day is null || day.Lines is null || day.Lines.Any(line => line is null) || day.SectorClosing is null))
            throw new ArgumentException("Missing accounting data in colony save.");
        if (state.CatalogVersion != config.Catalog.Version) throw new ArgumentException("Economic catalog mismatch.");
        if (state.GoodIds == null || !state.GoodIds.SequenceEqual(config.Goods.Select(g => g.Id)))
            throw new ArgumentException("Состав или порядок товаров изменился. Начните новую партию.");
        var world = new ColonyWorld(config, state);
        if (state.Regions.Select(r => r.Id).Distinct().Count() != state.Regions.Count ||
            state.Cities.Any(c => state.Regions.All(r => r.Id != c.RegionId)) ||
            state.Regions.Any(r => r.Id <= 0 || !Enum.IsDefined(r.Priority) || !Enum.IsDefined(r.Policy) || r.DailyAid is < 0 or > 1000 ||
                state.Cities.All(c => c.RegionId != r.Id))) throw new ArgumentException("Повреждены сведения о регионах.");
        var so = config.Society;
        int width = CategoryCount * SourceCount;
        int n = config.Goods.Length;
        bool Ok(long[] a) => a is not null && a.Length == n;
        if (!Ok(state.MarketPrice) || !Ok(state.Shortage) || !Ok(state.GalacticPressure) || state.Emitted < 0 || state.Shortage.Any(v => v < 0) || state.GalacticPressure.Any(v => v < 0) || !Ok(state.TradedToday) || !Ok(state.TradedValueToday) || !Ok(state.ImportedToday) ||
            !Ok(state.Produced) || !Ok(state.Consumed) || !Ok(state.ExternalInflow) || state.Cities.Count == 0 ||
            state.Basins.Any(b => b.InitialGrams.Length != b.Cells.Length || b.RemainingGrams.Length != b.Cells.Length || b.Owners.Length != b.Cells.Length) ||
            state.Neighbors.Any(n => !Ok(n.Imported) || n.Imported.Any(v => v < 0) || n.PaidYesterday < 0) ||
            state.Cities.Any(c => !Ok(c.Stock) || !Ok(c.InTransit) || !Ok(c.Planned) || !Ok(c.LastPrice)) ||
            !world.PopulationFits() ||
            state.Enterprises.Any(e => !world.types.ContainsKey(e.Type) || !Ok(e.Stock) || !Ok(e.Price) || !Ok(e.InTransit) || !Ok(e.UnmetToday) || !Ok(e.SoldToday) || !Ok(e.Orders) || !Ok(e.UsualSales)) ||
            state.StateIncomeLog.Length != so.InfluenceWindowDays || state.SocietyHistory.Any(d => d.Population.Length != CategoryCount || d.InfluencePermille.Length != CategoryCount) ||
            state.Cities.Any(c => c.RecentByDay.Length != so.StableAfterDays || c.CategoryIncomeToday.Length != width || c.IncomeLog.Length != width * so.InfluenceWindowDays) ||
            state.JournalBase.Length != SectorCount || state.Journal.Count > config.Finance.JournalDays ||
            state.Journal.Any(d => d is null || d.Lines is null || d.SectorClosing is null || d.SectorClosing.Length != SectorCount))
            throw new ArgumentException("Colony save does not match the current config.");
        world.CheckInvariants();
        world.CheckAccountingHistory();
        world.routes.Clear();
        return world;
    }

    private bool PopulationFits()
    {
        int n = goodCount;
        return State.Policies?.Length == Rules.Policies.Length && State.PolicyHour?.Length == Rules.Policies.Length &&
            State.Policies.Zip(Rules.Policies).All(x => x.First >= 0 && x.First < x.Second.Values.Length) &&
            State.Situations is not null && State.Situations.All(s => Enum.IsDefined(s.Kind) && CityById(s.CityId) is not null) &&
            State.Cities.All(c => c.LifeCarry?.Length == LifeCarries && c.Mood?.Length == CategoryCount && c.Memory?.Length == CategoryCount &&
                c.AngryDays?.Length == CategoryCount && c.NextSituation?.Length == SituationKinds && c.Vitals is not null && c.Families?.Length == FamilyCount &&
                c.Families.All(f => f.Stock?.Length == n && f.Ordered?.Length == n && f.Planned?.Length == n && f.ConsumeCarry?.Length == n &&
                    f.RequiredToday?.Length == n && f.ConsumedToday?.Length == n));
    }
}
