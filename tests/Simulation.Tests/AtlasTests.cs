using Ultfront.Simulation.Colony;
using System.Text.Json;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class AtlasTests
{
    [Fact]
    public void ClimateAndBordersConstrainBuilding()
    {
        var w=ColonyWorlds.New();
        var copy=ColonyWorlds.New();
        var sites=w.Grid.Centers.Where((_,i)=>i%53==0).ToArray();
        Assert.Equal(sites.Select(w.Terrain.At),sites.Select(copy.Terrain.At));
        Assert.Empty(Enum.GetValues<Biome>().Except(sites.Select(p=>w.Terrain.At(p).Zone)));
        Assert.False(w.FoundCity(sites.First(p=>w.Terrain.At(p).Water),"Sea").Ok);
        Assert.All(w.Plots,p=>Assert.False(w.Terrain.At(w.Grid.Center(p.Cell)).Water));
        Assert.Equal(2,w.State.Neighbors.Count);
        foreach(var n in w.State.Neighbors)
        {
            Assert.False(w.FoundCity(n.Center,"Claim").Ok);
            Assert.False(w.BuildRoad(n.Center,n.Center.Offset(1,.02)).Ok);
        }
    }

    [Fact]
    public void RegionsControlJobsAndRealPayments()
    {
        var w=ColonyWorlds.New();
        var reg=w.State.Regions.Single();
        Assert.False(w.Govern(reg.Id,Priority.Food,-1,"West").Ok);
        Assert.True(w.Govern(reg.Id,Priority.Manufacturing,50,"West").Ok);
        Assert.Equal(600,w.State.Enterprises.Single(e=>e.Type=="steel-mill").Workers);
        ColonyWorlds.Run(w,24);
        Assert.Equal(50000,reg.PaidYesterday);
        Assert.Equal(50000,w.State.Journal.Single().Lines.Single(l=>l.Reason==MoneyReason.RegionalAid).Amount);
        Assert.Equal("West",w.Snapshot().Atlas.Regions.Single().Name);
    }

    [Fact]
    public void DistrictsMergeAndSeparateWithoutLosingPopulation()
    {
        var w=ColonyWorlds.New();
        Assert.True(w.FoundCity(ColonyWorlds.Near(w,w.Capital.Position,130),"Port").Ok);
        ColonyWorlds.Run(w,360);
        var city=w.State.Cities.Last();
        Assert.Equal(2,w.State.Regions.Count);
        Assert.True(w.MoveCity(city.Id,w.Capital.RegionId).Ok);
        var snapshot=w.Snapshot();
        Assert.Equal(snapshot.Population,snapshot.Atlas.Regions.Single().Population);
        Assert.True(w.MoveCity(city.Id,0).Ok);
        Assert.Equal(2,w.State.Regions.Count);
        Assert.False(w.MoveCity(city.Id,0).Ok);
        w.CheckInvariants();
    }

    [Fact]
    public void ExportsSurviveSaveAndReachNeighbor()
    {
        var w=ColonyWorlds.New();
        Assert.True(w.SetTrade(0,true).Ok);
        Assert.True(w.Govern(w.Capital.RegionId,Priority.Food,10,"North").Ok);
        ColonyWorlds.Run(w,24*7);
        var restored=ColonyWorld.Restore(w.Config,JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);
        ColonyWorlds.Run(w,24*18);
        ColonyWorlds.Run(restored,24*18);
        Assert.Equal(w.StateHash(),restored.StateHash());
        Assert.True(w.State.Neighbors[0].ImportedKg>0);
        Assert.Contains(w.State.Journal.SelectMany(d=>d.Lines),l=>l.Reason==MoneyReason.Export);
        Assert.Equal(0,w.State.Neighbors[1].ImportedKg);
    }

    [Fact]
    public void FreightUsesConsecutiveRoadsAtDifferentHours()
    {
        var w=ColonyWorlds.New();
        var a=w.Capital.Position;
        var b=ColonyWorlds.Near(w,a,100,1);
        var c=ColonyWorlds.Near(w,a,200,1);
        Assert.True(w.BuildRoad(a,b).Ok);
        Assert.True(w.BuildRoad(b,c).Ok);
        ColonyWorlds.Run(w,240);
        var route=w.RouteFor(a,c);
        Assert.Equal(2,route.Legs.Length);
        Assert.Equal(0,route.Legs[0].Start);
        Assert.True(route.Legs[1].Start>1);
        Assert.True(w.FoundCity(c,"Port").Ok);
        bool booked=false;
        for(int h=0;h<48;h++)
        {
            w.AdvanceOneHour();
            w.CheckInvariants();
            if(!w.State.Roads.Any(r=>r.Entries.Count>0)) continue;
            booked=true;
            var restored=ColonyWorld.Restore(w.Config,JsonSerializer.Deserialize<ColonyState>(w.ExportJson())!);
            ColonyWorlds.Run(w,24);
            ColonyWorlds.Run(restored,24);
            Assert.Equal(w.StateHash(),restored.StateHash());
            break;
        }
        Assert.True(booked);
    }

    [Fact]
    public void VersionFourAccountsConvertIncludingOpenDay()
    {
        var w=ColonyWorlds.New();
        ColonyWorlds.Run(w,50);
        var s=w.State;
        static long Old(long id) => id>=0 ? id : (1+Ledger.Kind(id))*1_000_000+Ledger.Entity(id);
        s.Ledger.Balances=new(s.Ledger.Balances.ToDictionary(x=>Old(x.Key),x=>x.Value));
        s.DayOpening=new(s.DayOpening.ToDictionary(x=>Old(x.Key),x=>x.Value));
        static JournalLine OldLine(JournalLine line) => line with { From = Old(line.From), To = Old(line.To) };
        s.JournalToday = s.JournalToday.Select(OldLine).ToList();
        s.Journal = s.Journal.Select(day => day with { Lines = day.Lines.Select(OldLine).ToArray() }).ToList();
        s.Regions.Clear(); s.Neighbors.Clear(); s.GoodIds=[]; s.SchemaVersion=4;
        var migrated=ColonyWorld.Restore(w.Config,s);
        Assert.Single(migrated.State.Regions);
        ColonyWorlds.Run(migrated,72);
    }
}
