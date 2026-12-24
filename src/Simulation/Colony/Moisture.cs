using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Ultfront.Simulation.Colony.ColumnPhysics;

namespace Ultfront.Simulation.Colony;

// Climate of a place from the 216 columns of the planet model. Cartesian interpolation avoids longitude seams and polar singularities.
public sealed partial class Geography
{
    private const int Scale=16;
    private static readonly double Width=2*Math.Pow(Math.PI/4/PlanetFluid.Grid.Size*1.15,2);
    private ClimateNormals? normals;
    private LocalClimate? local;
    private static readonly ConcurrentDictionary<(ulong,Dir,double,PlanetClimate,bool),LocalClimate> Maps=new();
    private (ulong,Dir,double,PlanetClimate,bool) Key=>(Seed,home,radius,Climate,natural);
    public ClimateNormals Normals=>normals??=ClimateNormals.Of(this,Key);
    private sealed record AirNode(double Height,double[] Celsius,double Mean,double[] East,double[] North,double[] Evaporation);
    private sealed class LocalClimate(Geography land)
    {
        public readonly ConcurrentDictionary<(int,int,int),AirNode> Air=new();
        public readonly Lazy<Dictionary<(int,int,int),double>> Rain=new(land.RainMap,LazyThreadSafetyMode.ExecutionAndPublication);
    }
    private LocalClimate Local
    {
        get
        {
            if(local!=null) return local;
            if(Maps.Count>8) Maps.Clear();
            return local=Maps.GetOrAdd(Key,_=>new(this));
        }
    }

    /// <summary>Weights of the columns around a place, summing to one.</summary>
    private static double Around(Dir p,Func<int,double> value)
    {
        double sum=0,total=0;var centers=PlanetFluid.Grid.Centers;
        for(int i=0;i<centers.Length;i++)
        {
            double dot=p.Dot(centers[i]);
            if(dot<.7) continue;
            double w=Math.Exp(-(2-2*dot)/Width);
            sum+=w*value(i);total+=w;
        }
        return sum/total;
    }

    private AirNode NodeAt((int,int,int) key)=>Local.Air.GetOrAdd(key,k=>
    {
        var p=new Dir(k.Item1,k.Item2,k.Item3).Normalized();var n=Normals;
        double[] Months(double[][] table)=>table.Select(month=>Around(p,i=>month[i])).ToArray();
        var celsius=Months(n.Air);
        // Air passes over the general rise of the land, not over every single peak.
        double height=Math.Max(0,Elevation(p));
        for(int i=0;i<6;i++) height+=Math.Max(0,Elevation(p.Offset(i*Math.PI/3,.4/Scale)));
        return new(height/7,celsius,celsius.Average(),Months(n.East),Months(n.North),Months(n.Evaporation));
    });

    /// <summary>The eight nodes around a place and their weights.</summary>
    private static void Corners(Dir p,Span<((int,int,int) Node,double Weight)> corners)
    {
        double x=p.X*Scale,y=p.Y*Scale,z=p.Z*Scale;
        int i=(int)Math.Floor(x),j=(int)Math.Floor(y),k=(int)Math.Floor(z);
        double u=Smooth(x-i),v=Smooth(y-j),w=Smooth(z-k);
        for(int n=0;n<8;n++)
        {
            int a=n>>2,b=n>>1&1,c=n&1;
            corners[n]=((i+a,j+b,k+c),(a==0?1-u:u)*(b==0?1-v:v)*(c==0?1-w:w));
        }
    }

    private static double Blend(Dir p,Func<(int,int,int),double> node)
    {
        Span<((int,int,int) Node,double Weight)> corners=stackalloc ((int,int,int),double)[8];
        Corners(p,corners);double sum=0;
        foreach(var (at,weight) in corners) if(weight>0) sum+=weight*node(at);
        return sum;
    }

    private double MeanTemperature(Dir p,int h)=>Blend(p,k=>NodeAt(k).Mean)-Math.Max(0,h)*Lapse(Climate.Gravity);
    /// <summary>Monthly temperatures of a place with the given annual mean.</summary>
    internal void Seasons(Dir p,double mean,Span<double> months)
    {
        for(int m=0;m<12;m++) { int month=m;months[m]=mean+Blend(p,k=>{ var node=NodeAt(k);return node.Celsius[month]-node.Mean; }); }
    }

    private double AnnualPrecipitation(Dir p)=>Blend(p,key=>Local.Rain.Value[key]);

    // Yearly rain at every node. Air paths say where inside a column it falls; the amount is the rain of the planet model,
    // so the map holds the water that left the oceans, lakes and soils.
    private Dictionary<(int,int,int),double> RainMap()
    {
        const int side=8,samples=side*side;
        var n=Normals;var grid=PlanetFluid.Grid;var index=new Dictionary<(int,int,int),int>();
        for(int i=-Scale-1;i<=Scale;i++) for(int j=-Scale-1;j<=Scale;j++) for(int k=-Scale-1;k<=Scale;k++)
        {
            // A cube of the lattice is used when the unit sphere crosses it.
            static (int Near,int Far) Span(int a)=>a>=0 ? (a*a,(a+1)*(a+1)) : ((a+1)*(a+1),a*a);
            var (x,y,z)=(Span(i),Span(j),Span(k));
            if(x.Near+y.Near+z.Near>Scale*Scale||x.Far+y.Far+z.Far<Scale*Scale) continue;
            for(int c=0;c<8;c++) index.TryAdd((i+(c>>2),j+(c>>1&1),k+(c&1)),index.Count);
        }
        var nodes=index.Keys.ToArray();var rain=new double[nodes.Length];
        Parallel.For(0,nodes.Length,i=>rain[i]=Trace(new Dir(nodes[i].Item1,nodes[i].Item2,nodes[i].Item3).Normalized()));

        var spots=new (int Node,double Weight)[grid.CellCount*samples*8];
        Span<((int,int,int) Node,double Weight)> corners=stackalloc ((int,int,int),double)[8];
        for(int i=0;i<grid.CellCount*samples;i++)
        {
            var (face,x,y)=grid.Decompose(i/samples);int spot=i%samples;
            Corners(grid.Point(face,x+(spot%side+.5)/side,y+(spot/side+.5)/side),corners);
            for(int c=0;c<8;c++) spots[i*8+c]=(index[corners[c].Node],corners[c].Weight/samples);
        }
        var change=new double[nodes.Length];var touched=new double[nodes.Length];
        for(int pass=0;pass<20;pass++)
        {
            Array.Clear(change);Array.Clear(touched);
            for(int i=0;i<grid.CellCount;i++)
            {
                var column=spots.AsSpan(i*samples*8,samples*8);double sum=0;
                foreach(var (node,weight) in column) sum+=weight*rain[node];
                double ratio=n.AnnualRain(i)/Math.Max(1e-6,sum);
                foreach(var (node,weight) in column) { change[node]+=weight*ratio;touched[node]+=weight; }
            }
            for(int i=0;i<rain.Length;i++) if(touched[i]>0) rain[i]*=change[i]/touched[i];
        }
        return index.ToDictionary(x=>x.Key,x=>rain[x.Value]);
    }

    // Rain of a place, mm a year: air is followed upstream for six days through the monthly winds, evaporation and heights,
    // which puts rain on windward slopes and coasts and leaves dry land behind mountains.
    private double Trace(Dir target)
    {
        const int count=24;
        Span<double> capacity=stackalloc double[count];
        Span<double> supply=stackalloc double[count];
        double rain=0,lapse=Lapse(Climate.Gravity);
        for(int season=0;season<4;season++)
        {
            var p=target;int m=season*3;
            for(int i=0;i<count;i++)
            {
                double h=Blend(p,k=>NodeAt(k).Height);
                var node=NodeAt(((int)Math.Round(p.X*Scale),(int)Math.Round(p.Y*Scale),(int)Math.Round(p.Z*Scale)));
                capacity[i]=.85*VaporMass*Saturated(node.Celsius[m]-lapse*h,Climate.PressurePa)*Math.Exp(-h/VaporScale);
                supply[i]=node.Evaporation[m]*6;
                double e=node.East[m],n=node.North[m];
                p=p.Offset(Math.Atan2(-e,-n),Math.Sqrt(e*e+n*n)*21.6/radius);
            }
            double vapor=capacity[^1]*.8;
            for(int i=count-1;i>=0;i--)
            {
                vapor+=supply[i];
                double excess=Math.Max(0,vapor-capacity[i]);
                vapor-=excess;
                // Vapour stays in the air for about nine days (van der Ent and Tuinenburg 2017).
                double fallout=vapor*(1-Math.Exp(-.25/9));
                vapor-=fallout;
                if(i==0) rain+=excess+fallout;
            }
        }
        return rain*Climate.YearDays;
    }

    // Heat available for evaporation as a yearly water depth (Turc 1954).
    private double PotentialEvaporation(double t)=>Math.Max(50,300+25*t+.05*t*t*t)*Climate.YearDays/365.25;
    // Long-term river feed: rain less actual evaporation (Turc 1954).
    private static double LongRunoff(double rain,double potential)
    {
        double ratio=rain/potential;
        return ratio*ratio<.1 ? 0 : rain-rain/Math.Sqrt(.9+ratio*ratio);
    }

    /// <summary>Weather of a place inside the given state of the planet.</summary>
    public Weather WeatherAt(Dir p,FluidFrame frame,long hour)
    {
        var s=At(p,frame);var n=Normals;
        double height=Math.Max(0,s.Elevation),lapse=Lapse(Climate.Gravity);
        double air=Around(p,i=>frame.Columns[i].Air)-lapse*height;
        // Two metres above the ground the air stands halfway between the surface and the free air.
        double skin=s.Water ? Around(p,i=>frame.Columns[i].Sea-frame.Columns[i].Air)
            : Around(p,i=>frame.Columns[i].Ground+lapse*n.LandHeight[i]-frame.Columns[i].Air);
        double celsius=air+.5*skin;
        double pressure=Around(p,i=>frame.Columns[i].PressurePa)*
            Math.Exp(-Climate.Gravity*height/(DryGas*(air+Kelvin+lapse*height/2)));
        double usual=Around(p,i=>n.AnnualRain(i)),rain=Around(p,i=>frame.Columns[i].Rain);
        double east=Around(p,i=>frame.Columns[i].NearEast),north=Around(p,i=>frame.Columns[i].NearNorth);
        return new(celsius,pressure/100,Incoming(p,hour),rain*s.AnnualRainMm/Math.Max(1,usual),Math.Sqrt(east*east+north*north));
    }
}
