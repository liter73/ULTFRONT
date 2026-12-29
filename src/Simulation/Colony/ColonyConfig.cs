using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ultfront.Simulation.Colony;

public enum GoodKind { Resource, Food, Processed, Service }
public enum EnterpriseSite { Basin, NearCity, InCity }
public enum ResourceGroup { Basic, Moderate, Rare }

public sealed record GoodDefinition(string Id, string Name, GoodKind Kind, long? GalacticPrice)
{
    public int MinimumQuality { get; init; }
    public int FreshHours { get; init; }
    public int ShelfLifeHours { get; init; }
}
/// <summary>How many basins of a resource a planet has and how rich their plots are (tonnes per plot, edge to centre).
/// The first GuaranteeCount basins come within GuaranteeMinKm..GuaranteeMaxKm of the first colony (nearest plot);
/// all others keep their nearest plot at least OthersMinKm away from it.</summary>
public sealed record BasinRule(string Good, ResourceGroup Group, int MinCount, int MaxCount, long EdgeTonnesPerPlot, long CenterTonnesPerPlot,
    int GuaranteeCount, double GuaranteeMinKm, double GuaranteeMaxKm, double OthersMinKm);
/// <summary>A basin size band: diameter in km drawn uniformly within the band, the band drawn by weight. The names are flavour only.</summary>
public sealed record BasinSize(string Name, int Weight, double MinKm, double MaxKm);
/// <summary>Land: plot grid step, spacing of basins, how investors value a plot and what a mine expansion costs.</summary>
public sealed record LandRules(double PlotKm, double MinGapKm, BasinSize[] Sizes, int LandValueDays, int UpgradeCostPermille, int StartMineLevel);
/// <summary>Taking buildings apart: steel that survives, cost and time as shares of construction, days to sell what is left (docs/rules/colony-economy.md).</summary>
public sealed record DemolitionRules(int SteelRecoveryPermille, int CostPermille, int HoursPermille, int SaleDays);
public sealed record Substitute(string Use, string Need, string Instead);
public sealed record Flow(string Good, long Kg);
public sealed record RenewableRule(long CapacityKg, long RegrowthKgPerHour, bool Forest);
public sealed record EnterpriseType(string Id, string Name, EnterpriseSite Site, string? Resource, long Workers,
    Flow[] Inputs, Flow[] Outputs, long BuildCost, long BuildSteelKg, int BuildHours, long WorkingCapital, bool PrivateAllowed, int MaxLevel)
{
    public int CycleHours { get; init; } = 1;
    public int WearPerCycle { get; init; } = 40; // thousandths of one condition permille
    public long MaintenanceSteelKg { get; init; } = 5;
    public RenewableRule? Renewable { get; init; }
    /// <summary>Owners and managers per level; null means the general society rule.</summary>
    public long? OwnersPerLevel { get; init; }
}
public sealed record NeedDefinition(string Good, bool Basic, long[] GramsPerCapitaDay, int ComfortPermille)
{
    /// <summary>Counts towards the living minimum although people can go without it.</summary>
    public bool LivingMinimum { get; init; }
}
public sealed record TierDefinition(string Name, long MinPopulation, int MinWellbeingPermille);
public sealed record CityRules(long FoundCost, long FoundSteelKg, int FoundBuildHours, long Colonists, long ColonistCash,
    Flow[] ColonistStock, double MinDistanceKm, double CommuteKm, int LaborSharePermille, int MaxGrowthBpPerDay,
    int MaxDeclineBpPerDay, int GrowthThresholdPermille);
public sealed record TransportRules(long OffroadPerTonneKm, long RoadPerTonneKm, double OffroadKmh, double RoadKmh,
    long RoadCapacityKgPerHour, long RoadCostPerKm, long RoadSteelKgPerKm, int RoadBuildHoursPer100Km, double SnapKm, double MaxRoadKm,
    FleetRules Fleet, int ServiceFullHours, int RepairPermille, LineRules Monorail, LineRules Ferry, int StreetCost);
public sealed record LineRules(int CostPerKm, int SteelKgPerKm, int TerminalCost, int Kmh, int CapacityKg,
    int PeriodHours, int TransferHours, int Tariff, int FuelGPerKm);
public sealed record FleetRules(long TruckCost, long EmptyKg, long PayloadKg, long FuelGramsPerKm, long FuelBatchKg,
    long FuelPrice, long WorkingCapital, int HandlingHours, int LocalTrucks, int RampKgPerHour, int WarehouseKg,
    int WarehouseCost, int ServiceKm, int ServiceHours, int ServiceCost, int ExpressPermille, int SubsidyPermille);
public sealed record MarketRules(int PriceStepPermille, int TargetStockHours, int StockCorrectionDays, int SalesMemoryDays, int MaxStockHours, int GalacticUrgencyHours, int FloorPermilleOfCost,
    int InputStockHours, int HouseholdBufferHours, int WageStepPermille, long MinWagePerHour, long StartWagePerHour);
public sealed record FiscalRules(int ReserveDays, int OwnerConsumptionPermille);
public sealed record InvestorRules(long StartCapital, int MaxPaybackDays);
/// <summary>How much each influence channel weighs in the overall influence share (relative weights, see docs/rules/society.md).</summary>
public sealed record InfluenceWeights(int Income, int Property, int Administration);
/// <summary>Social groups: the size of the state leadership and of private owners, how long a job takes to become stable,
/// the window of the influence channels and how long daily history is kept in full.</summary>
public sealed record SocietyRules(long CapitalLeaders, long CityLeaders, long StateEnterpriseDirectors, int LeaderWageMultiple,
    long OwnersPerPrivateLevel, int StableAfterDays, int InfluenceWindowDays, InfluenceWeights InfluenceWeights, int HistoryDays);
/// <summary>Bounded aggregate and exact histories of the same cash transfers.</summary>
public sealed record FinanceRules(int JournalDays)
{
    public int PaymentHistoryLimit { get; init; } = 8192;
}
/// <summary>Neighbouring states: how much dearer everything comes to them than to the colony, and milli-credits per head they spend on imports a day.</summary>
public sealed record NeighborRules(int CostPermille, long ImportBudgetPerHead);
public sealed record GalacticRules(int DeliveryHours, long DailyTurnover);
public sealed record StartRules(string Name, double LatitudeDeg, double LongitudeDeg, long Population, long HouseholdCash,
    long Treasury, Flow[] Stock, string[] Enterprises);

/// <summary>
/// Tunable data of the colony economy (config/colony.json). Units: goods prices in milli-credits per kg,
/// wages in milli-credits per worker-hour, construction costs and cash in credits, masses in kg,
/// consumption norms in grams per person per day. Internally masses are grams and money milli-credits.
/// </summary>
public sealed record ColonyConfig(int SchemaVersion, string Units, ulong Seed, double PlanetRadiusKm,
    GoodDefinition[] Goods, BasinRule[] Basins, LandRules Land, DemolitionRules Demolition, EnterpriseType[] Enterprises,
    NeedDefinition[] Needs, TierDefinition[] Tiers, CityRules City, TransportRules Transport, MarketRules Market,
    FiscalRules Fiscal, InvestorRules Investors, SocietyRules Society, PopulationRules Population, FinanceRules Finance, GalacticRules Galactic, NeighborRules Neighbors, StartRules Start, int[] Speeds)
{
    public Substitute[] Substitutes { get; init; } = [];
    public bool NaturalLandscape { get; init; } = true;
    public PlanetClimate Climate { get; init; } = new();
    [JsonIgnore] public EconomicCatalog Catalog { get; init; } = null!;
    public const int CurrentSchemaVersion = 4;
    public const long MilliPerCredit = 1000;
    public const long GramsPerKg = 1000;

    public static ColonyConfig Parse(string json, string catalogJson)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false,
            AllowTrailingCommas = false,
            MaxDepth = 16
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        ColonyConfig? config;
        EconomicCatalog? catalog;
        try
        {
            config = JsonSerializer.Deserialize<ColonyConfig>(json, options);
            catalog = JsonSerializer.Deserialize<EconomicCatalog>(catalogJson, options);
        }
        catch (JsonException e) { throw new ArgumentException("Invalid colony config: " + e.Message, e); }
        if (config is null) throw new ArgumentException("Empty colony config.");
        if (catalog is null) throw new ArgumentException("Empty economic catalog.");
        config = config with { Catalog = catalog };
        config.Validate();
        return config;
    }

    public int GoodIndex(string id)
    {
        for (int i = 0; i < Goods.Length; i++) if (Goods[i].Id == id) return i;
        throw new ArgumentException($"Unknown good '{id}'.");
    }
    public EnterpriseType EnterpriseTypeById(string id) =>
        Enterprises.FirstOrDefault(e => e.Id == id) ?? throw new ArgumentException($"Unknown enterprise type '{id}'.");

    /// <summary>Work, time and returned steel (kg) when an enterprise of this level is pulled down; expansions count at their own price.</summary>
    public (long Cost, long SteelKg, int Hours) DemolitionOf(EnterpriseType type, int level)
    {
        long size = 1000 + (level - 1L) * Land.UpgradeCostPermille;
        return (type.BuildCost * size / 1000 * Demolition.CostPermille / 1000, type.BuildSteelKg * size / 1000 * Demolition.SteelRecoveryPermille / 1000,
            Math.Max(1, type.BuildHours * Demolition.HoursPermille / 1000));
    }

    public void Validate()
    {
        static void Require([DoesNotReturnIf(false)] bool condition, string message)
        {
            if (!condition) throw new ArgumentException("Invalid colony config: " + message);
        }
        Require(SchemaVersion == CurrentSchemaVersion, $"schemaVersion must be {CurrentSchemaVersion}.");
        Require(Climate is { Valid: true }, "invalid planetary climate");
        Require(PlanetRadiusKm is >= 100 and <= 100_000, "planetRadiusKm must be within 100..100000.");
        Require(Goods is { Length: > 0 } && Goods.Select(g => g.Id).Distinct().Count() == Goods.Length, "goods must be unique.");
        foreach (var g in Goods)
            Require(!string.IsNullOrWhiteSpace(g.Id) && !string.IsNullOrWhiteSpace(g.Name) &&
                (g.GalacticPrice is null || g.GalacticPrice > 0) && g.ShelfLifeHours >= 0 && g.MinimumQuality is >= 0 and <= 1000 && g.FreshHours >= 0, $"good {g.Id}: invalid price or shelf life.");
        foreach (var g in Goods.Where(g => g.Kind == GoodKind.Service))
            Require(g.GalacticPrice is null && g.ShelfLifeHours == 0 && Basins.All(b => b.Good != g.Id) &&
                City.ColonistStock.Concat(Start.Stock).All(f => f.Good != g.Id), $"service {g.Id} cannot be imported, mined or stocked.");
        Require(Catalog is not null, "economic catalog is required.");
        Catalog.Validate(Goods);
        var goods = Goods.Select(g => g.Id).ToHashSet();
        foreach (var alt in Substitutes)
            Require(alt.Need != alt.Instead && Goods.Count(g => (g.Id == alt.Need || g.Id == alt.Instead) && g.Kind != GoodKind.Service) == 2 &&
                (alt.Use == "household" ? Needs.Any(n => n.Good == alt.Need) :
                Enterprises.Any(e => e.Id == alt.Use && e.Inputs.Any(i => i.Good == alt.Need))), "invalid substitution");
        Require(Basins.Select(d => d.Good).Distinct().Count() == Basins.Length, "one basin rule per good.");
        foreach (var d in Basins)
            Require(goods.Contains(d.Good) && d.MinCount >= 1 && d.MaxCount >= d.MinCount && d.MaxCount <= 50 &&
                d.EdgeTonnesPerPlot > 0 && d.CenterTonnesPerPlot >= d.EdgeTonnesPerPlot && d.CenterTonnesPerPlot <= 10_000_000 &&
                d.GuaranteeCount >= 0 && d.GuaranteeCount <= d.MinCount && d.OthersMinKm >= 0 &&
                (d.GuaranteeCount == 0 ? d.GuaranteeMinKm == 0 && d.GuaranteeMaxKm == 0 : d.GuaranteeMinKm >= 0 && d.GuaranteeMaxKm > d.GuaranteeMinKm),
                $"basin rule {d.Good} is inconsistent.");
        Require(Demolition is { SteelRecoveryPermille: >= 0 and <= 1000, CostPermille: >= 0 and <= 1000, HoursPermille: >= 0 and <= 1000, SaleDays: > 0 },
            "demolition returns and costs no more than was built.");
        var l = Land;
        Require(l.PlotKm is >= 1 and <= 200 && l.MinGapKm >= 0 && l.Sizes is { Length: > 0 } && l.LandValueDays > 0 &&
            l.UpgradeCostPermille is >= 0 and <= 10_000 && l.StartMineLevel >= 1, "land rules are out of range.");
        foreach (var size in l.Sizes)
            Require(!string.IsNullOrWhiteSpace(size.Name) && size.Weight > 0 && size.MinKm >= 3 * l.PlotKm && size.MaxKm >= size.MinKm &&
                size.MaxKm <= PlanetRadiusKm, $"basin size {size.Name}: positive weight, at least three plots across, smaller than the planet.");
        Require(Enterprises.Select(e => e.Id).Distinct().Count() == Enterprises.Length, "enterprise ids must be unique.");
        foreach (var e in Enterprises)
        {
            Require(!string.IsNullOrWhiteSpace(e.Name) && e.Workers > 0 && e.Outputs.Length > 0 && e.BuildCost >= 0 &&
                e.BuildSteelKg >= 0 && e.BuildHours > 0 && e.WorkingCapital >= 0, $"enterprise {e.Id} needs workers, outputs and costs.");
            Require(e.Inputs.Concat(e.Outputs).All(f => goods.Contains(f.Good) && f.Kg > 0) &&
                e.Inputs.Select(f => f.Good).Distinct().Count() == e.Inputs.Length &&
                e.Outputs.Select(f => f.Good).Distinct().Count() == e.Outputs.Length &&
                e.CycleHours is >= 1 and <= 168 && e.WearPerCycle is >= 0 and <= 1000 && e.MaintenanceSteelKg >= 0,
                $"enterprise {e.Id} uses invalid flows or production parameters.");
            Require(e.Site == EnterpriseSite.Basin ? e.Resource is not null && Basins.Any(d => d.Good == e.Resource) &&
                e.Inputs.Length == 0 && e.Outputs.Length == 1 && e.Outputs[0].Good == e.Resource && e.Renewable is null : e.Resource is null,
                $"enterprise {e.Id}: invalid natural resource site.");
            var services = e.Inputs.Concat(e.Outputs).Where(f => Goods.Any(g => g.Id == f.Good && g.Kind == GoodKind.Service)).ToArray();
            Require(e.Site == EnterpriseSite.InCity ? services.Length == 1 && e.Outputs.Length == 1 && services[0] == e.Outputs[0] &&
                e.CycleHours == 1 && e.WearPerCycle == 0 && e.MaintenanceSteelKg == 0 && e.Outputs[0].Kg * GramsPerKg * 24 >= e.Workers : services.Length == 0,
                $"enterprise {e.Id}: a city firm sells exactly one service, others sell none.");
            Require(e.OwnersPerLevel is null or >= 1, $"enterprise {e.Id}: owners per level must be positive.");
            Require(e.MaxLevel is >= 1 and <= 20 && (e.Site != EnterpriseSite.Basin || e.MaxLevel >= l.StartMineLevel),
                $"enterprise {e.Id}: invalid expansion limit.");
            Require(e.Renewable is null || (e.Site == EnterpriseSite.NearCity && e.Inputs.Length == 0 &&
                e.Outputs.Length == 1 && e.Renewable.CapacityKg >= e.Outputs[0].Kg && e.Renewable.RegrowthKgPerHour > 0),
                $"enterprise {e.Id}: invalid renewable resource.");
        }
        Require(Tiers is { Length: > 0 } && Tiers[0].MinPopulation == 0, "the first tier starts at population 0.");
        for (int i = 1; i < Tiers.Length; i++)
            Require(Tiers[i].MinPopulation > Tiers[i - 1].MinPopulation && Tiers[i].MinWellbeingPermille is > 0 and <= 1000,
                "tiers need growing population thresholds and wellbeing within 1..1000.");
        Require(Needs.Select(n => n.Good).Distinct().Count() == Needs.Length && Needs.Any(n => n.Basic), "needs are unique, at least one basic.");
        foreach (var n in Needs)
            Require(goods.Contains(n.Good) && n.GramsPerCapitaDay.Length == Tiers.Length && n.GramsPerCapitaDay.All(x => x is >= 0 and <= 100_000) &&
                n.ComfortPermille is >= 0 and <= 1000, $"need {n.Good}: one norm per tier, comfort share 0..1000.");
        Require(Needs.Sum(n => n.ComfortPermille) <= 1000, "comfort shares sum to at most 1000.");
        Require(goods.Contains("steel"), "steel is the construction material.");
        var c = City;
        Require(c.FoundCost >= 0 && c.FoundSteelKg >= 0 && c.FoundBuildHours > 0 && c.Colonists > 0 && c.ColonistCash >= 0 &&
            c.ColonistStock.All(f => goods.Contains(f.Good) && f.Kg > 0) && c.MinDistanceKm > 0 && c.CommuteKm > 0 &&
            c.LaborSharePermille is > 0 and <= 1000 && c.MaxGrowthBpPerDay is >= 0 and <= 1000 && c.MaxDeclineBpPerDay is >= 0 and <= 1000 &&
            c.GrowthThresholdPermille is > 0 and < 1000, "city rules are out of range.");
        var t = Transport;
        Require(t.OffroadPerTonneKm > 0 && t.RoadPerTonneKm > 0 && t.RoadPerTonneKm <= t.OffroadPerTonneKm && t.OffroadKmh > 0 &&
            t.RoadKmh >= t.OffroadKmh && t.RoadCapacityKgPerHour > 0 && t.RoadCostPerKm >= 0 && t.RoadSteelKgPerKm >= 0 &&
            t.RoadBuildHoursPer100Km > 0 && t.SnapKm > 0 && t.MaxRoadKm > 1, "transport rules: roads must be cheaper and faster than off-road.");
        Require(t.Fleet is { TruckCost: > 0, EmptyKg: > 0, PayloadKg: > 0, FuelGramsPerKm: > 0, FuelBatchKg: > 0,
            FuelPrice: > 0, WorkingCapital: > 0, HandlingHours: > 0 } && goods.Contains("fuel"), "fleet rules must be positive and require fuel.");
        Require(t.Fleet is { LocalTrucks: > 1 and <= 1000, RampKgPerHour: > 0, WarehouseKg: > 0, WarehouseCost: > 0,
            ServiceKm: > 0, ServiceHours: > 0, ServiceCost: > 0, ExpressPermille: >= 1000, SubsidyPermille: > 0 and < 1000 },
            "invalid depot, express or service limits.");
        Require(t.ServiceFullHours > 0 && t.RepairPermille is > 0 and <= 1000 &&
            t.RoadCapacityKgPerHour <= long.MaxValue / GramsPerKg / t.ServiceFullHours, "road service interval or repair cost is invalid.");
        foreach (var line in new[] { t.Monorail, t.Ferry })
            Require(line is { CostPerKm: > 0, SteelKgPerKm: > 0, TerminalCost: > 0, Kmh: > 0, CapacityKg: > 0,
                PeriodHours: > 0, TransferHours: > 0, Tariff: > 0, FuelGPerKm: > 0 } && t.StreetCost > 0, "transport line parameters");
        var m = Market;
        Require(m.PriceStepPermille is > 0 and <= 500 && m.TargetStockHours > 0 && m.StockCorrectionDays > 0 && m.SalesMemoryDays > 0 && m.MaxStockHours >= m.TargetStockHours && m.GalacticUrgencyHours > 0 &&
            m.FloorPermilleOfCost is > 0 and <= 2000 && m.InputStockHours > 0 && m.HouseholdBufferHours >= 0 &&
            m.WageStepPermille is > 0 and <= 500 && m.MinWagePerHour > 0 && m.StartWagePerHour >= m.MinWagePerHour, "market rules are out of range.");
        var f = Fiscal;
        Require(f.ReserveDays > 0 && f.OwnerConsumptionPermille is >= 0 and <= 1000, "fiscal rules are out of range.");
        string? problem = Population.Problem();
        Require(problem is null, "population: " + problem + ".");
        Require(Population.Policies.Take(4).All(p => p.Values.All(v => v <= (p.Kind == PolicyKind.Benefits ? 2000 : 1000))), "taxes and social spending are shares of a whole.");
        var so = Society;
        Require(so.CapitalLeaders >= 1 && so.CityLeaders >= 1 && so.StateEnterpriseDirectors >= 0 && so.LeaderWageMultiple is >= 1 and <= 20 &&
            so.OwnersPerPrivateLevel >= 1 && so.StableAfterDays is >= 1 and <= 365 && so.InfluenceWindowDays is >= 1 and <= 365 &&
            so.InfluenceWeights.Income >= 0 && so.InfluenceWeights.Property >= 0 && so.InfluenceWeights.Administration >= 0 &&
            so.InfluenceWeights.Income + so.InfluenceWeights.Property + so.InfluenceWeights.Administration > 0 && so.HistoryDays is >= 30 and <= 3650,
            "society rules are out of range.");
        Require(Finance.JournalDays is >= 1 and <= 365 && Finance.PaymentHistoryLimit is >= 16 and <= 16384,
            "finance rules are out of range.");
        Require(Investors.StartCapital >= 0 && Investors.MaxPaybackDays > 0 && Galactic.DeliveryHours >= 0 && Galactic.DailyTurnover > 0, "investor and galactic rules are out of range.");
        Require(Neighbors.CostPermille is >= 1000 and <= 100_000 && Neighbors.ImportBudgetPerHead is >= 0 and <= 1_000_000, "neighbor rules are out of range.");
        var s = Start;
        Require(!string.IsNullOrWhiteSpace(s.Name) && s.LatitudeDeg is >= -90 and <= 90 && s.LongitudeDeg is >= -180 and <= 180 &&
            s.Population > 0 && s.HouseholdCash >= 0 && s.Treasury >= 0 && s.Stock.All(x => goods.Contains(x.Good) && x.Kg > 0) &&
            s.Enterprises.All(id => Enterprises.Any(e => e.Id == id)), "start rules reference unknown goods or enterprises.");
        foreach (var id in s.Enterprises.Select(EnterpriseTypeById).Where(e => e.Site == EnterpriseSite.Basin).Select(e => e.Resource))
            Require(Basins.Single(d => d.Good == id).GuaranteeCount > 0 && Basins.Single(d => d.Good == id).GuaranteeMaxKm <= City.CommuteKm,
                $"a starting {id} mine needs a guaranteed basin within commute distance.");
        Require(Speeds is { Length: > 1 } && Speeds[0] == 0 && Speeds.Zip(Speeds.Skip(1)).All(p => p.Second > p.First) && Speeds[^1] <= 1000,
            "speeds start with 0 (pause) and grow.");
    }
}
