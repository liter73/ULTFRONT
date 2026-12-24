using System;

namespace Ultfront.Simulation.Colony;

/// <param name="CloudReflection">Share of sunlight that clouds and air return to space, planet mean. Earth 0.277.</param>
/// <param name="Greenhouse">Amount of well-mixed greenhouse gases relative to Earth. Water vapour comes from the model.</param>
public sealed record PlanetClimate(double SolarFlux=1361, double TiltDeg=23.44, double YearDays=365.25,
    double CloudReflection=.277, double Gravity=9.81, double PressurePa=101325, double SeaLevelM=0, double Greenhouse=1)
{
    internal bool Valid => SolarFlux is >=800 and <=2000 && TiltDeg is >=0 and <=90 && YearDays is >=1 and <=10000
        && CloudReflection is >=.05 and <=.65 && Gravity is >=1 and <=30 && PressurePa is >=10000 and <=300000
        && SeaLevelM is >=-2000 and <=2000 && Greenhouse is >=0 and <=10;
}

/// <param name="Celsius">Air at the height of the place.</param>
public readonly record struct Weather(double Celsius, double PressureHpa, double SolarWm2, double RainMmHour, double WindMs);

public sealed partial class Geography
{
    public PlanetClimate Climate { get; } = parameters ?? new();
    public double RadiusKm => radius;

    /// <summary>Direction to the star. Circular orbit, hour 0 is the northward equinox at midnight on the zero meridian.</summary>
    internal Dir SunAt(double hour)
    {
        double phase=Math.Tau*hour/(24*Climate.YearDays);
        double rise=Math.Sin(Climate.TiltDeg*Math.PI/180)*Math.Sin(phase),flat=Math.Sqrt(1-rise*rise);
        double turn=Math.Tau*(hour%24)/24-Math.PI;
        return new(-flat*Math.Sin(turn),rise,flat*Math.Cos(turn));
    }
    /// <summary>Sunlight on a horizontal plane above the air, W/m².</summary>
    internal double Incoming(Dir p,double hour)=>Climate.SolarFlux*Math.Max(0,p.Dot(SunAt(hour)));
}
