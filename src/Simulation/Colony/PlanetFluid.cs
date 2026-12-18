using System;
using System.Linq;

namespace Ultfront.Simulation.Colony;

// Temperatures in Celsius, mixing ratio kg/kg, velocities m/s, rate mm/hour.
// Immutable frames allow the game thread to draw while simulation advances.
public readonly record struct FluidColumn(double Air,double Upper,double Vapor,double East,double North,
    double Sea,double Thermocline,double Abyss,double CurrentE,double CurrentN,double Rain,double Runoff)
{
    public double PressurePa { get; init; }
    public double Salt { get; init; } = 35;
    public double DeepEast { get; init; }
    public double DeepNorth { get; init; }
    public double UpperEast { get; init; }
    public double UpperNorth { get; init; }
    public double CloudKgM2 { get; init; }
}
public sealed record FluidFrame(long Hour,FluidColumn[] Columns,double[] LakeVolumes,double[] Spills)
{
    public double[] SpillAdjustments { get; init; }=[];
}
public sealed class PlanetFluid
{
    public static readonly PlanetGrid Grid=new(6);
    private readonly Geography land;
    private readonly int[][] neighbors;
    private readonly (double E,double N,double Length)[][] edges;
    private readonly TerrainSample[] relief;
    private readonly double[] cellArea;
    public PlanetFluid(Geography land)
    {
        this.land=land;
        neighbors=Grid.Centers.Select(p=>Grid.Neighbors(Grid.CellOf(p))).ToArray();
        relief=Grid.Centers.Select(land.Raw).ToArray();
        cellArea=Enumerable.Range(0,Grid.CellCount).Select(i=>{
            var corners=Grid.Corners(i);
            double Triangle(Dir a,Dir b,Dir c)=>2*Math.Atan2(Math.Abs(a.Dot(b.Cross(c))),1+a.Dot(b)+b.Dot(c)+c.Dot(a));
            return (Triangle(corners[0],corners[1],corners[2])+Triangle(corners[0],corners[2],corners[3]))*Math.Pow(1000*land.RadiusKm,2);
        }).ToArray();
        edges=new (double,double,double)[Grid.CellCount][];
        for(int i=0;i<Grid.CellCount;i++)
        {
            var p=Grid.Centers[i];
            var east=new Dir(p.Z,0,-p.X).Normalized(); var north=p.Cross(east);
            edges[i]=neighbors[i].Select(j=>{
                var q=Grid.Centers[j]; double angle=p.AngleTo(q);
                return(q.Dot(east)/Math.Sin(angle),q.Dot(north)/Math.Sin(angle),angle*land.RadiusKm*1000);
            }).ToArray();
        }
    }

    private static double Saturated(double temp,double pressure)=>
        .622*610.8*Math.Exp(17.27*temp/(237.3+temp))/pressure;
    public FluidFrame Initial(long hour)
    {
        var c=relief.Select(s=>new FluidColumn(s.Celsius,s.Celsius-35,
            .75*Saturated(s.Celsius,land.Climate.PressurePa),0,0,s.Celsius,.4*s.Celsius+3,4,0,0,
            s.AnnualRainMm/(24*land.Climate.YearDays),1){PressurePa=land.Climate.PressurePa}).ToArray();
        var lakes=land.Waterways.Reservoirs;
        return new(hour,c,lakes.Select(l=>l.Capacity).ToArray(),new double[lakes.Length]);
    }

    public FluidFrame Step(FluidFrame old,long hour)
    {
        const double seconds=21600;
        var next=new FluidColumn[Grid.CellCount];
        // Transport dry column mass through each shared face once. Volume flux is antisymmetric.
        var transfer=new double[next.Length];
        for(int i=0;i<next.Length;i++)
        for(int k=0;k<neighbors[i].Length;k++)
        {
            int j=neighbors[i][k]; if(j<=i) continue;
            var edge=edges[i][k]; int reverse=Array.IndexOf(neighbors[j],i);
            if(reverse<0) continue;
            var back=edges[j][reverse]; var a=old.Columns[i]; var b=old.Columns[j];
            double v=(a.East*edge.E+a.North*edge.N-b.East*back.E-b.North*back.N)*.5;
            int donor=v>=0?i:j;
            double faceLength=Math.Sqrt(Math.Min(cellArea[i],cellArea[j]));
            double swept=Math.Min(Math.Abs(v)*seconds*faceLength,.24*cellArea[donor]);
            double flux=Math.Sign(v)*swept*old.Columns[donor].PressurePa;
            transfer[i]-=flux;transfer[j]+=flux;
        }
        // Implicit acoustic adjustment. Solve for pressure before accelerating the wind.
        // Symmetric face conductance preserves the area-weighted pressure integral.
        var rhs=new double[next.Length];
        for(int i=0;i<rhs.Length;i++) rhs[i]=old.Columns[i].PressurePa+transfer[i]/cellArea[i];
        var pressure=(double[])rhs.Clone();
        var iterate=new double[next.Length];
        for(int sweep=0;sweep<20;sweep++)
        {
            for(int i=0;i<pressure.Length;i++)
            {
                double sum=rhs[i],diagonal=1;
                for(int k=0;k<neighbors[i].Length;k++)
                {
                    int j=neighbors[i][k];
                    double wave2=287.05*(273.15+.5*(old.Columns[i].Air+old.Columns[j].Air));
                    double weight=wave2*seconds*seconds*Math.Sqrt(Math.Min(cellArea[i],cellArea[j]))/
                        (edges[i][k].Length*cellArea[i]);
                    diagonal+=weight;sum+=weight*pressure[j];
                }
                iterate[i]=.5*(pressure[i]+sum/diagonal);
            }
            (pressure,iterate)=(iterate,pressure);
        }
        double residual=0,areaSum=0;
        for(int i=0;i<next.Length;i++){residual+=cellArea[i]*(rhs[i]-pressure[i]);areaSum+=cellArea[i];}
        for(int i=0;i<next.Length;i++)pressure[i]+=residual/areaSum;
        for(int i=0;i<next.Length;i++)
        {
            var p=Grid.Centers[i]; var s=old.Columns[i]; var rock=relief[i];
            double deepHeat=0,deepWeight=0;
            double salinityAdvection=0,deepE=0,deepN=0,upperWeight=0;
            double advT=0,advU=0,advQ=0,advSea=0,airWeight=0,seaWeight=0,gE=0,gN=0;
            for(int k=0;k<neighbors[i].Length;k++)
            {
                int j=neighbors[i][k]; var other=old.Columns[j]; var edge=edges[i][k];
                double transport=Math.Max(0,-(s.East*edge.E+s.North*edge.N))*seconds/edge.Length;
                airWeight+=transport; advT+=transport*(other.Air-s.Air);
                double upperTransport=Math.Max(0,-(s.UpperEast*edge.E+s.UpperNorth*edge.N))*seconds/edge.Length;
                upperWeight+=upperTransport;
                advU+=upperTransport*(other.Upper-s.Upper); advQ+=transport*(other.Vapor-s.Vapor);
                // Pressure gradient from hydrostatic thickness between 1000 and 500 hPa.
                double gradient=287.05*Math.Log(2)*.5*(other.Air+other.Upper-s.Air-s.Upper)/edge.Length;
                gradient+=(pressure[j]-pressure[i])/(1.2*edge.Length);
                gE+=.5*gradient*edge.E; gN+=.5*gradient*edge.N;
                if(rock.Elevation<=0 && relief[j].Elevation<=0)
                {
                    double w=Math.Max(0,-(s.CurrentE*edge.E+s.CurrentN*edge.N))*seconds/edge.Length;
                    seaWeight+=w;advSea+=w*(other.Sea-s.Sea);
                    double wd=Math.Max(0,-(s.DeepEast*edge.E+s.DeepNorth*edge.N))*seconds/edge.Length;
                    deepWeight+=wd; deepHeat+=wd*(other.Abyss-s.Abyss);
                    salinityAdvection+=w*(other.Salt-s.Salt);
                    double densityGradient=land.Climate.Gravity*300*(.00076*(other.Salt-s.Salt)-.0002*(other.Thermocline-s.Thermocline))/edge.Length;
                    deepE+=densityGradient*edge.E*.5; deepN+=densityGradient*edge.N*.5;
                }
            }
            double lower=s.Air+advT/Math.Max(1,airWeight);
            double upper=s.Upper+advU/Math.Max(1,upperWeight);
            double vapor=s.Vapor+advQ/Math.Max(1,airWeight);
            double sea=s.Sea+advSea/Math.Max(1,seaWeight),mid=s.Thermocline,deep=s.Abyss+deepHeat/Math.Max(1,deepWeight);
            double f=2*Math.Tau*p.Y/86400;
            (double E,double N) Momentum(double e,double n,double x,double y,double friction)
            {
                double d=1+seconds*friction,rot=seconds*f,den=d*d+rot*rot;
                double u=e+seconds*x,v=n+seconds*y;
                return ((d*u+rot*v)/den,(d*v-rot*u)/den);
            }
            var wind=Momentum(s.East,s.North,-gE,-gN,1.0/21600);
            double speed=Math.Sqrt(wind.E*wind.E+wind.N*wind.N);
            var upperWind=Momentum(s.UpperEast,s.UpperNorth,-gE,-gN,1.0/86400);
            var deepCurrent=rock.Elevation<=0 ? Momentum(s.DeepEast,s.DeepNorth,-deepE,-deepN,1.0/(86400*10)) : (0.0,0.0);
            double stress=.0013*1.2*speed/(1025*40);
            var current=rock.Elevation<=0 ? Momentum(s.CurrentE,s.CurrentN,stress*wind.E,stress*wind.N,1.0/86400) : (0.0,0.0);
            double solar=land.Incoming(p,hour-3);
            double target=land.Radiative(solar);
            double exchange=(upper+35-lower)*.06;
            lower+=exchange+(target-Math.Max(0,rock.Elevation)*.0065-lower)*.08;
            upper-=exchange;
            upper+=(target-35-upper)*.035;
            double moistureSource=0;
            if(rock.Elevation<=0)
            {
                double mixedHeat=1025*4180*40;
                double sensible=1.2*1004*.0013*(1+speed)*(sea-lower);
                moistureSource=Math.Max(0,Saturated(sea,land.Climate.PressurePa)-vapor)*.0013*(1+speed)*1.2*seconds;
                double longwave=land.Climate.Emissivity*5.670374419e-8*Math.Pow(sea+273.15,4);
                sea+=((1-land.Climate.Albedo)*solar-longwave-sensible)*seconds/mixedHeat-moistureSource*2.5e6/mixedHeat;
                lower+=sensible*seconds/(1004*2500);
                double mixing=(sea-mid)*.001, abyssMix=(mid-deep)*.0002;
                sea-=mixing; mid+=mixing*40/300-abyssMix; deep+=abyssMix*300/2000;
            }
            vapor+=moistureSource/2500;
            double condensation=Math.Max(0,vapor-Saturated(lower,land.Climate.PressurePa))*2500;
            vapor-=condensation/2500; lower+=condensation*2.5e6/(2500*1004);
            double cloud=s.CloudKgM2+condensation;
            double rain=cloud*(1-Math.Exp(-6.0/4));
            cloud-=rain;
            double salt=s.Salt+salinityAdvection/Math.Max(1,seaWeight);
            if(rock.Elevation<=0)
            {
                salt*=40000/Math.Max(1000,40000+rain-moistureSource);
                // Convective adjustment of unstable surface and thermocline temperatures.
                if(.00076*(salt-35)-.0002*(sea-mid)>0)
                {
                    mid=(40*sea+300*mid)/340; sea=mid; salt=(40*salt+300*35)/340;
                }
            }
            // Slow release of soil water integrates rain anomalies between weather steps.
            double normal=Math.Max(.001,rock.AnnualRainMm/(24*land.Climate.YearDays));
            double runoff=s.Runoff*Math.Exp(-6.0/(24*30))+rain/(6*normal)*(1-Math.Exp(-6.0/(24*30)));
            next[i]=new(lower,upper,vapor,wind.E,wind.N,sea,mid,deep,current.Item1,current.Item2,rain/6,runoff) { PressurePa=pressure[i],Salt=salt,CloudKgM2=cloud,UpperEast=upperWind.E,UpperNorth=upperWind.N,DeepEast=deepCurrent.Item1,DeepNorth=deepCurrent.Item2 };
        }
        var net=land.Waterways;
        var volumes=new double[net.Reservoirs.Length]; var spills=new double[volumes.Length];
        var incomingDelta=new double[volumes.Length];
        var adjustments=new double[volumes.Length];
        foreach(int l in net.ReservoirOrder)
        {
            var lake=net.Reservoirs[l]; var air=next[lake.Column];
            double inflow=Math.Max(0,net.At(lake.Outlet,hour).Flow*air.Runoff+incomingDelta[l]);
            double evaporation=Math.Max(0,Saturated(air.Air,land.Climate.PressurePa)-air.Vapor)*1.2*.0013*
                (1+Math.Sqrt(air.East*air.East+air.North*air.North));
            double area=net.Stage(l,old.LakeVolumes[l]).Area;
            double available=Math.Max(0,old.LakeVolumes[l]+seconds*inflow+area*(air.Rain*6-evaporation*seconds)/1000);
            double head=Math.Max(0,net.Stage(l,available).Level-net.Level[lake.Outlet]+.6);
            double spill=1.7*Math.Max(1,net.At(lake.Outlet,hour).Width)*Math.Pow(head,1.5);
            spills[l]=Math.Min(available/seconds,spill);
            volumes[l]=available-spills[l]*seconds;
            adjustments[l]=spills[l]-inflow;
            int receiver=net.ReceivingLake[l];
            if(receiver>=0) incomingDelta[receiver]+=incomingDelta[l]+adjustments[l];
        }
        return new(hour,next,volumes,spills) { SpillAdjustments=adjustments };
    }
}
