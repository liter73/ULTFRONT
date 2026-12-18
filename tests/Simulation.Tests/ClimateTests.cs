using Ultfront.Simulation.Colony;
using Xunit;

namespace Ultfront.Simulation.Tests;

public class ClimateTests
{
    [Fact]
    public void EquinoxAndWaterBalance()
    {
        Assert.Equal(3000, ColonyWorlds.Config.PlanetRadiusKm);
        Dir home = Dir.FromLatLon(0,0);
        foreach (ulong seed in new ulong[]{2, 927})
        {
            var planet = new Geography(seed,home,3000,new PlanetClimate(SolarFlux:1200,TiltDeg:0));
            Assert.Equal(1200,planet.WeatherAt(home,12).SolarWm2,6);
            Assert.Equal(0,planet.WeatherAt(home,0).SolarWm2);
            for (int lat=-90;lat<=90;lat+=5)
            {
                var p=Dir.FromLatLon(lat,15);
                var sample=planet.At(p);
                Assert.InRange(sample.RunoffMm,0,sample.AnnualRainMm);
                Assert.True(double.IsFinite(planet.WeatherAt(p,5000).Celsius));
            }
        }
    }

    [Fact]
    public void NorthernSummerHasPolarDay()
    {
        var north = Dir.FromLatLon(90,0);
        var planet = new Geography(1,north,3000,new PlanetClimate(YearDays:360));
        Assert.True(planet.WeatherAt(north,90*24).SolarWm2>0);
        Assert.Equal(0,planet.WeatherAt(north,270*24).SolarWm2);
    }
}
