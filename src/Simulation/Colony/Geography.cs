using System;

namespace Ultfront.Simulation.Colony;

public enum Biome { Ocean, Lake, Coast, Desert, Steppe, Meadow, Forest, Rainforest, Taiga, Tundra, Alpine, Ice }

public readonly record struct TerrainSample(Biome Zone, int Elevation, int Celsius, int Moisture)
{
    public double AnnualRainMm { get; init; }
    public double RunoffMm { get; init; }
    public bool Water => Zone is Biome.Ocean or Biome.Lake;
    public bool Arable => !Water && Zone is not (Biome.Ice or Biome.Alpine);
    public double Travel => Zone switch
    {
        Biome.Ocean or Biome.Lake => 4, // coastal shipping, including embarkation
        Biome.Alpine or Biome.Ice => 2.6,
        Biome.Rainforest or Biome.Taiga => 1.65,
        Biome.Forest or Biome.Tundra or Biome.Desert => 1.3,
        _ => 1
    };
}

/// Continuous 3D value noise on unit directions, so neither the poles nor cube edges have a seam.
public sealed partial class Geography(ulong seed, Dir home, double radius, PlanetClimate? parameters = null,bool natural=false)
{
    public bool Natural=>natural;
    public ulong Seed => seed;
    private static double Mix(double a, double b, double t) => a + (b - a) * t;
    private static double Smooth(double t) => t*t*t*(t*(6*t-15)+10);
    private double Noise(Dir p, double frequency, int channel)
    {
        double x = p.X*frequency, y = p.Y*frequency, z = p.Z*frequency;
        int i = (int)Math.Floor(x), j = (int)Math.Floor(y), k = (int)Math.Floor(z);
        double u = Smooth(x-i), v = Smooth(y-j), w = Smooth(z-k);
        double Value(int a, int b, int c)
        {
            unchecked
            {
                uint h = (uint)(seed ^ (seed >> 32)) ^ (uint)(channel*982451653);
                h ^= (uint)a*0x8da6b343u ^ (uint)b*0xd8163841u ^ (uint)c*0xcb1ab31fu;
                h = (h ^ (h>>16))*0x7feb352du;
                h = (h ^ (h>>15))*0x846ca68bu;
                return (h ^ (h>>16))/2147483648.0 - 1;
            }
        }
        double Row(int b,int c) => Mix(Value(i,b,c),Value(i+1,b,c),u);
        return Mix(Mix(Row(j,k),Row(j+1,k),v),Mix(Row(j,k+1),Row(j+1,k+1),v),w);
    }

    public int Ground(Dir p)=>Elevation(p);
    private int Elevation(Dir p)
    {
        double dist = Math.Sqrt(Math.Max(0,2-2*p.Dot(home)))*radius;
        double fine = Noise(p,82,6);
        var warped = new Dir(p.X+.07*Noise(p,4,21),p.Y+.07*Noise(p,4,22),p.Z+.07*Noise(p,4,23)).Normalized();
        double baseLand = Noise(warped,2.8,1) + .43*Noise(warped,7,2) + .19*Noise(p,17,3) + .09*Noise(p,38,4) + .035*fine;
        double ridge = Math.Pow(1-Math.Abs(Noise(p,11,5)),4) * Math.Max(0,Noise(p,5,8)+.22);
        double bed = baseLand*2750 + Uplift(warped) + Smooth(Math.Clamp(baseLand*5,0,1))*ridge*2400 - Climate.SeaLevelM;
        if(natural)
        {
            double rugged=1-Math.Exp(-Math.Abs(bed)/1200);
            double detail=Noise(p,128,62)*55+Noise(p,310,63)*22+Noise(p,750,64)*9;
            return (int)Math.Round(bed+detail*rugged);
        }
        double elevation = bed;
        // A guaranteed terrestrial corridor around the landing site supports the initial supply chain.
        double plain = 240 + 165*Noise(p,30,7) + 60*fine;
        double fade = Smooth(Math.Clamp((dist-105)/280,0,1));
        elevation = Mix(plain, Math.Max(plain,elevation), fade);
        double edge = Smooth(Math.Clamp((dist-310)/155,0,1));
        elevation = Mix(elevation, bed,edge);
        return (int)Math.Round(elevation);
    }

    internal TerrainSample Raw(Dir p)
    {
        int h=Elevation(p);
        int temp = (int)Math.Round(MeanTemperature(p,h));
        double rainMm = AnnualPrecipitation(p);
        double demand = PotentialEvaporation(temp);
        int rain = (int)Math.Clamp(100*rainMm/(rainMm+demand),0,100);
        Biome zone = h <= 0 ? Biome.Ocean : temp < -10 || h > 3700 ? Biome.Ice :
            h > 2200 ? Biome.Alpine : h < 70 ? Biome.Coast : temp < 0 ? Biome.Tundra :
            // Rain below a fifth of what the air could evaporate makes a desert, warm or cold; below two thirds a dry grassland (UNEP).
            rainMm < .2*demand ? Biome.Desert : temp < 8 ? Biome.Taiga : rain < 40 ? Biome.Steppe :
            rain < 58 ? Biome.Meadow : temp >= 18 && rainMm >= 2000 ? Biome.Rainforest : Biome.Forest;
        return new(zone, h, temp, rain) { AnnualRainMm=rainMm, RunoffMm=LongRunoff(rainMm,demand) };
    }

    public static Dir Between(Dir a, Dir b, double t)
    {
        double angle = a.AngleTo(b);
        if (angle < 1e-8) return a;
        Dir axis = a.Cross(b);
        if (axis.Length < 1e-9) axis = a.Cross(Math.Abs(a.Y) < .9 ? new(0,1,0) : new(1,0,0));
        Dir tangent = axis.Normalized().Cross(a);
        double x = Math.Cos(angle*t), y = Math.Sin(angle*t);
        return new(a.X*x+tangent.X*y,a.Y*x+tangent.Y*y,a.Z*x+tangent.Z*y);
    }

    public double TravelKm(Dir a, Dir b)
    {
        double km = a.AngleTo(b)*radius;
        int samples = Math.Clamp((int)Math.Ceiling(km/10),1,256);
        double weight = 0;
        for(int i=0;i<samples;i++) weight += At(Between(a,b,(i+.5)/samples)).Travel;
        return km*weight/samples;
    }
}
