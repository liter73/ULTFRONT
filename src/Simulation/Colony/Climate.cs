using System;

namespace Ultfront.Simulation.Colony;

public sealed record PlanetClimate(double SolarFlux=1361, double TiltDeg=23.44, double YearDays=365.25,
    double Albedo=.3, double Gravity=9.81, double PressurePa=101325, double SeaLevelM=0, double Emissivity=.61)
{
    internal bool Valid => SolarFlux is >=800 and <=2000 && TiltDeg is >=0 and <=90 && YearDays is >=1 and <=10000
        && Albedo is >=0 and <=.65 && Gravity is >=1 and <=30 && PressurePa is >=10000 and <=300000
        && SeaLevelM is >=-2000 and <=2000 && Emissivity is >=.4 and <=1;
}

public readonly record struct Weather(double Celsius, double PressureHpa, double SolarWm2, double RainMmHour);

public sealed partial class Geography
{
    public PlanetClimate Climate { get; } = parameters ?? new();
    internal double Incoming(Dir p,long hour)
    {
        double phase=Math.Tau*hour/(24*Climate.YearDays);
        double declination=Math.Sin(Climate.TiltDeg*Math.PI/180)*Math.Sin(phase);
        double cosine=p.Y*declination+Math.Sqrt(Math.Max(0,(1-p.Y*p.Y)*(1-declination*declination)))*
            Math.Cos(Math.Tau*(hour%24)/24+p.LongitudeDeg*Math.PI/180-Math.PI);
        return Climate.SolarFlux*Math.Max(0,cosine);
    }
    internal double Radiative(double solar)=>Equilibrium(solar)-273.15;
    public double RadiusKm => radius;
    private readonly double[] annual = AnnualFlux(parameters ?? new());

    // Circular orbit. Integral of positive solar zenith cosine over one rotation.
    private static double Daily(PlanetClimate c, double y, double phase)
    {
        double d=Math.Sin(c.TiltDeg*Math.PI/180)*Math.Sin(phase);
        double a=y*d, b=Math.Sqrt(Math.Max(0,(1-y*y)*(1-d*d)));
        if (b<1e-10) return c.SolarFlux*Math.Max(0,a);
        double sunset=Math.Acos(Math.Clamp(-a/b,-1,1));
        return c.SolarFlux*(a*sunset+b*Math.Sin(sunset))/Math.PI;
    }

    private static double[] AnnualFlux(PlanetClimate c)
    {
        var table=new double[1025];
        for(int i=0;i<table.Length;i++)
            for(int j=0;j<48;j++) table[i]+=Daily(c,i/1024.0,j*Math.Tau/48)/48;
        return table;
    }

    private double Flux(double y)
    {
        double x=Math.Min(1024,Math.Abs(y)*1024);
        int i=Math.Min(1023,(int)x);
        return Mix(annual[i],annual[i+1],x-i);
    }

    // One-layer radiative equilibrium with partial global heat redistribution.
    private double Equilibrium(double flux) =>
        Math.Sqrt(Math.Sqrt(Mix(flux,Climate.SolarFlux/4,.34)*(1-Climate.Albedo)/(5.670374419e-8*Climate.Emissivity)));
    private double MeanTemperature(double y,int h) =>
        Equilibrium(Flux(y))-273.15-Math.Max(0,h)*Climate.Gravity/1004*.66;
    private static double Saturation(double t) => .6108*Math.Exp(17.27*t/(t+237.3));
    private double PotentialEvaporation(double t) =>
        1000*Climate.YearDays/365.25*Math.Sqrt(Saturation(t)/Saturation(15));

    public Weather WeatherAt(Dir p, long hour)
    {
        var s=At(p);
        double phase=Math.Tau*hour/(24*Climate.YearDays);
        double d=Math.Sin(Climate.TiltDeg*Math.PI/180)*Math.Sin(phase);
        double cosine=p.Y*d+Math.Sqrt(Math.Max(0,(1-p.Y*p.Y)*(1-d*d)))*
            Math.Cos(Math.Tau*(hour%24)/24+p.LongitudeDeg*Math.PI/180-Math.PI);
        double sun=Climate.SolarFlux*Math.Max(0,cosine);
        double daily=Daily(Climate,p.Y,phase);
        double heatCapacity=s.Water ? 4.18e7 : 2e6;
        double temp=s.Celsius+(Equilibrium(daily)-Equilibrium(Flux(p.Y)))*(s.Water?.15:.45)
            +(sun-daily)*(1-Climate.Albedo)*21600/heatCapacity;
        double pressure=Climate.PressurePa*Math.Exp(-Climate.Gravity*Math.Max(0,s.Elevation)/
            (287.05*Math.Max(120,temp+273.15+Math.Max(0,s.Elevation)*.00325)));
        // Advect a correlated moisture anomaly eastwards at 8 m/s.
        double angle=hour*28.8/radius;
        var air=new Dir(p.X*Math.Cos(angle)-p.Z*Math.Sin(angle),p.Y,p.Z*Math.Cos(angle)+p.X*Math.Sin(angle));
        double rain=s.AnnualRainMm/(24*Climate.YearDays)*Math.Max(0,Noise(air,radius/300,42))*6;
        var wind=Circulation(p,hour);
        double speed=Math.Sqrt(wind.East*wind.East+wind.North*wind.North);
        var upstream=p.Offset(Math.Atan2(-wind.East,-wind.North),speed*3.6/radius);
        double lift=Math.Max(0,s.Elevation-Math.Max(0,Elevation(upstream)));
        double condensed=Math.Max(0,Saturation(temp)-Saturation(temp-.0065*lift));
        return new(temp,(pressure+wind.AnomalyPa)/100,sun,rain+1000*condensed/(461.5*Math.Max(150,temp+273.15))*1000);
    }
}
