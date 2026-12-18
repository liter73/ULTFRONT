using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class FluidTests
{
    [Fact]
    public void NaturalWorldCarriesWeatherAndWaterAcrossSave()
    {
        var config=ColonyWorlds.Config;
        var world=ColonyWorld.Create(config);
        var original=world.State.Environment!;
        Assert.True(world.State.NaturalLandscape);
        Assert.True(world.Terrain.At(world.Capital.Position).Arable);
        world.AdvanceHours(48);
        var wet=world.State.Environment!;
        var water=world.Terrain.Waterways;
        for(int i=0;i<water.Reservoirs.Length;i++)
        {
            var lake=water.Reservoirs[i];
            var full=water.Stage(i,lake.Capacity);
            var half=water.Stage(i,lake.Capacity/2);
            Assert.Equal(water.Level[lake.Outlet],full.Level,5);
            Assert.InRange(half.Area,0,full.Area);
            Assert.True(half.Level<full.Level);
        }
        Assert.NotEqual(original.LakeVolumes,wet.LakeVolumes);
        Assert.Contains(wet.Columns,c=>Math.Abs(c.UpperEast)>0);
        Assert.Contains(wet.Columns,c=>Math.Abs(c.CurrentE)>0);
        Assert.All(wet.LakeVolumes,v=>Assert.True(double.IsFinite(v) && v>=0));
        Assert.All(wet.Columns,c=>Assert.True(double.IsFinite(c.Air+c.Sea+c.Rain+c.Salt+c.Vapor)));
        var saved=System.Text.Json.JsonSerializer.Deserialize<ColonyState>(world.ExportJson(),ColonyWorld.SaveOptions())!;
        var loaded=ColonyWorld.Restore(config,saved);
        world.AdvanceHours(6);loaded.AdvanceHours(6);
        Assert.Equal(world.StateHash(),loaded.StateHash());
    }
}
