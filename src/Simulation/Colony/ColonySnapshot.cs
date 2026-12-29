using System;
using System.Collections.Generic;
using System.Linq;

namespace Ultfront.Simulation.Colony;

/// <summary>For a service the kg fields count worker-hours, and MarketPrice is milli-credits per hour.</summary>
public sealed record GoodView(string Id, string Name, GoodKind Kind, long? GalacticPrice, long MarketPrice,
    long TradedYesterdayKg, long ImportedYesterdayKg, ResourceGroup? Group);
public sealed record NeedView(int Good, bool Basic, long RequiredKg, long ConsumedKg, int SatisfactionPermille, long StockKg, long PriceMilli);
public sealed record CityView(long Id, string Name, Dir Position, bool Capital, long Population, int Tier, string TierName,
    int WellbeingPermille, long LaborForce, long Employed, long Cash, long IncomeYesterday, long SpentYesterday, NeedView[] Needs);
public sealed record EnterpriseView(long Id, string Type, string Name, Owner Owner, long CityId, Dir Position, int? Cell,
    int Level, int MaxLevel, bool Upgrading, long Workers, long RequiredWorkers, long Wage, long Cash, EnterpriseStatus Status, int[] Outputs, int[] Inputs, long[] StockKg,
    long[] Price, long ProducedYesterdayKg, long RevenueYesterday, long CostsYesterday, long TaxYesterday, long DividendYesterday,
    int ConditionPermille, long RenewableKg, long RenewableCapacityKg, int CycleHours, long ProductionCostYesterday,
    long SoldCostYesterday, long IdleCostYesterday, long MaintenanceYesterday, long WasteYesterdayKg, int[] StockQuality,
    int LotCount, bool Suspended, long InventoryValue, long SpoilageCostYesterday, ProductionRun? LastBatch, bool InCity, bool Closing, long SaleEnds,
    long WantedWorkers, long GrowthFund);
/// <summary>Static outline and starting reserves of a basin; built once and shared by every snapshot.</summary>
public sealed record BasinView(long Id, int Good, Dir Center, double SizeKm, int[] Cells, long[] InitialTonnes)
{
    public long TotalInitialTonnes { get; } = InitialTonnes.Sum();
}
/// <summary>A plot that differs from untouched state land: sold, built on or partly mined.</summary>
public sealed record PlotView(int Cell, long BasinId, int Good, Owner Owner, long RemainingTonnes, long InitialTonnes, long? EnterpriseId, long? ProjectId);
public sealed record ProjectView(long Id, ProjectKind Kind, string Type, string Name, Owner Owner, Dir Position, Dir End, int? Cell, long? EnterpriseId,
    long SteelRequiredKg, long SteelDeliveredKg, int HoursLeft, int HoursTotal, long WorkCost, long WorkPaid, long Cash, bool Cancelled, long SaleEnds,
    SupplyView? Supply);
public sealed record SupplyView(long ReservedKg, long TransitKg, long MissingKg, long Locked, long Freight, long? NextArrival, SupplyWait Wait, bool Hold, long OrderId, long Deadline, bool Strict, long Supplier, int MinQuality, SellerView[] Sellers);
public sealed record RoadView(long Id, Dir A, Dir B, double LengthKm, long FlowYesterdayKg, long CapacityKgPerHour, RoadAccess Access);
public sealed record ShipmentView(Dir From, Dir To, int Good, long Kg, bool Galactic, bool ViaRoad, Dir Position, long HoursLeft, bool Waiting);
/// <summary>One social category: people, shares (permille), raw influence per channel and income per source over the window
/// (milli-credits), people a window ago, and people per city (parallel to the snapshot's cities).</summary>
public sealed record SocialCategoryView(SocialCategory Category, long Population, int PopulationPermille, int InfluencePermille,
    long[] Channels, long[] IncomeBySource, long PopulationWindowAgo, long[] ByCity);
/// <summary>Society of the colony: categories, channel totals and weights, job transitions over the window, daily history.</summary>
public sealed record SocietyView(SocialCategoryView[] Categories, long[] ChannelTotals, int[] ChannelWeights, int WindowDays,
    long Hired, long Stabilized, long LostStable, SocietyDay[] History);

/// <summary>Read-only picture of the world for the interface; built on the simulation thread, never mutated.</summary>
public sealed record ColonySnapshot(long Hour, long Treasury, long InvestorsCash,
    long StateIncomeYesterday, long StateSpendingYesterday, long ImportSpendYesterday, long Population,
    GoodView[] Goods, CityView[] Cities, EnterpriseView[] Enterprises, BasinView[] Basins, PlotView[] Plots, ProjectView[] Projects,
    RoadView[] Roads, int ShipmentCount, ShipmentView[] Shipments, ColonyEvent[] Events, double PlanetRadiusKm, int GridSize,
    SocietyView Society, FinanceView Finance, Atlas Atlas, FluidFrame Environment, PopulationView People, FleetView Fleet, MarketView[] Markets, HubView[] Hubs, LineView[] Lines, AccessView[] Access, OilView Oil)
{
    /// <summary>Plot state for any cell of a basin: the changed plots list first, else untouched state land.</summary>
    public PlotView? Plot(int cell)
    {
        foreach (var p in Plots) if (p.Cell == cell) return p;
        foreach (var b in Basins)
        {
            int i = Array.IndexOf(b.Cells, cell);
            if (i >= 0) return new PlotView(cell, b.Id, b.Good, Owner.State, b.InitialTonnes[i], b.InitialTonnes[i], null, null);
        }
        return null;
    }
    public long Day => Hour / ColonyWorld.HoursPerDay + 1;
    public int HourOfDay => (int)(Hour % ColonyWorld.HoursPerDay);
}

public sealed partial class ColonyWorld
{
    public const int SnapshotShipmentLimit = 200;
    private BasinView[]? basinViews;
    private SocietyView? societyView;
    private SocietyMeasure? societyViewSource;

    /// <summary>The society picture, rebuilt only when the measurement changes (labor allocation or the daily record).</summary>
    private SocietyView SocietyPicture()
    {
        var m = MeasureSociety();
        if (societyView is not null && ReferenceEquals(societyViewSource, m)) return societyView;
        var rules = Config.Society;
        var history = State.SocietyHistory.ToArray();
        long today = State.Hour / HoursPerDay;
        var window = history.Where(d => d.Day > today - rules.InfluenceWindowDays).ToArray();
        var past = history.LastOrDefault(d => d.Day <= today - rules.InfluenceWindowDays) ?? history.FirstOrDefault();
        var categories = Enumerable.Range(0, CategoryCount).Select(k => new SocialCategoryView((SocialCategory)k, m.Population[k],
            m.PopulationPermille[k], m.InfluencePermille[k], m.Channels.Select(c => c[k]).ToArray(),
            m.IncomeBySource.Skip(k * SourceCount).Take(SourceCount).ToArray(), past?.Population[k] ?? m.Population[k],
            m.CityPopulation.Select(c => c[k]).ToArray())).ToArray();
        societyView = new SocietyView(categories, m.ChannelTotals.ToArray(),
            [rules.InfluenceWeights.Income, rules.InfluenceWeights.Property, rules.InfluenceWeights.Administration], rules.InfluenceWindowDays,
            window.Sum(d => d.Hired), window.Sum(d => d.Stabilized), window.Sum(d => d.LostStable), history);
        societyViewSource = m;
        return societyView;
    }

    private ShipmentView CargoView(Shipment cargo)
    {
        double elapsed=Math.Max(0,Hour-cargo.DepartHour);
        var leg=cargo.Path.FirstOrDefault(x=>x.End>elapsed);
        if (cargo.DivertAt <= Hour) return new(cargo.From,cargo.To,cargo.Good,cargo.Grams/1000,cargo.Galactic,cargo.ViaRoad,cargo.SafeNode,0,true);
        var at=leg is null
            ? Geography.Between(cargo.From,cargo.To,elapsed/Math.Max(1,cargo.ArriveHour-cargo.DepartHour))
            : Geography.Between(leg.From,leg.To,Math.Clamp((elapsed-leg.Start)/(leg.End-leg.Start),0,1));
        return new(cargo.From,cargo.To,cargo.Good,cargo.Grams/1000,cargo.Galactic,cargo.ViaRoad,at,cargo.ArriveHour-Hour,Hour<cargo.DepartHour);
    }

    public ColonySnapshot Snapshot()
    {
        var s = State;
        long Kg(long grams) => grams / ColonyConfig.GramsPerKg;
        var goods = Config.Goods.Select((g, i) => new GoodView(g.Id, g.Name, g.Kind, GalacticPrice(i), s.MarketPrice[i],
            Kg(s.TradedYesterday[i]), Kg(s.ImportedYesterday[i]), Config.Basins.FirstOrDefault(d => d.Good == g.Id)?.Group)).ToArray();
        var cities = s.Cities.Select(c => new CityView(c.Id, c.Name, c.Position, c.Id == Capital.Id, c.Population, c.Tier,
            Config.Tiers[c.Tier].Name, c.WellbeingPermille, c.LaborForce, c.Employed, s.Ledger.Balance(Ledger.CityAccount(c.Id)),
            c.IncomeYesterday, c.SpentYesterday,
            Config.Needs.Select((n, i) =>
            {
                int g = needGood[i];
                long required = c.RequiredYesterday[g];
                int sat = required == 0 ? 1000 : (int)Math.Min(1500, c.ConsumedYesterday[g] * 1000 / required);
                return new NeedView(g, n.Basic, Kg(required), Kg(c.ConsumedYesterday[g]), sat, Kg(c.Stock[g]), c.LastPrice[g]);
            }).Where(n => n.RequiredKg > 0 || Config.Needs.First(x => Config.GoodIndex(x.Good) == n.Good).GramsPerCapitaDay[c.Tier] > 0).ToArray())).ToArray();
        var enterprises = s.Enterprises.Select(e =>
        {
            var t = types[e.Type];
            return new EnterpriseView(e.Id, e.Type, t.Name, e.Owner, e.CityId, e.Position, e.Cell, e.Level, t.MaxLevel,
                Expanding(e), e.Workers, Capacity(e), e.Wage,
                s.Ledger.Balance(Ledger.EnterpriseAccount(e.Id)), e.Status,
                t.Outputs.Select(o => Config.GoodIndex(o.Good)).ToArray(), t.Inputs.Select(i => Config.GoodIndex(i.Good)).ToArray(),
                e.Stock.Select(Kg).ToArray(), e.Price.ToArray(), Kg(e.ProducedYesterday), e.RevenueYesterday, e.CostsYesterday,
                e.TaxYesterday, e.DividendYesterday, e.ConditionPermille, Kg(e.RenewableGrams), Kg(e.RenewableCapacity),
                t.CycleHours, e.ProductionCostYesterday, e.SoldCostYesterday, e.IdleCostYesterday, e.MaintenanceYesterday,
                Kg(e.WasteYesterday), Config.Goods.Select(g => LotQuality(e.Lots.Where(l => l.GoodId == g.Id))).ToArray(),
                e.Lots.Count, e.Suspended, LotCost(e.Lots), e.SpoilageCostYesterday, e.LastBatch, InCity(e), e.Closing, e.SaleEnds,
                WantedWorkers(e), GrowthFund(e));
        }).ToArray();
        basinViews ??= s.Basins.Select(b => new BasinView(b.Id, b.Good, b.Center, b.SizeKm, b.Cells.ToArray(),
            b.InitialGrams.Select(x => x / 1_000_000).ToArray())).ToArray();
        var changed = new List<PlotView>();
        var enterpriseAt = s.Enterprises.Where(e => e.Cell is not null).ToDictionary(e => e.Cell!.Value, e => e.Id);
        var projectAt = s.Projects.Where(p => p.Cell is not null && p.Kind == ProjectKind.Enterprise).ToDictionary(p => p.Cell!.Value, p => p.Id);
        foreach (var b in s.Basins)
            for (int i = 0; i < b.Cells.Length; i++)
            {
                int cell = b.Cells[i];
                bool built = enterpriseAt.TryGetValue(cell, out long eid), building = projectAt.TryGetValue(cell, out long pid);
                if (b.Owners[i] == Owner.State && !built && !building && b.RemainingGrams[i] == b.InitialGrams[i]) continue;
                changed.Add(new PlotView(cell, b.Id, b.Good, b.Owners[i], b.RemainingGrams[i] / 1_000_000, b.InitialGrams[i] / 1_000_000,
                    built ? eid : null, building ? pid : null));
            }
        var projects = s.Projects.Select(p => new ProjectView(p.Id, p.Kind, p.Type, p.Name, p.Owner, p.Position, p.End, p.Cell, p.EnterpriseId,
            Kg(p.SteelRequired), Kg(p.SteelDelivered), p.HoursLeft, p.HoursTotal, p.WorkCost, p.WorkPaid,
            s.Ledger.Balance(Ledger.ProjectAccount(p.Id)), p.Cancelled, p.SaleEnds,
            p.Order is { } o ? new SupplyView(Kg(o.ReservedGrams), Kg(p.SteelInTransit), Kg(OpenGrams(p)), o.ReservedCost,
                o.Lines.Where(l => l.State is LineState.Shipped or LineState.Received).Sum(l => l.Fee),
                o.Lines.Where(l => l.State == LineState.Shipped).Min(l => (long?)l.ArrivalHour), o.Wait, o.Hold, o.Id, o.Deadline, o.HardDeadline, o.Supplier, o.MinQuality,
                State.Enterprises.Where(e => e.Price[steel] > 0 && !e.Closing).Select(e =>
                {
                    var route = RouteFor(e.Position, p.Position);
                    return new SellerView(e.Id, types[e.Type].Name, Kg(e.Stock[steel]), e.Price[steel],
                        LotQuality(e.Lots.Where(l => l.GoodId == "steel")), route.Hours, TransportFee(1_000_000, route));
                }).ToArray()) : null)).ToArray();
        var roads = s.Roads.Select(r => new RoadView(r.Id, Node(r.A).Position, Node(r.B).Position, r.LengthKm, Kg(r.FlowYesterday),
            Config.Transport.RoadCapacityKgPerHour, RoadStatus(r))).ToArray();
        var shipments = s.Shipments.Where(x => x.Grams >= 1000).Take(SnapshotShipmentLimit)
            .Select(CargoView).ToArray();
        return new ColonySnapshot(s.Hour, s.Ledger.Balance(Ledger.Treasury), s.Ledger.Balance(Ledger.Investors),
            s.StateIncomeYesterday, s.StateSpendingYesterday, s.ImportSpendYesterday, s.Cities.Sum(c => c.Population),
            goods, cities, enterprises, basinViews, changed.ToArray(), projects, roads, s.Shipments.Count, shipments, s.Events.ToArray(), Config.PlanetRadiusKm, Grid.Size,
            SocietyPicture(), Finance(), AtlasView(), s.Environment!, PopulationPicture(), FleetPicture(), LocalMarkets(), FreightPicture(), LinesPicture(), State.Cities.Select(AccessOf).ToArray(), OilPicture());
    }
}
