using System.Text.Json;
using System.Text.Json.Nodes;
using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class ClimateTests
{
    private static readonly Dir Home = Dir.FromLatLon(27.5,23);

    [Fact]
    public void SunFollowsTheHourAndTheSeason()
    {
        Assert.Equal(3000, ColonyWorlds.Config.PlanetRadiusKm);
        var zero = Dir.FromLatLon(0,0);
        var upright = new Geography(2,zero,3000,new PlanetClimate(SolarFlux:1200,TiltDeg:0));
        Assert.Equal(1200,upright.Incoming(zero,12),6);
        Assert.Equal(0,upright.Incoming(zero,0));
        var north = Dir.FromLatLon(90,0);
        var tilted = new Geography(1,north,3000,new PlanetClimate(YearDays:360));
        Assert.True(tilted.Incoming(north,90*24)>0);
        Assert.Equal(0,tilted.Incoming(north,270*24));
    }

    [Fact]
    public void HeatAndWaterHaveNoHiddenSources()
    {
        var land = new Geography(7,Home,3000,new PlanetClimate(),true);
        var planet = new PlanetFluid(land);
        var state = planet.Seedling();
        double heat = planet.Heat(state), water = planet.Water(state), gained = 0, lost = 0;
        for (int k=1;k<=400;k++)
        {
            planet.Advance(state,k*6L);
            gained += (state.Absorbed-state.Emitted)*PlanetFluid.StepSeconds*planet.PlanetArea;
            lost += planet.SeaGain;
        }
        // 1 J/m² against about 2e9 J/m² of sunlight, a millionth of a millimetre against 300 mm of rain.
        Assert.InRange((planet.Heat(state)-heat-gained)/planet.PlanetArea,-1,1);
        Assert.InRange((planet.Water(state)-water+lost)/planet.PlanetArea,-1e-6,1e-6);
    }

    [Fact]
    public void ClimateNeitherCoolsNorWarmsOverTenYears()
    {
        var land = new Geography(927,Home,3000,new PlanetClimate(),true);
        var planet = new PlanetFluid(land);
        var state = planet.Load(land.Normals.Start);
        double first = 0, last = 0;
        for (int year=0;year<10;year++) for (int k=1;k<=1461;k++)
        {
            planet.Advance(state,k*6L);
            if (year==0) first += planet.Mean(state.Air)/1461;
            if (year==9) last += planet.Mean(state.Air)/1461;
        }
        Assert.InRange(first,10,18);
        Assert.InRange(last-first,-1,1);
    }

    [Fact]
    public void PlanetOfEarthSizeHasEarthlikeBelts()
    {
        // Sea level raised until land covers 29% of the planet, as on Earth.
        var normals = new Geography(7,Home,6371,new PlanetClimate(SeaLevelM:1050),true).Normals;
        double Belt(double[][] table,double from,double to)
        {
            var cells = Enumerable.Range(0,PlanetFluid.Grid.CellCount).Where(i =>
                Math.Abs(PlanetFluid.Grid.Centers[i].LatitudeDeg)>=from && Math.Abs(PlanetFluid.Grid.Centers[i].LatitudeDeg)<to).ToArray();
            return table.Average(month => cells.Average(i => month[i]));
        }
        Assert.InRange(Belt(normals.Air,0,10),23,29);
        Assert.InRange(Belt(normals.Air,30,50),9,19);
        Assert.InRange(Belt(normals.Air,70,90),-36,-15);
        double year = 365.25*24;
        Assert.InRange(Belt(normals.Rain,0,10)*year,1500,2600);
        Assert.InRange(Belt(normals.Rain,30,50)*year,600,1200);
        Assert.InRange(Belt(normals.Rain,70,90)*year,10,300);
        Assert.InRange(Belt(normals.Rain,0,91)*year,800,1300);
        // Trade winds blow from the east, storms of the sixties from the west.
        Assert.True(Belt(normals.East,10,30)<0 || Belt(normals.East,10,30)<Belt(normals.East,50,70));
        Assert.True(Belt(normals.East,50,70)>0);
    }

    [Fact]
    public void WaterBalanceHoldsEverywhere()
    {
        var planet = new Geography(2,Home,3000,new PlanetClimate(),true);
        var frame = new PlanetFluid(planet).Initial(0);
        for (int lat=-90;lat<=90;lat+=5)
        {
            var p = Dir.FromLatLon(lat,15);
            var sample = planet.At(p);
            Assert.InRange(sample.RunoffMm,0,sample.AnnualRainMm);
            var weather = planet.WeatherAt(p,frame,0);
            Assert.InRange(weather.Celsius,-90,60);
            Assert.InRange(weather.PressureHpa,400,1080);
        }
    }

    [Fact]
    public void MapHoldsTheRainOfThePlanet()
    {
        var land = new Geography(2,Home,3000,new PlanetClimate(),true);
        var normals = land.Normals;
        double map = 0, planet = 0;
        for (int i = 0; i < PlanetFluid.Grid.CellCount; i++)
        {
            var (face,x,y) = PlanetFluid.Grid.Decompose(i);
            for (int a = 0; a < 5; a++) for (int b = 0; b < 5; b++) map += land.Raw(PlanetFluid.Grid.Point(face,x+(a+.5)/5,y+(b+.5)/5)).AnnualRainMm/25;
            planet += normals.AnnualRain(i);
        }
        Assert.InRange(map/planet,.95,1.05);
    }

    // On these worlds the old rule put the farm or the steel mill into the sea.
    [Theory]
    [InlineData(63353)]
    [InlineData(55434)]
    public void StartingEnterprisesStandOnDryLand(int seed)
    {
        var world = ColonyWorld.Create(ColonyWorlds.Config,(ulong)seed);
        Assert.All(world.State.Enterprises, e => Assert.False(world.Terrain.At(e.Position,world.State.Environment!).Water,e.Type));
        Assert.All(world.State.Enterprises, e => Assert.InRange(world.DistanceKm(e.Position,world.Capital.Position),0,110));
    }

    [Fact]
    public void SavesOfVersionElevenGetTheSettledClimate()
    {
        var world = ColonyWorlds.New();
        world.AdvanceHours(48);
        var node = JsonNode.Parse(world.ExportJson())!.AsObject();
        node["SchemaVersion"] = 11;
        foreach (var gone in new[] { "AbsorbedWm2", "EmittedWm2" }) Assert.True(node["Environment"]!.AsObject().Remove(gone), gone);
        foreach (var column in node["Environment"]!["Columns"]!.AsArray())
        {
            foreach (var gone in new[] { "Ground", "Soil", "Snow", "Aquifer", "Ice" }) Assert.True(column!.AsObject().Remove(gone), gone);
            column!["Air"] = -40;column["DeepEast"] = .1;column["DeepNorth"] = .2;
        }
        var restored = ColonyWorld.Restore(world.Config, node.Deserialize<ColonyState>(ColonyWorld.SaveOptions())!);
        Assert.Equal(ColonyState.CurrentSchemaVersion, restored.State.SchemaVersion);
        Assert.InRange(restored.State.Environment!.Columns.Average(c => c.Air), 5, 25);
        Assert.Equal(world.Capital.Population, restored.Capital.Population);
        Assert.DoesNotContain("DeepEast", restored.ExportJson());
        restored.AdvanceHours(48);
        Assert.Equal(world.Hour + 48, restored.Hour);
    }
}
