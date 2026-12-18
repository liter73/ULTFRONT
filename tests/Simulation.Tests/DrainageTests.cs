using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class DrainageTests
{
    [Fact]
    public void CrossingUsesTheRenderedCenterline()
    {
        var water=ColonyWorlds.New().Terrain.Waterways;
        int i=Enumerable.Range(0,water.Next.Length).First(i=>water.Next[i]>=0 &&
            !water.Lake(i) && water.Mean[i]>=Drainage.MapThreshold);
        var mid=water.Reach(i,.5);
        var side=water.Reach(i,.49).Cross(water.Reach(i,.51)).Normalized();
        Dir End(double t)=>new Dir(mid.X+t*side.X,mid.Y+t*side.Y,mid.Z+t*side.Z).Normalized();
        var c=water.At(i,2000);
        Assert.Contains(c,water.Crossings(End(-.001),End(.001),2000));
        Assert.False(c.CanFord(0,0));
        Assert.True(c.CanFord(c.Depth,c.Speed));
    }

    [Fact]
    public void WaterReachesTheSeaAndChannelSectionsConserveDischarge()
    {
        var water=ColonyWorlds.New().Terrain.Waterways;
        Assert.Equal(water.InputFlow,water.OutletFlow,5);
        int channels=0;
        for(int i=0;i<water.Next.Length;i++)
        {
            int j=water.Next[i];
            if(j<0) continue;
            Assert.True(water.Level[j]<=water.Level[i]);
            Assert.True(water.Mean[j]>=water.Mean[i]);
            if(water.Mean[i]<Drainage.MapThreshold) continue;
            var c=water.At(i,2000);
            Assert.Equal(c.Flow,c.Width*c.Depth*c.Speed,6);
            channels++;
        }
        Assert.True(channels>0);
    }
}
