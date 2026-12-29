using System;
using System.Linq;

namespace Ultfront.Simulation.Colony;

public sealed class OilFlow
{
    public long Ordered { get; set; }
    public long Received { get; set; }
    public long GramHours { get; set; }
    public long Product { get; set; }
    public long Freight { get; set; }

    internal OilStream View() => new(Ordered, Received, Received == 0 ? null : (double)GramHours / Received, Product, Freight);
}

public sealed class OilLedger
{
    public OilSite? Site { get; set; }
    public OilFlow Local { get; set; } = new();
    public OilFlow Import { get; set; } = new();
    public long WellSales { get; set; }
    public long FuelSales { get; set; }
    public long Wages { get; set; }
    public long TotalFuel { get; set; }
    public long Refined { get; set; }
    public long ToDepot { get; set; }
    public long Burned { get; set; }
}

public sealed record OilStream(long Ordered, long Received, double? Hours, long Product, long Freight);
public sealed record OilView(OilStream Local, OilStream Import, long WellSales, long FuelSales, long Wages,
    long TotalFuel, long Refined, long ToDepot, long Burned, long Workers, long Region, Procurement Policy, OilSite? Site);
public sealed record OilSite(int Cell, Dir Well, Dir Town, Dir Refinery, RoadEstimate Road);

public sealed partial class ColonyWorld
{
    private OilView OilPicture()
    {
        var o = State.Oil;
        return new(o.Local.View(), o.Import.View(), o.WellSales, o.FuelSales, o.Wages, o.TotalFuel,
            o.Refined, o.ToDepot, o.Burned, State.Enterprises.Where(e => e.Type == "oil-well").Sum(e => e.Workers),
            Capital.RegionId, State.Regions.Single(r => r.Id == Capital.RegionId).Policy, o.Site);
    }

    public CommandResult SetOilSource(Procurement policy)
    {
        if (policy is not (Procurement.ImportOnly or Procurement.DomesticOil or Procurement.DeliveredPrice))
            return CommandResult.Fail("Выберите режим снабжения НПЗ.");
        foreach (var region in State.Regions) region.Policy = policy;
        return new(true, "Политика закупок всех регионов изменена. Оплаченные грузы остаются в пути.");
    }

    public CommandResult SurveyOilRoute()
    {
        if (ScoutOil() is not { } site) return CommandResult.Fail("Свободный сухопутный коридор не найден. Выберите участок вручную.");
        State.Oil.Site = site;
        return new(true, $"Сохранена смета участка №{site.Cell}. Строительство оплачивается отдельно.");
    }

    // Reconnaissance only. The player still pays for and commissions each project separately.
    public OilSite? ScoutOil()
    {
        var start = Capital.Position;
        Dir? plant = null;
        for (int i = 0; i < 24 && plant == null; i++)
        {
            var at = start.Offset(i * Math.Tau / 24, 10 / RadiusKm);
            if (!SiteTaken(at) && !Terrain.At(at, State.Environment!).Water && !Foreign(at)) plant = at;
        }
        if (plant == null) return null;
        int oil = Config.GoodIndex("oil");
        OilSite? first = null;
        int checkedRoads = 0;
        foreach (var p in Plots.Where(p => p.Owner == Owner.State && p.Basin.Good == oil && p.Basin.RemainingGrams[p.Index] > 0)
                     .OrderBy(p => start.AngleTo(Grid.Survey(p.Cell))).ThenBy(p => p.Cell))
        {
            var well = Grid.Survey(p.Cell);
            if (Occupied(p.Cell) || SiteTaken(well) || Foreign(well) || Terrain.At(well, State.Environment!).Water) continue;
            var town = Geography.Between(well, start, 10 / Math.Max(10, DistanceKm(well, start)));
            if (!CanFound(town).Ok) continue;
            var estimate = EstimateRoad(start, town, 10);
            if (estimate.Error.Length > 0) continue;
            var candidate = new OilSite(p.Cell, well, town, plant.Value, estimate);
            first ??= candidate;
            if (estimate.Bridges > 0) return candidate;
            if (++checkedRoads >= 12) break;
        }
        return first;
    }
}
