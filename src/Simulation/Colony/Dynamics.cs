using System;
using System.Collections.Concurrent;

namespace Ultfront.Simulation.Colony;

public sealed partial class Geography
{
    private static readonly ConcurrentDictionary<(ulong,Dir,double,PlanetClimate,bool),Lazy<Drainage>> Cache=new();
    private Drainage? network;
    public Drainage Waterways
    {
        get
        {
            if(network!=null) return network;
            if(Cache.Count>4) Cache.Clear();
            return network=Cache.GetOrAdd((Seed,home,radius,Climate,natural),_=>new Lazy<Drainage>(()=>new Drainage(this))).Value;
        }
    }

    // Sample Euler rotations backwards through eight 2 Myr intervals.
    private readonly (Dir Center,Dir Pole)[][] history=History(seed,radius);
    private static (Dir Center,Dir Pole)[][] History(ulong seed,double radius)
    {
        var epochs=new (Dir Center,Dir Pole)[8][];
        var original=Plates(seed);
        for(int k=0;k<epochs.Length;k++)
        {
            double angle=-60*k/radius;
            epochs[k]=Array.ConvertAll(original,plate=>{
                var (center,pole)=plate;
                double u=Math.Cos(angle),v=Math.Sin(angle),w=(1-u)*pole.Dot(center);
                var tangent=pole.Cross(center);
                return (new Dir(center.X*u+tangent.X*v+pole.X*w,center.Y*u+tangent.Y*v+pole.Y*w,center.Z*u+tangent.Z*v+pole.Z*w),pole);
            });
        }
        return epochs;
    }

    private readonly (Dir Center,Dir Pole)[] plates=Plates(seed);
    private static (Dir,Dir)[] Plates(ulong key)
    {
        var list=new (Dir,Dir)[16];
        double Unit()
        {
            key=unchecked(key*6364136223846793005UL+1442695040888963407UL);
            return (key>>11)/9007199254740992.0;
        }
        Dir RandomAxis()=>Dir.FromLatLon(Math.Asin(2*Unit()-1)*180/Math.PI,360*Unit());
        for(int i=0;i<list.Length;i++) list[i]=(RandomAxis(),RandomAxis());
        return list;
    }

    // Relative Euler plate motion normal to the nearest boundary, 30 mm/year over 2 Myr.
    private double Uplift(Dir p)
    {
        double best=-2,second=-2;
        int a=0,b=0;
        for(int i=0;i<plates.Length;i++)
        {
            double dot=p.Dot(plates[i].Center);
            if(dot>best) { second=best;b=a;best=dot;a=i; }
            else if(dot>second) { second=dot;b=i; }
        }
        var x=plates[a]; var y=plates[b];
        var n=new Dir(y.Center.X-x.Center.X,y.Center.Y-x.Center.Y,y.Center.Z-x.Center.Z);
        double length=n.Length;
        double distance=radius*(best-second)/length;
        double convergence=(x.Pole.Cross(p).Dot(n)-y.Pole.Cross(p).Dot(n))/length;
        double shortening=60*convergence;
        double uplift=35000*(1-2800.0/3300)*shortening/150*Math.Exp(-distance*distance/(2*75*75));
        if(!natural || distance>700) return uplift;
        // Old belts subside under erosion and isostatic relaxation.
        for(int k=1;k<history.Length;k++)
        {
            var past=history[k];
            Dir first=past[a].Center,secondCenter=past[b].Center;
            var boundary=new Dir(first.X-secondCenter.X,first.Y-secondCenter.Y,first.Z-secondCenter.Z);
            double separation=radius*boundary.Dot(p)/boundary.Length;
            uplift+=35000*(1-2800.0/3300)*shortening/150*Math.Exp(-k*.6-separation*separation/(2*75*75));
        }
        return uplift;
    }

    internal double Season(Dir p,double mean,int month) =>
        mean+.45*(Equilibrium(Daily(Climate,p.Y,Math.Tau*month/12))-Equilibrium(Flux(p.Y)));

    public (double East,double North,double CurrentEast,double CurrentNorth,double AnomalyPa) Circulation(Dir p,long hour)
    {
        // Rotating, frictional slab driven by a moving pressure field.
        double shift=hour*28.8/radius;
        double Pressure(Dir q)
        {
            var r=new Dir(q.X*Math.Cos(shift)-q.Z*Math.Sin(shift),q.Y,q.Z*Math.Cos(shift)+q.X*Math.Sin(shift));
            return Climate.PressurePa*.018*(Noise(r,radius/900,53)-Math.Cos(3*Math.PI*q.Y));
        }
        double delta=50/radius;
        double Gradient(double bearing)=>(Pressure(p.Offset(bearing,delta))-Pressure(p.Offset(bearing+Math.PI,delta)))/100000;
        double rho=Climate.PressurePa/(287.05*Math.Max(150,MeanTemperature(p.Y,0)+273.15));
        double f=2*Math.Tau*p.Y/86400;
        (double E,double N) Solve(double x,double y,double drag)=>
            ((drag*x+f*y)/(drag*drag+f*f),(drag*y-f*x)/(drag*drag+f*f));
        var wind=Solve(-Gradient(Math.PI/2)/rho,-Gradient(0)/rho,1.0/21600);
        double stress=.0013*rho*Math.Sqrt(wind.E*wind.E+wind.N*wind.N)/(1025*40);
        var ocean=Solve(stress*wind.E,stress*wind.N,1.0/86400);
        return (wind.E,wind.N,ocean.E,ocean.N,Pressure(p));
    }

    public Dir LandingSite(Dir preferred)
    {
        bool Usable(Dir p)
        {
            var s=At(p);
            if(!s.Arable || s.Elevation>1600) return false;
            for(int i=0;i<16;i++)
            foreach(double km in new[]{30.0,100,200,300})
            {
                var q=p.Offset(i*Math.Tau/16,km/radius);
                var terrain=At(q);
                if(!terrain.Arable || terrain.Elevation>1700) return false;
            }
            return true;
        }
        if(!natural) return preferred;
        if(Usable(preferred)) return preferred;
        var coarse=new PlanetGrid(24);
        foreach(var p in System.Linq.Enumerable.OrderByDescending(coarse.Centers,p=>p.Dot(preferred)))
            if(Usable(p)) return p;
        foreach(var p in coarse.Centers) if(At(p).Arable) return p;
        throw new InvalidOperationException("На планете нет суши для основания колонии.");
    }

    internal bool LandingPlain(Dir p)=>!natural && p.Dot(home)>Math.Cos(Math.Min(Math.PI,325/radius));

    public TerrainSample At(Dir p,FluidFrame frame)
    {
        var s=At(p);
        var net=Waterways; int i=net.Grid.CellOf(p);
        if(!net.Lake(i)) return s;
        var ground=Raw(p);
        double level=net.LakeLevel(i,frame);
        return ground.Elevation<level ? ground with { Zone=Biome.Lake,Elevation=(int)level } : ground;
    }

    public TerrainSample At(Dir p)
    {
        var sample=Raw(p);
        if(sample.Water) return sample;
        var water=Waterways;
        int i=water.Grid.CellOf(p);
        if(water.Lake(i) && !LandingPlain(p) && sample.Elevation<water.Level[i])
            return sample with { Zone=Biome.Lake,Elevation=(int)water.Level[i] };
        double r=water.Points[i].AngleTo(p)*water.Grid.Size;
        double cut=water.Incision[i]*Math.Exp(-r*r*5);
        return sample with { Elevation=Math.Max(1,sample.Elevation-(int)cut) };
    }
}
