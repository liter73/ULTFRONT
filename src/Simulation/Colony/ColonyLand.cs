using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Ultfront.Simulation.Core;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Spatial index and terrain mesh over the sphere: a cube projected onto the planet (equal-angle), each face split into
/// Size × Size cells of roughly the configured plot size. A cell id is (face · Size + row) · Size + column.
/// Resource ownership uses ParcelAt, never the mesh cell.
/// </summary>
public sealed partial class PlanetGrid
{
    private static readonly (Dir N, Dir U, Dir V)[] Faces =
    [
        (new(1, 0, 0), new(0, 0, -1), new(0, 1, 0)),
        (new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0)),
        (new(0, 1, 0), new(1, 0, 0), new(0, 0, -1)),
        (new(0, -1, 0), new(1, 0, 0), new(0, 0, 1)),
        (new(0, 0, 1), new(1, 0, 0), new(0, 1, 0)),
        (new(0, 0, -1), new(-1, 0, 0), new(0, 1, 0)),
    ];
    private static readonly ConcurrentDictionary<int, Dir[]> CenterCache = new();

    public int Size { get; }
    public int CellCount => 6 * Size * Size;

    public PlanetGrid(int size)
    {
        if (size is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(size));
        Size = size;
    }

    /// <summary>Cells per face edge so that a cell at the face centre is about plotKm across.</summary>
    public static PlanetGrid For(double radiusKm, double plotKm) => new(Math.Max(1, (int)Math.Round(Math.PI / 2 * radiusKm / plotKm)));

    public bool Valid(int cell) => cell >= 0 && cell < CellCount;

    // Each face coordinate contributes at most pi/(2*Size) radians per step.
    // Cull blocks conservatively while preserving the original row-major ordering.
    public IEnumerable<int> CapCandidates(Dir center, double angle)
    {
        const int block = 32;
        double limit = Math.Cos(Math.Min(Math.PI, angle + block*Math.PI/(4*Size)));
        var points = Centers;
        for (int row=0; row<6*Size; row++)
        for (int x=0; x<Size; x+=block)
        {
            int start=row*Size+x, count=Math.Min(block, Size-x);
            if (points[start+count/2].Dot(center)<limit) continue;
            for (int k=start; k<start+count; k++) yield return k;
        }
    }

    public int CellOf(Dir d)
    {
        int face = 0;
        double best = double.MinValue;
        for (int f = 0; f < 6; f++)
        {
            double dot = d.Dot(Faces[f].N);
            if (dot > best) { best = dot; face = f; }
        }
        var (_, u, v) = Faces[face];
        int i = Index(Math.Atan(d.Dot(u) / best)), j = Index(Math.Atan(d.Dot(v) / best));
        return (face * Size + j) * Size + i;
    }

    private int Index(double angle) => Math.Clamp((int)Math.Floor((angle + Math.PI / 4) / (Math.PI / 2) * Size), 0, Size - 1);

    public (int Face, int I, int J) Decompose(int cell)
    {
        if (!Valid(cell)) throw new ArgumentOutOfRangeException(nameof(cell));
        return (cell / (Size * Size), cell % Size, cell / Size % Size);
    }

    /// <summary>Point on a face at fractional grid coordinates (0..Size along each axis).</summary>
    public Dir Point(int face, double i, double j)
    {
        var (n, u, v) = Faces[face];
        double a = Math.Tan(i / Size * Math.PI / 2 - Math.PI / 4), b = Math.Tan(j / Size * Math.PI / 2 - Math.PI / 4);
        return new Dir(n.X + a * u.X + b * v.X, n.Y + a * u.Y + b * v.Y, n.Z + a * u.Z + b * v.Z).Normalized();
    }

    public Dir Center(int cell)
    {
        var (face, i, j) = Decompose(cell);
        return Point(face, i + 0.5, j + 0.5);
    }

    /// <summary>Corners in order (0,0), (1,0), (1,1), (0,1) of the cell's face coordinates.</summary>
    public Dir[] Corners(int cell)
    {
        var (face, i, j) = Decompose(cell);
        return [Point(face, i, j), Point(face, i + 1, j), Point(face, i + 1, j + 1), Point(face, i, j + 1)];
    }

    /// <summary>The four edge neighbours, across face seams too, in the order of edges (bottom, right, top, left).</summary>
    public int[] Neighbors(int cell)
    {
        var (face, i, j) = Decompose(cell);
        Dir c = Point(face, i + 0.5, j + 0.5);
        Dir Beyond(double x, double y) // a little past the edge midpoint
        {
            Dir m = Point(face, x, y);
            return new Dir(m.X + (m.X - c.X) * 0.2, m.Y + (m.Y - c.Y) * 0.2, m.Z + (m.Z - c.Z) * 0.2).Normalized();
        }
        return [CellOf(Beyond(i + 0.5, j)), CellOf(Beyond(i + 1, j + 0.5)), CellOf(Beyond(i + 0.5, j + 1)), CellOf(Beyond(i, j + 0.5))];
    }

    /// <summary>Centres of all cells, computed once per grid size and shared.</summary>
    public Dir[] Centers => CenterCache.GetOrAdd(Size, _ =>
    {
        var centers = new Dir[CellCount];
        for (int cell = 0; cell < centers.Length; cell++) centers[cell] = Center(cell);
        return centers;
    });
}

/// <summary>
/// Procedural basins by seed. A basin is a few overlapping lobes with ragged edges, so every one has its own size and
/// outline. Basins never share plots. Guaranteed basins come within reach of the first colony, the others keep away.
/// Plot reserves are richest at the basin centre.
/// </summary>
public static class BasinGenerator
{
    private const int MinPlots = 4;
    private const int Attempts = 600;

    private sealed record Lobe(Dir Center, Dir North, Dir East, double RadiusKm, double[] Amplitude, double[] Phase);

    public static void Generate(ColonyWorld world, Dir start, RandomStreams random)
    {
        var config = world.Config;
        var grid = world.Grid;
        var centers = grid.Centers;
        double radius = config.PlanetRadiusKm;
        var taken = new HashSet<int>();
        var placed = new List<(Dir Center, double RadiusKm)>();
        foreach (var rule in config.Basins)
        {
            var rng = random.Get("basins:" + rule.Good);
            int good = config.GoodIndex(rule.Good);
            int count = rule.MinCount + (int)(rng.NextUInt64() % (ulong)(rule.MaxCount - rule.MinCount + 1));
            for (int n = 0; n < count; n++)
            {
                bool guaranteed = n < rule.GuaranteeCount;
                List<int>? cells = null;
                Dir center = default;
                double sizeKm = 0;
                for (int attempt = 0; attempt < Attempts && cells is null; attempt++)
                {
                    sizeKm = PickDiameter(config.Land, rng);
                    double r = sizeKm / 2;
                    center = guaranteed
                        ? start.Offset(Unit(rng) * 2 * Math.PI, (r * (0.4 + 0.8 * Unit(rng)) + rule.GuaranteeMaxKm * Unit(rng)) / radius)
                        : RandomDir(rng);
                    // Keep basins apart; late attempts only insist on not sharing plots.
                    if (attempt < Attempts / 2 && placed.Any(p => p.Center.AngleTo(center) * radius < (p.RadiusKm + r) * 0.85 + config.Land.MinGapKm)) continue;
                    var shape = Shape(center, r, rng, radius);
                    var candidate = new List<int>();
                    double cosLimit = Math.Cos(Math.Min(Math.PI, r * 1.3 / radius));
                    foreach (int cell in grid.CapCandidates(center, r*1.3/radius))
                        if (centers[cell].Dot(center) >= cosLimit && !taken.Contains(cell) && Inside(shape, centers[cell], radius) && !world.Terrain.At(centers[cell]).Water && !world.Terrain.At(grid.Survey(cell)).Water) candidate.Add(cell);
                    if (candidate.Count < MinPlots) continue;
                    double nearest = candidate.Min(c => centers[c].AngleTo(start)) * radius;
                    if (guaranteed ? nearest < rule.GuaranteeMinKm || nearest > rule.GuaranteeMaxKm : nearest < rule.OthersMinKm) continue;
                    cells = candidate;
                }
                if (cells is null) throw new InvalidOperationException($"Could not place a {rule.Good} basin for this seed and config.");
                foreach (int cell in cells) taken.Add(cell);
                placed.Add((center, sizeKm / 2));
                var basin = new Basin { Good = good, Center = center, SizeKm = Math.Round(sizeKm, 1) };
                basin.Cells = cells.ToArray();
                basin.InitialGrams = cells.Select(cell =>
                {
                    double edge = Math.Clamp(centers[cell].AngleTo(center) * radius / (sizeKm / 2), 0, 1);
                    double tonnes = (rule.EdgeTonnesPerPlot + (rule.CenterTonnesPerPlot - rule.EdgeTonnesPerPlot) * (1 - edge)) * (0.85 + 0.3 * Unit(rng));
                    return checked((long)Math.Round(tonnes) * 1_000_000);
                }).ToArray();
                basin.RemainingGrams = basin.InitialGrams.ToArray();
                basin.Owners = new Owner[cells.Count];
                world.AddBasin(basin);
            }
        }
    }

    private static double PickDiameter(LandRules land, DeterministicRandom rng)
    {
        int total = land.Sizes.Sum(s => s.Weight);
        int roll = (int)(rng.NextUInt64() % (ulong)total);
        foreach (var size in land.Sizes)
        {
            if (roll < size.Weight) return size.MinKm + Unit(rng) * (size.MaxKm - size.MinKm);
            roll -= size.Weight;
        }
        throw new InvalidOperationException("Unreachable basin size roll.");
    }

    /// <summary>A main lobe and 2–4 side lobes that overlap it; each lobe's edge wobbles with a few low harmonics.</summary>
    private static Lobe[] Shape(Dir center, double r, DeterministicRandom rng, double planetKm)
    {
        var lobes = new List<Lobe> { MakeLobe(center, r * (0.55 + 0.15 * Unit(rng)), rng) };
        int extra = 2 + (int)(rng.NextUInt64() % 3);
        for (int k = 0; k < extra; k++)
        {
            Dir at = center.Offset(Unit(rng) * 2 * Math.PI, r * (0.25 + 0.3 * Unit(rng)) / planetKm);
            lobes.Add(MakeLobe(at, r * (0.3 + 0.2 * Unit(rng)), rng));
        }
        return lobes.ToArray();
    }

    private static Lobe MakeLobe(Dir at, double radiusKm, DeterministicRandom rng)
    {
        Dir east = new Dir(0, 1, 0).Cross(at);
        east = east.Length < 1e-9 ? new Dir(1, 0, 0) : east.Normalized();
        Dir north = at.Cross(east).Normalized();
        var amplitude = new double[3];
        var phase = new double[3];
        for (int m = 0; m < 3; m++) { amplitude[m] = (Unit(rng) - 0.5) * 0.36; phase[m] = Unit(rng) * 2 * Math.PI; }
        return new Lobe(at, north, east, radiusKm, amplitude, phase);
    }

    private static bool Inside(Lobe[] shape, Dir p, double planetKm)
    {
        foreach (var lobe in shape)
        {
            double km = lobe.Center.AngleTo(p) * planetKm;
            if (km > lobe.RadiusKm * 1.6) continue;
            double theta = Math.Atan2(p.Dot(lobe.East), p.Dot(lobe.North));
            double wobble = 1;
            for (int m = 0; m < 3; m++) wobble += lobe.Amplitude[m] * Math.Sin((m + 2) * theta + lobe.Phase[m]);
            if (km <= lobe.RadiusKm * wobble) return true;
        }
        return false;
    }

    private static Dir RandomDir(DeterministicRandom rng)
    {
        double z = 2 * Unit(rng) - 1, phi = 2 * Math.PI * Unit(rng), r = Math.Sqrt(1 - z * z);
        return new Dir(r * Math.Cos(phi), z, r * Math.Sin(phi)).Normalized();
    }

    private static double Unit(DeterministicRandom rng) => (rng.NextUInt64() >> 11) * (1.0 / (1UL << 53));
}

/// <summary>Where a plot is: its basin and index into the basin's parallel arrays.</summary>
public readonly record struct PlotRef(Basin Basin, int Index)
{
    public int Cell => Basin.Cells[Index];
    public Owner Owner => Basin.Owners[Index];
}

/// <summary>An investor's price for a state plot, or the reason there is none.</summary>
public sealed record PlotQuote(long Offer, string Reason);

public sealed partial class ColonyWorld
{
    private readonly Dictionary<int, PlotRef> plots = new();

    internal void AddBasin(Basin basin)
    {
        basin.Id = NextId();
        State.Basins.Add(basin);
        for (int i = 0; i < basin.Cells.Length; i++) plots.Add(basin.Cells[i], new PlotRef(basin, i));
    }

    private void IndexPlots()
    {
        plots.Clear();
        foreach (var basin in State.Basins)
            for (int i = 0; i < basin.Cells.Length; i++)
                if (!Grid.Valid(basin.Cells[i]) || !plots.TryAdd(basin.Cells[i], new PlotRef(basin, i)))
                    throw new ArgumentException("Basin plots overlap or lie outside the grid.");
    }

    public PlotRef? PlotAt(int cell) => plots.TryGetValue(cell, out var plot) ? plot : null;
    public PlotRef? PlotAt(Dir at) => PlotAt(Grid.ParcelAt(at.Normalized()));
    public IEnumerable<PlotRef> Plots => plots.Values;
    private long Reserve(int cell) => plots[cell].Basin.RemainingGrams[plots[cell].Index];
    private bool Occupied(int cell) => State.Enterprises.Any(e => e.Cell == cell) || State.Projects.Any(p => p.Cell == cell && p.Kind == ProjectKind.Enterprise);
    private long Capacity(Enterprise e) => checked(types[e.Type].Workers * e.Level);
    private EnterpriseType? MineFor(int good) =>
        Config.Enterprises.FirstOrDefault(t => t.Site == EnterpriseSite.Basin && t.Resource == Config.Goods[good].Id);

    /// <summary>Money an investor needs to open a level-1 mine: the work, steel at the market with a margin, and its till.</summary>
    private long MineOutlay(EnterpriseType type) => checked(Credits(type.BuildCost) +
        Value(Kg(type.BuildSteelKg), State.MarketPrice[steel]) * 3 / 2 + Credits(type.WorkingCapital));

    private long UpgradeOutlay(EnterpriseType type) => checked(Credits(type.BuildCost) * Config.Land.UpgradeCostPermille / 1000 +
        Value(Kg(type.BuildSteelKg) * Config.Land.UpgradeCostPermille / 1000, State.MarketPrice[steel]) * 3 / 2);

    /// <summary>Expected profit per day of one mine level at today's market price, haulage to the city and the wage paid there.</summary>
    private double LevelProfitPerDay(EnterpriseType type, Dir at, City city)
    {
        if (type.Site != EnterpriseSite.Basin)
        {
            double revenue = type.Outputs.Sum(o => (double)Value(Kg(o.Kg), State.MarketPrice[Config.GoodIndex(o.Good)]));
            double materials = type.Inputs.Sum(i => (double)Value(Kg(i.Kg), State.MarketPrice[Config.GoodIndex(i.Good)]));
            return (revenue - materials - type.Workers * CityWage(city) * type.CycleHours) * HoursPerDay / type.CycleHours;
        }
        int good = Config.GoodIndex(type.Resource!);
        long price = State.MarketPrice[good];
        double haul = RouteFor(at, city.Position).CostPerKg;
        return (type.Outputs[0].Kg * (price - haul) - type.Workers * CityWage(city)) * HoursPerDay;
    }

    /// <summary>Average wage the city's production enterprises pay now; the starting wage where there are none yet.</summary>
    private long CityWage(City city)
    {
        long sum = 0, count = 0;
        foreach (var e in State.Enterprises) if (e.CityId == city.Id && !e.Suspended && !InCity(e)) { sum += e.Wage; count++; }
        return count == 0 ? Config.Market.StartWagePerHour : Math.Max(Config.Market.MinWagePerHour, sum / count);
    }

    private City? CommuteCity(Dir at) => NearestCity(at) is { } city && DistanceKm(city.Position, at) <= AccessOf(city).ReachKm ? city : null;

    /// <summary>
    /// What private capital would pay the state for a free plot: the profit a level-1 mine would bring over the
    /// valuation horizon (shorter if the plot runs dry first), less the cost of opening it, and no more than it can spare.
    /// </summary>
    public PlotQuote QuotePlot(int cell)
    {
        if (PlotAt(cell) is not { } plot) return new(0, "Это не участок бассейна.");
        if (plot.Owner != Owner.State) return new(0, "Участок уже принадлежит частному капиталу.");
        if (Foreign(Grid.Survey(cell)) || Terrain.At(Grid.Survey(cell)).Water || SiteTaken(Grid.Survey(cell))) return new(0, "Участок недоступен.");
        if (Occupied(cell)) return new(0, "На участке есть предприятие или стройка — продаётся только пустая земля.");
        var type = MineFor(plot.Basin.Good);
        if (type is null || !type.PrivateAllowed) return new(0, "Частникам этот ресурс добывать нельзя.");
        long reserve = Reserve(cell);
        if (reserve == 0) return new(0, "Запас участка исчерпан.");
        if (CommuteCity(Grid.Survey(cell)) is not { } city)
            return new(0, $"Нет города ближе {Config.City.CommuteKm:0} км: частникам негде взять рабочих.");
        double profit = LevelProfitPerDay(type, Grid.Survey(cell), city);
        if (profit <= 0) return new(0, "Добыча здесь сейчас убыточна — частники не покупают.");
        double days = Math.Min(Config.Land.LandValueDays, reserve / (double)Kg(type.Outputs[0].Kg * HoursPerDay));
        long outlay = MineOutlay(type);
        long value = (long)Math.Min(long.MaxValue / 2, profit * days) - outlay;
        if (value <= 0) return new(0, "Частникам участок невыгоден: шахта не окупится.");
        // Investors keep enough to build the mine twice over: steel prices move while the plot waits.
        long spare = State.Ledger.Balance(Ledger.Investors) - 2 * outlay;
        if (spare <= 0) return new(0, "У частного капитала нет свободных денег.");
        long offer = Math.Min(value, spare) / ColonyConfig.MilliPerCredit * ColonyConfig.MilliPerCredit;
        return offer > 0 ? new(offer, "") : new(0, "У частного капитала нет свободных денег.");
    }

    /// <summary>Sells a free state plot to private capital at its current offer; the money goes to the treasury.</summary>
    public CommandResult SellPlot(int cell)
    {
        var quote = QuotePlot(cell);
        if (quote.Offer == 0) return CommandResult.Fail(quote.Reason);
        var plot = PlotAt(cell)!.Value;
        Pay(Ledger.Investors, Ledger.Treasury, quote.Offer, MoneyReason.LandSale);
        plot.Basin.Owners[plot.Index] = Owner.Private;
        string name = Config.Goods[plot.Basin.Good].Name;
        Log($"Участок бассейна ({name}) продан частному капиталу за {quote.Offer / ColonyConfig.MilliPerCredit:N0} кр.");
        return new(true, $"Участок продан за {quote.Offer / ColonyConfig.MilliPerCredit:N0} кр.");
    }

    /// <summary>Player command: expand a state mine by one level.</summary>
    public CommandResult UpgradeEnterprise(long id)
    {
        var e = State.Enterprises.FirstOrDefault(x => x.Id == id);
        if (e is null) return CommandResult.Fail("Предприятие не найдено.");
        if (e.Owner != Owner.State) return CommandResult.Fail("Частное предприятие расширяет его владелец.");
        return UpgradeEnterprise(e);
    }

    private CommandResult UpgradeEnterprise(Enterprise e)
    {
        var type = types[e.Type];
        if (e.Closing) return CommandResult.Fail("Предприятие сносят.");
        if (e.Level >= type.MaxLevel) return CommandResult.Fail($"{type.Name}: уже наибольший уровень ({type.MaxLevel}).");
        if (Expanding(e)) return CommandResult.Fail("Расширение уже идёт.");
        long permille = Config.Land.UpgradeCostPermille;
        var result = StartProject(ProjectKind.Upgrade, type.Id, $"{type.Name}: уровень {e.Level + 1}", e.Owner, e.Position, e.Position, e.Cell,
            Credits(type.BuildCost) * permille / 1000, e.CityId, Kg(type.BuildSteelKg) * permille / 1000, type.BuildHours, 0);
        if (result.Ok)
        {
            State.Projects[^1].EnterpriseId = e.Id;
            if (!InCity(e)) Log($"{(e.Owner == Owner.State ? "Государство" : "Частный капитал")} расширяет: {type.Name} до уровня {e.Level + 1}.");
        }
        return result;
    }

    /// <summary>Share of one more plant's capacity that today's unmet and imported demand would fill.</summary>
    private double UnservedLoad(EnterpriseType type) => type.Outputs.Max(o =>
    {
        int g = Config.GoodIndex(o.Good);
        return (State.Shortage[g] + State.ImportedYesterday[g]) / (double)(Kg(o.Kg) * HoursPerDay / type.CycleHours);
    });

    /// <summary>
    /// Days in which one more level pays for itself at today's prices, for a plant that runs at full staff and sells all it makes;
    /// null where there is no reason to grow. Capacity is worth adding while it earns more than it costs (Tobin's q above one).
    /// </summary>
    private double? ExpansionPayback(Enterprise e)
    {
        var type = types[e.Type];
        var city = CityById(e.CityId)!;
        if (InCity(e) || e.Closing || e.Level >= type.MaxLevel || e.Status != EnterpriseStatus.Working || e.Workers < Capacity(e) ||
            Recruitable(city) < type.Workers / 2 || Expanding(e) ||
            type.Outputs.Any(o => e.Stock[Config.GoodIndex(o.Good)] > HourlyOutput(e, Config.GoodIndex(o.Good)) * Config.Market.TargetStockHours)) return null;
        double profit = LevelProfitPerDay(type, e.Position, city) * (type.Site == EnterpriseSite.Basin ? 1 : Math.Min(1, UnservedLoad(type)));
        return profit <= 0 ? null : UpgradeOutlay(type) / profit;
    }

    /// <summary>What a state enterprise holds back from its profit for its own growth, when the law leaves that to its directors.</summary>
    private long GrowthFund(Enterprise e) => e.Owner == Owner.State && PolicyValue(PolicyKind.StateInvestment) > 0 &&
        ExpansionPayback(e) < Config.Investors.MaxPaybackDays ? UpgradeOutlay(types[e.Type]) : 0;

    /// <summary>Directors expand their plants on saved profit, by the same measure of payback as private owners.</summary>
    private void InvestStateProfits()
    {
        foreach (var e in State.Enterprises.ToArray())
        {
            long fund = GrowthFund(e), account = Ledger.EnterpriseAccount(e.Id);
            if (fund == 0 || State.Ledger.Balance(account) < fund + CashReserve(e)) continue;
            Pay(account, Ledger.Treasury, fund, MoneyReason.StateProfit);
            UpgradeEnterprise(e);
        }
    }

    /// <summary>
    /// Private capital works its own plots: it opens a mine on a free private plot, or expands a private mine that runs
    /// at full staff, whichever pays back sooner, if within the payback limit, labour is free and the money is there.
    /// One decision a day.
    /// </summary>
    private void InvestPrivately()
    {
        if (Hour < State.CapitalFrozenUntil) return;
        long capital = State.Ledger.Balance(Ledger.Investors);
        bool Demand(EnterpriseType type) => type.Outputs.Any(o =>
        {
            int g = Config.GoodIndex(o.Good);
            return State.Cities.Any(c => c.Planned[g] > c.InTransit[g]) ||
                State.Enterprises.Any(e => e.UnmetYesterday[g] > 0 || (!e.Suspended &&
                    types[e.Type].Inputs.Any(i => i.Good == o.Good && e.Stock[g] + e.InTransit[g] < Kg(i.Kg))));
        });
        foreach (var e in State.Enterprises.Where(e => e.Owner == Owner.Private && e.Suspended && !InCity(e)))
        {
            var type = types[e.Type];
            var city = CityById(e.CityId)!;
            // Reopening takes two days of wages and materials. Without free capital residents put in up to a tenth of their savings.
            long funding = checked((type.Workers * CityWage(city) + type.Inputs.Sum(i => Value(Kg(i.Kg), State.MarketPrice[Config.GoodIndex(i.Good)])) / type.CycleHours) * HoursPerDay * 2);
            long household = Ledger.CityAccount(city.Id);
            long source = capital >= funding ? Ledger.Investors : household;
            if ((source == household && State.Ledger.Balance(household) / 10 < funding) || (e.Cell is int cell && Reserve(cell) == 0) || !Demand(type) ||
                LevelProfitPerDay(type, e.Position, city) <= 0) continue;
            Pay(source, Ledger.EnterpriseAccount(e.Id), funding, MoneyReason.CapitalInjection);
            e.Suspended = false; e.UnfundedDays = 0; e.Wage = CityWage(city);
            AllocateLabor(city);
            Log($"Частный капитал возобновляет работу «{type.Name}».");
            return;
        }
        double bestPayback = Config.Investors.MaxPaybackDays, goalPayback = bestPayback;
        Action? best = null;
        State.CapitalGoal = 0;
        // The best project is what capital saves for; the best one it can pay for now is started.
        bool Worth(double days, long cost)
        {
            if (days < goalPayback) { goalPayback = days; State.CapitalGoal = cost; }
            return cost <= capital && days < bestPayback;
        }
        foreach (var plot in State.Basins.SelectMany(b => b.Cells.Select((_, i) => new PlotRef(b, i))))
        {
            if (plot.Owner != Owner.Private || Occupied(plot.Cell) || plot.Basin.RemainingGrams[plot.Index] == 0) continue;
            var type = MineFor(plot.Basin.Good);
            Dir at = Grid.Survey(plot.Cell);
            if (type is null || CommuteCity(at) is not { } city || Recruitable(city) < type.Workers / 2) continue;
            long cost = MineOutlay(type);
            double profit = LevelProfitPerDay(type, at, city);
            if (profit <= 0 || !Worth(cost / profit, cost)) continue;
            bestPayback = cost / profit;
            best = () => BuildEnterprise(type.Id, at, Owner.Private);
        }
        foreach (var e in State.Enterprises)
        {
            if (e.Owner != Owner.Private || ExpansionPayback(e) is not double days || !Worth(days, UpgradeOutlay(types[e.Type]))) continue;
            bestPayback = days;
            var target = e;
            best = () => UpgradeEnterprise(target);
        }
        foreach (var type in Config.Enterprises.Where(t => t.Site == EnterpriseSite.NearCity && t.PrivateAllowed))
        {
            if (State.Projects.Any(p => p.Kind == ProjectKind.Enterprise && !p.Cancelled && p.Type == type.Id)) continue;
            // An idle plant of the same kind already can serve this demand.
            if (State.Enterprises.Any(e => e.Type == type.Id && !e.Closing && (e.Suspended || e.Status == EnterpriseStatus.NoInputs || StaffForSales(e) < Capacity(e)))) continue;
            double load = UnservedLoad(type);
            if (load <= 0) continue;
            foreach (var city in State.Cities)
            {
                if (Recruitable(city) < type.Workers / 2) continue;
                long cost = MineOutlay(type);
                double profit = LevelProfitPerDay(type, city.Position, city) * Math.Min(1, load);
                if (profit <= 0 || !Worth(cost / profit, cost)) continue;
                for (int i = 0; i < 16; i++)
                {
                    Dir at = city.Position.Offset(i * Math.Tau / 16, 20 / RadiusKm);
                    if (Foreign(at) || SiteTaken(at) || Terrain.At(at, State.Environment!).Water ||
                        (type.Renewable is { } renewable && !SuitableRenewable(at, renewable))) continue;
                    bestPayback = cost / profit;
                    best = () => BuildEnterprise(type.Id, at, Owner.Private);
                    break;
                }
            }
        }
        best?.Invoke();
    }

    /// <summary>
    /// What private capital still has to put by: the best project and a week of its plants' costs, which owners carry before they
    /// close one. Money beyond that has no use in business, and the owners live on it (free cash flow: Jensen, 1986).
    /// </summary>
    private long CapitalLacking()
    {
        long week = State.Enterprises.Where(e => e.Owner == Owner.Private && !e.Suspended).Sum(e => e.CostsYesterday) * 7;
        return Math.Max(0, checked(State.CapitalGoal + week) - State.Ledger.Balance(Ledger.Investors));
    }

    public CommandResult SetEnterpriseActive(long id, bool active)
    {
        var e = State.Enterprises.FirstOrDefault(e => e.Id == id);
        if (e is null || e.Owner != Owner.State) return CommandResult.Fail("Управлять можно только государственным предприятием.");
        if (e.Closing) return CommandResult.Fail("Предприятие сносят.");
        e.Suspended = !active;
        if (!active)
        {
            e.IdleCostToday += e.WorkCostCarry;
            e.WorkCostCarry = 0; e.WorkCarry = 0;
            e.Status = EnterpriseStatus.Suspended;
        }
        AllocateLabor(CityById(e.CityId)!);
        return new(true, active ? "Работа возобновлена." : "Предприятие остановлено, склад сохранён.");
    }
}
