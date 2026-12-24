using System;
using System.Linq;
using System.Text.Json.Serialization;
using static Ultfront.Simulation.Colony.ColumnPhysics;

namespace Ultfront.Simulation.Colony;

// Temperatures in Celsius, mixing ratio kg/kg, velocities m/s, rate mm/hour.
// Immutable frames allow the game thread to draw while simulation advances.
/// <param name="Air">Near-surface air at sea level.</param>
/// <param name="East">Wind at 750 hPa.</param>
/// <param name="Upper">Air at 500 hPa.</param>
/// <param name="Runoff">River feed relative to the normal of the same month.</param>
public readonly record struct FluidColumn(double Air,double Upper,double Vapor,double East,double North,
    double Sea,double Thermocline,double Abyss,double CurrentE,double CurrentN,double Rain,double Runoff)
{
    public double PressurePa { get; init; }
    public double Salt { get; init; } = 35;
    public double UpperEast { get; init; }
    public double UpperNorth { get; init; }
    /// <summary>Wind at the ground: the wind of both levels carried on downwards.</summary>
    [JsonIgnore] public double NearEast=>1.5*East-.5*UpperEast;
    [JsonIgnore] public double NearNorth=>1.5*North-.5*UpperNorth;
    public double CloudKgM2 { get; init; }
    /// <summary>Land surface temperature.</summary>
    public double Ground { get; init; }
    /// <summary>Soil water, snow and groundwater of the land part, mm.</summary>
    public double Soil { get; init; }
    public double Snow { get; init; }
    public double Aquifer { get; init; }
    /// <summary>Sea ice thickness, m.</summary>
    public double Ice { get; init; }
    // Read from saves up to version 11 and dropped.
    public double DeepEast { init { } }
    public double DeepNorth { init { } }
}
public sealed record FluidFrame(long Hour,FluidColumn[] Columns,double[] LakeVolumes,double[] Spills)
{
    public double[] SpillAdjustments { get; init; }=[];
    /// <summary>Planet mean sunlight kept and heat sent to space during the last step, W/m².</summary>
    public double AbsorbedWm2 { get; init; }
    public double EmittedWm2 { get; init; }
}

/// <summary>
/// Atmosphere, ocean mixed layer and land surface of the planet in 216 columns, six hours a step.
/// Energy and water move only through paired fluxes: what leaves one column, layer or surface enters another,
/// and the planet as a whole exchanges heat with space alone.
/// </summary>
public sealed partial class PlanetFluid
{
    public static readonly PlanetGrid Grid=new(6);
    public const double StepSeconds=21600;
    private const double SurfaceLayer=50,ThermoclineLayer=300,AbyssLayer=2000,SeaDensity=1025,SeaHeat=1025*3990.0;
    private const double Freezing=-1.8,IceMelt=917*Fusion,FieldCapacity=150;
    // Layer means against the level temperatures under the standard profile, and their height in kelvin of dry static energy.
    private const double LowerMean=-16+Kelvin,UpperMean=-25+Kelvin,LowerLift=23,UpperLift=99.9;
    private readonly Geography land;
    private readonly PlanetClimate climate;
    private readonly int n;
    private readonly int[][] neighbors;
    private readonly double[][] gradientE,gradientN;
    private readonly double[] area,coriolis,beta,cosine,eddies;
    private readonly double[] share,height; // land share of a column and mean height of that land
    private readonly Face[] faces;
    private readonly double cloud,metres,mixing;
    private readonly record struct Face(int A,int B,double EastA,double NorthA,double EastB,double NorthB,double Length,double Distance,double Sea,int Start,int End);
    private readonly int[][] corners; // cells around every corner of the grid
    private readonly double[] cornerPotential;

    public PlanetFluid(Geography land)
    {
        this.land=land;climate=land.Climate;n=Grid.CellCount;
        metres=1000*land.RadiusKm;
        // Mixing by storms grows as beta to the power -4/5 (Barry, Craig and Thuburn 2002), so with the radius to 4/5.
        mixing=1.16e6*Math.Pow(land.RadiusKm/6371,.8);
        neighbors=Grid.Centers.Select(p=>Grid.Neighbors(Grid.CellOf(p))).ToArray();
        area=new double[n];coriolis=new double[n];beta=new double[n];cosine=new double[n];eddies=new double[n];share=new double[n];height=new double[n];
        gradientE=new double[n][];gradientN=new double[n][];
        var found=new System.Collections.Generic.List<Face>();
        (double E,double N) Toward(int i,int j)
        {
            var p=Grid.Centers[i];var q=Grid.Centers[j];
            var east=new Dir(p.Z,0,-p.X).Normalized();var north=p.Cross(east);
            double x=q.Dot(east),y=q.Dot(north),size=Math.Sqrt(x*x+y*y);
            return(x/size,y/size);
        }
        for(int i=0;i<n;i++)
        {
            var p=Grid.Centers[i];var corners=Grid.Corners(i);
            double Triangle(Dir a,Dir b,Dir c)=>2*Math.Atan2(Math.Abs(a.Dot(b.Cross(c))),1+a.Dot(b)+b.Dot(c)+c.Dot(a));
            area[i]=(Triangle(corners[0],corners[1],corners[2])+Triangle(corners[0],corners[2],corners[3]))*metres*metres;
            cosine[i]=Math.Sqrt(1-p.Y*p.Y);coriolis[i]=2*Math.Tau*p.Y/86400;beta[i]=2*Math.Tau*cosine[i]/86400/metres;
            const int samples=8;
            int dry=0;double sum=0;var (face,x,y)=Grid.Decompose(i);
            for(int a=0;a<samples;a++) for(int b=0;b<samples;b++)
            {
                int h=land.Ground(Grid.Point(face,x+(a+.5)/samples,y+(b+.5)/samples));
                if(h>0) { dry++;sum+=h; }
            }
            share[i]=dry/(double)(samples*samples);height[i]=dry>0?sum/dry:0;
        }
        var corner=new System.Collections.Generic.Dictionary<(long,long,long),int>();var around=new System.Collections.Generic.List<System.Collections.Generic.List<int>>();
        int Corner(Dir at,int cell)
        {
            var key=((long)Math.Round(at.X*1e6),(long)Math.Round(at.Y*1e6),(long)Math.Round(at.Z*1e6));
            if(!corner.TryGetValue(key,out int id)) { corner[key]=id=around.Count;around.Add([]); }
            if(!around[id].Contains(cell)) around[id].Add(cell);
            return id;
        }
        for(int i=0;i<n;i++)
        {
            var ends=Grid.Corners(i);var ids=ends.Select(q=>Corner(q,i)).ToArray();
            double xx=0,xy=0,yy=0;var toward=new (double E,double N,double D)[4];
            for(int k=0;k<4;k++)
            {
                int j=neighbors[i][k];var (e,north)=Toward(i,j);double distance=Grid.Centers[i].AngleTo(Grid.Centers[j])*metres;
                toward[k]=(e*distance,north*distance,distance);
                xx+=e*e;xy+=e*north;yy+=north*north;
                if(j<i) continue;
                var back=Toward(j,i);int start=k,end=(k+1)%4;
                // The end lies to the right of the way from one cell to the other.
                var right=Grid.Centers[j].Cross(Grid.Centers[i]);
                if(ends[end].Dot(right)<ends[start].Dot(right)) (start,end)=(end,start);
                found.Add(new(i,j,e,north,-back.E,-back.N,ends[start].AngleTo(ends[end])*metres,distance,
                    Math.Min(1-share[i],1-share[j]),ids[start],ids[end]));
            }
            // Least squares gradient from the four neighbours.
            double det=xx*yy-xy*xy;
            gradientE[i]=toward.Select(t=>(yy*t.E-xy*t.N)/(det*t.D*t.D)).ToArray();
            gradientN[i]=toward.Select(t=>(xx*t.N-xy*t.E)/(det*t.D*t.D)).ToArray();
        }
        faces=found.ToArray();corners=around.Select(c=>c.ToArray()).ToArray();cornerPotential=new double[corners.Length];
        // Clouds reflect a slanting beam more: R = c/(c+mu) (Coakley and Chylek 1975), c chosen to give the configured planet mean.
        double low=1e-4,high=5;
        for(int k=0;k<60;k++)
        {
            double c=(low+high)/2,mean=2*c*(1-c*Math.Log((1+c)/c));
            if(mean<climate.CloudReflection) low=c;else high=c;
        }
        cloud=(low+high)/2;
        PrepareWaves();
    }

    /// <summary>Working arrays of one planet state. The step writes in place.</summary>
    internal sealed class Fields(int n)
    {
        public readonly double[] Air=new double[n],Upper=new double[n],Water=new double[n],Cloud=new double[n],Pressure=new double[n],
            East=new double[n],North=new double[n],UpperEast=new double[n],UpperNorth=new double[n],
            Sea=new double[n],Mid=new double[n],Deep=new double[n],Salt=new double[n],Ice=new double[n],
            CurrentE=new double[n],CurrentN=new double[n],
            Ground=new double[n],Soil=new double[n],Snow=new double[n],Aquifer=new double[n],
            Rain=new double[n],Release=new double[n],Evaporation=new double[n],Runoff=new double[n];
        public double Absorbed,Emitted;
    }

    internal Fields Seedling()
    {
        var s=new Fields(n);
        for(int i=0;i<n;i++)
        {
            double y=Grid.Centers[i].Y,t=14-14*(3*y*y-1);
            s.Air[i]=t;s.Upper[i]=t-AdiabaticDrop(t);s.Water[i]=.75*VaporMass*Saturated(t,climate.PressurePa);
            s.Pressure[i]=climate.PressurePa;s.Sea[i]=Math.Max(Freezing,t);s.Mid[i]=Math.Max(0,t*.6);s.Deep[i]=2;s.Salt[i]=35;
            s.Ground[i]=t-Lapse(climate.Gravity)*height[i];s.Soil[i]=80;
        }
        return s;
    }

    internal Fields Load(FluidFrame frame)
    {
        var s=new Fields(n);
        for(int i=0;i<n;i++)
        {
            var c=frame.Columns[i];
            s.Air[i]=c.Air;s.Upper[i]=c.Upper;s.Water[i]=c.Vapor*VaporMass;s.Cloud[i]=c.CloudKgM2;s.Pressure[i]=c.PressurePa;
            s.East[i]=c.East;s.North[i]=c.North;s.UpperEast[i]=c.UpperEast;s.UpperNorth[i]=c.UpperNorth;
            s.Sea[i]=c.Sea;s.Mid[i]=c.Thermocline;s.Deep[i]=c.Abyss;s.Salt[i]=c.Salt;s.Ice[i]=c.Ice;
            s.CurrentE[i]=c.CurrentE;s.CurrentN[i]=c.CurrentN;
            s.Ground[i]=c.Ground;s.Soil[i]=c.Soil;s.Snow[i]=c.Snow;s.Aquifer[i]=c.Aquifer;
        }
        return s;
    }

    private FluidColumn Column(Fields s,int i,double feed)=>new(s.Air[i],s.Upper[i],s.Water[i]/VaporMass,s.East[i],s.North[i],
        s.Sea[i],s.Mid[i],s.Deep[i],s.CurrentE[i],s.CurrentN[i],s.Rain[i],feed)
        { PressurePa=s.Pressure[i],Salt=s.Salt[i],UpperEast=s.UpperEast[i],UpperNorth=s.UpperNorth[i],CloudKgM2=s.Cloud[i],
            Ground=s.Ground[i],Soil=s.Soil[i],Snow=s.Snow[i],Aquifer=s.Aquifer[i],Ice=s.Ice[i] };

    /// <summary>Heat of the planet above an arbitrary zero, J. Vapour, snow and ice count with their latent heat.</summary>
    internal double Heat(Fields s)
    {
        double sum=0;
        for(int i=0;i<n;i++)
        {
            double air=s.Pressure[i]/(2*climate.Gravity)*AirHeat*(s.Air[i]+LowerMean+s.Upper[i]+UpperMean)+Vaporization*s.Water[i];
            double sea=SeaHeat*(SurfaceLayer*s.Sea[i]+thermocline*s.Mid[i]+abyss*s.Deep[i])-IceMelt*s.Ice[i];
            sum+=area[i]*(air+(1-share[i])*sea+share[i]*(GroundHeat*s.Ground[i]-Fusion*s.Snow[i]));
        }
        return sum;
    }
    /// <summary>Water outside the sea, kg.</summary>
    internal double Water(Fields s)
    {
        double sum=0;
        for(int i=0;i<n;i++) sum+=area[i]*(s.Water[i]+s.Cloud[i]+share[i]*(s.Soil[i]+s.Snow[i]+s.Aquifer[i]));
        return sum;
    }
    /// <summary>Net water the sea and rivers took from the air during the last step, kg.</summary>
    internal double SeaGain { get; private set; }
    internal double PlanetArea=>area.Sum();
    internal double Mean(double[] field)
    {
        double sum=0,total=0;
        for(int i=0;i<n;i++) { sum+=area[i]*field[i];total+=area[i]; }
        return sum/total;
    }
    internal static double Liquid(double celsius)=>Math.Max(Freezing,celsius);
    internal double[] LandHeight=>height;
    private const double AirAbsorption=.2;

    /// <summary>First frame of a world at the given hour: the settled climate of that season, with lakes full.</summary>
    public FluidFrame Initial(long hour)
    {
        var normals=land.Normals;
        var state=normals.Start.Columns;
        var lakes=land.Waterways.Reservoirs;
        var frame=new FluidFrame(0,state,lakes.Select(l=>l.Capacity).ToArray(),new double[lakes.Length]);
        long season=hour%(long)(climate.YearDays*24);
        for(long h=6;h<=season;h+=6) frame=Step(frame,h);
        return frame with { Hour=hour };
    }

    public FluidFrame Step(FluidFrame old,long hour)
    {
        var s=Load(old);
        Advance(s,hour);
        var normals=land.Normals;
        var next=new FluidColumn[n];
        for(int i=0;i<n;i++) next[i]=Column(s,i,s.Release[i]/Math.Max(1e-3,normals.Release(i,hour)));
        return Lakes(old,hour,next) with { AbsorbedWm2=s.Absorbed,EmittedWm2=s.Emitted };
    }
    internal FluidFrame Snapshot(Fields s,long hour)
    {
        var columns=new FluidColumn[n];
        for(int i=0;i<n;i++) columns[i]=Column(s,i,1);
        return new(hour,columns,[],[]) { AbsorbedWm2=s.Absorbed,EmittedWm2=s.Emitted };
    }

    private FluidFrame Lakes(FluidFrame old,long hour,FluidColumn[] next)
    {
        var net=land.Waterways;
        var volumes=new double[net.Reservoirs.Length]; var spills=new double[volumes.Length];
        var incomingDelta=new double[volumes.Length];
        var adjustments=new double[volumes.Length];
        foreach(int l in net.ReservoirOrder)
        {
            var lake=net.Reservoirs[l]; var air=next[lake.Column];
            double inflow=Math.Max(0,net.At(lake.Outlet,hour).Flow*air.Runoff+incomingDelta[l]);
            double evaporation=Math.Max(0,Saturated(air.Air,climate.PressurePa)-air.Vapor)*Drag(air.East,air.North,.0013);
            double surface=net.Stage(l,old.LakeVolumes[l]).Area;
            double available=Math.Max(0,old.LakeVolumes[l]+StepSeconds*inflow+surface*(air.Rain*6-evaporation*StepSeconds)/1000);
            double head=Math.Max(0,net.Stage(l,available).Level-net.Level[lake.Outlet]+.6);
            double spill=1.7*Math.Max(1,net.At(lake.Outlet,hour).Width)*Math.Pow(head,1.5);
            spills[l]=Math.Min(available/StepSeconds,spill);
            volumes[l]=available-spills[l]*StepSeconds;
            adjustments[l]=spills[l]-inflow;
            int receiver=net.ReceivingLake[l];
            if(receiver>=0) incomingDelta[receiver]+=incomingDelta[l]+adjustments[l];
        }
        return new(hour,next,volumes,spills) { SpillAdjustments=adjustments };
    }
}
