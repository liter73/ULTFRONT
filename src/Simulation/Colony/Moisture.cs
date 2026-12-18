using System;
using System.Collections.Concurrent;

namespace Ultfront.Simulation.Colony;

public sealed partial class Geography
{
    // Cartesian interpolation of atmospheric columns avoids longitude seams and polar singularities.
    private static readonly ConcurrentDictionary<(ulong,Dir,double,PlanetClimate,bool),ConcurrentDictionary<(int,int,int),double>> Maps=new();
    private ConcurrentDictionary<(int,int,int),double>? localColumns;
    private double AnnualPrecipitation(Dir p)
    {
        if(Maps.Count>8) Maps.Clear();
        var columns=localColumns??=Maps.GetOrAdd((Seed,home,radius,Climate,natural),_=>new());
        const int scale=16;
        double x=p.X*scale,y=p.Y*scale,z=p.Z*scale;
        int i=(int)Math.Floor(x),j=(int)Math.Floor(y),k=(int)Math.Floor(z);
        double Column(int a,int b,int c)
        {
            if(columns.TryGetValue((a,b,c),out var value)) return value;
            value=Trace(new Dir(a,b,c).Normalized());
            columns.TryAdd((a,b,c),value);
            return value;
        }
        double Row(int b,int c)=>Mix(Column(i,b,c),Column(i+1,b,c),Smooth(x-i));
        double Slice(int c)=>Mix(Row(j,c),Row(j+1,c),Smooth(y-j));
        return Mix(Slice(k),Slice(k+1),Smooth(z-k));
    }

    private double Trace(Dir target)
    {
        // Follow a representative air column upstream in six-hour steps. Water content in kg/m².
        const int count=24;
        Span<double> capacity=stackalloc double[count];
        Span<bool> ocean=stackalloc bool[count];
        double rain=0;
        for(int season=0;season<4;season++)
        {
            var p=target;
            long time=(long)(season*Climate.YearDays*6);
            for(int i=0;i<count;i++)
            {
                int h=Elevation(p);
                ocean[i]=h<=0;
                double t=Season(p,MeanTemperature(p.Y,h),season*3);
                capacity[i]=2000*1000*Saturation(t)/(461.5*Math.Max(150,273.15+t));
                var w=Circulation(p,time-i*6);
                double speed=Math.Sqrt(w.East*w.East+w.North*w.North);
                p=p.Offset(Math.Atan2(-w.East,-w.North),speed*21.6/radius);
            }
            double vapor=capacity[^1]*.7;
            for(int i=count-1;i>=0;i--)
            {
                if(ocean[i]) vapor+=Math.Max(0,capacity[i]-vapor)*(1-Math.Exp(-.25/2));
                double excess=Math.Max(0,vapor-capacity[i]);
                vapor-=excess;
                double fallout=vapor*(1-Math.Exp(-.25/9));
                vapor-=fallout;
                if(i==0) rain+=excess+fallout;
            }
        }
        return rain*Climate.YearDays;
    }
}
