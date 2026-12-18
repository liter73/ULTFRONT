using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Ultfront.Simulation.Colony;

public readonly record struct Channel(double Flow, double Width, double Depth, double Speed, double Bank, double Slope)
{
    public bool CanFord(double clearance, double maxSpeed) => Depth <= clearance && Speed <= maxSpeed;
}

public readonly record struct Reservoir(int Outlet,int Column,double Area,double Capacity);
public sealed class Drainage
{
    public PlanetGrid Grid { get; }
    private readonly record struct BasinShelf(double Floor,double Volume,double Area);
    private readonly BasinShelf[][] shelves;
    public (double Level,double Area) Stage(int lake,double volume)
    {
        var table=shelves[lake];
        int low=0,high=table.Length;
        while(low+1<high)
        {
            int m=(low+high)/2;
            if(table[m].Volume<=volume) low=m;
            else high=m;
        }
        var shelf=table[low];
        return (shelf.Floor+(volume-shelf.Volume)/shelf.Area,shelf.Area);
    }
    public int[] ReceivingLake { get; }
    public int[] ReservoirOrder { get; }
    private readonly int[] treeStart,treeEnd;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FluidFrame,double[]> corrections=new();
    private readonly int[] sortedOutlets;
    public Reservoir[] Reservoirs { get; }
    public int[] LakeIds { get; }
    public double LakeLevel(int i,FluidFrame frame)
    {
        int l=LakeIds[i];
        return l<0 ? Bed[i] : Stage(l,frame.LakeVolumes[l]).Level;
    }
    private int OutletIndex(int value)
    {
        int lo=0,hi=sortedOutlets.Length;
        while(lo<hi)
        {
            int m=(lo+hi)/2;
            if(treeStart[Reservoirs[sortedOutlets[m]].Outlet]<value) lo=m+1;
            else hi=m;
        }
        return lo;
    }
    private double[] SpillCorrections(FluidFrame frame)
    {
        var prefix=new double[Reservoirs.Length+1];
        for(int k=0;k<sortedOutlets.Length;k++)
            prefix[k+1]=prefix[k]+frame.SpillAdjustments[sortedOutlets[k]];
        return prefix;
    }

    public Channel LiveChannel(int i,long hour,FluidFrame frame)
    {
        var c=At(i,hour);
        if(c.Flow<=0) return c;
        double q=c.Flow*frame.Columns[PlanetFluid.Grid.CellOf(Points[i])].Runoff;
        if(frame.SpillAdjustments.Length==Reservoirs.Length)
        {
            var prefix=corrections.GetValue(frame,SpillCorrections);
            q=Math.Max(0,q+prefix[OutletIndex(treeEnd[i])]-prefix[OutletIndex(treeStart[i])]);
        }
        int l=LakeIds[i];
        if(l>=0 && Reservoirs[l].Outlet==i && frame.Hour>=6) q=frame.Spills[l];
        double ratio=q/c.Flow;
        double width=c.Width*Math.Pow(Math.Max(.01,ratio),.2);
        double depth=c.Depth*Math.Pow(q*c.Width/(width*c.Flow),.6);
        return c with { Flow=q,Width=width,Depth=depth,Speed=depth>0?q/(width*depth):0 };
    }
    public int[] Next { get; }
    public Dir[] Points { get; }
    public double[] Level { get; }
    public double[] Bed { get; }
    public double[] Mean { get; }
    public double[] Storage { get; }
    public double[] Incision { get; }
    private readonly double[] monthly;
    private readonly double[] bend;
    private readonly bool[] lakes;
    private readonly int[] upstream;
    private readonly double radius, year;
    public const double MapThreshold = 55;
    public double OutletFlow { get; }
    public double InputFlow { get; }

    internal Drainage(Geography land)
    {
        radius=land.RadiusKm;
        year=land.Climate.YearDays*24;
        Grid=new PlanetGrid(Math.Clamp((int)(radius*Math.PI/(land.Natural ? 28 : 40)),48,340));
        int size=Grid.Size,n=Grid.CellCount;
        upstream=new int[n]; Array.Fill(upstream,-1);
        bend=new double[n]; lakes=new bool[n]; Points=new Dir[n]; Next=new int[n]; Bed=new double[n]; Level=new double[n];
        Mean=new double[n]; Storage=new double[n]; Incision=new double[n]; monthly=new double[n*12];
        Array.Fill(Next,-2);
        double step=radius*Math.PI/(2*size);
        var areaM2=new double[n];
        Parallel.For(0,n,i=>{
            var p=Points[i]=Grid.Survey(i);
            var s=land.Raw(p);
            Level[i]=Bed[i]=Math.Max(0,s.Elevation);
            if(s.Elevation<=0) return;
            var (_,x,y)=Grid.Decompose(i);
            double a=Math.Tan(((x+.5)/size-.5)*Math.PI/2), b=Math.Tan(((y+.5)/size-.5)*Math.PI/2);
            double area=step*step*(1+a*a)*(1+b*b)/Math.Pow(1+a*a+b*b,1.5);
            areaM2[i]=area*1e6;
            Mean[i]=s.RunoffMm*area*1000/(3600*year);
            // Periodic snowpack and groundwater recession. Units mm, days.
            double snow=0,store=0,days=year/288,retained=Math.Exp(-days/90);
            double sum=0;
            Span<double> temperatures=stackalloc double[12];
            for(int m=0;m<12;m++) temperatures[m]=land.Season(p,s.Celsius,m);
            for(int k=0;k<120;k++)
            {
                double t=temperatures[k%12], liquid=s.RunoffMm/12;
                if(t<0) { snow+=liquid; liquid=0; }
                else { double melt=Math.Min(snow,3*t*days); snow-=melt; liquid+=melt; }
                store+=liquid;
                double release=store*(1-retained);
                store*=retained;
                if(k>=108) { monthly[i*12+k%12]=release; sum+=release; Storage[i]+=store/12; }
            }
            // Long-term glacial export balances permanent accumulation.
            for(int m=0;m<12;m++) monthly[i*12+m]=Mean[i]*(sum>0 ? monthly[i*12+m]*12/sum : 1);
        });
        var heap=new PriorityQueue<int,(double,int)>();
        int lowest=0;
        for(int i=0;i<n;i++)
        {
            InputFlow+=Mean[i];
            if(Bed[i]<Bed[lowest]) lowest=i;
            if(Bed[i]==0) { Next[i]=-1; heap.Enqueue(i,(0,i)); }
        }
        if(heap.Count==0) { Next[lowest]=-1; heap.Enqueue(lowest,(Bed[lowest],lowest)); }
        int[] order=new int[n];
        int count=0;
        // Priority flood from sea level. Flat basins retain an acyclic spill path.
        while(heap.TryDequeue(out int i,out _))
        {
            order[count++]=i;
            var (f,x,y)=Grid.Decompose(i);
            double steep=0;
            for(int u=x-1;u<=x+1;u++)
            for(int v=y-1;v<=y+1;v++)
            {
                if(u==x && v==y) continue;
                int j=u>=0 && v>=0 && u<size && v<size ? (f*size+v)*size+u : Grid.CellOf(Grid.Point(f,u+.5,v+.5));
                if(Next[j]==-2)
                {
                    Level[j]=Math.Max(Level[i],Bed[j]);
                    Next[j]=i;
                    heap.Enqueue(j,(Level[j],j));
                }
                else if(Level[j]<Level[i] && Next[i]>=0)
                {
                    double slope=(Level[i]-Level[j])/Math.Sqrt(2-2*Points[i].Dot(Points[j]));
                    if(slope>steep) { steep=slope; Next[i]=j; }
                }
            }
        }
        if(count!=n) throw new InvalidOperationException("Disconnected drainage graph");
        for(int k=n-1;k>=0;k--)
        {
            int i=order[k],j=Next[i];
            lakes[i]=Level[i]>Bed[i] && !land.LandingPlain(Points[i]);
            if(j<0) { OutletFlow+=Mean[i]; continue; }
            if(upstream[j]<0 || Mean[upstream[j]]<Mean[i]) upstream[j]=i;
            Mean[j]+=Mean[i];
            for(int m=0;m<12;m++) monthly[j*12+m]+=monthly[i*12+m];
            // Stream power incision integrated over one geological step, bounded by local relief.
            double drop=Level[i]-Level[j];
            Incision[i]=drop*(1-Math.Exp(-1000*Math.Sqrt(Mean[i])/Distance(i,j)));
        }
        LakeIds=new int[n];
        Array.Fill(LakeIds,-1);
        var lakesByOutlet=new List<Reservoir>();
        for(int k=0;k<count;k++)
        {
            int i=order[k];
            if(!lakes[i]) continue;
            int j=Next[i];
            int id=j>=0 && Level[i]==Level[j] ? LakeIds[j] : -1;
            if(id<0)
            {
                id=lakesByOutlet.Count;
                lakesByOutlet.Add(new(i,PlanetFluid.Grid.CellOf(Points[i]),0,0));
            }
            LakeIds[i]=id;
            var lake=lakesByOutlet[id];
            double area=areaM2[i];
            lakesByOutlet[id]=lake with { Area=lake.Area+area, Capacity=lake.Capacity+area*(Level[i]-Bed[i]) };
        }
        Reservoirs=lakesByOutlet.ToArray();
        shelves=new BasinShelf[Reservoirs.Length][];
        foreach(var basin in Enumerable.Range(0,n).Where(i=>LakeIds[i]>=0).GroupBy(i=>LakeIds[i]))
        {
            var levels=new List<BasinShelf>();
            double area=0,volume=0,last=0;
            foreach(var band in basin.GroupBy(i=>Bed[i]).OrderBy(b=>b.Key))
            {
                volume+=(band.Key-last)*area;
                area+=band.Sum(i=>areaM2[i]);
                levels.Add(new(band.Key,volume,area));
                last=band.Key;
            }
            shelves[basin.Key]=levels.ToArray();
        }
        ReceivingLake=new int[Reservoirs.Length];
        ReservoirOrder=Enumerable.Range(0,Reservoirs.Length).Reverse().ToArray();
        var downstreamLake=new int[n];
        for(int k=0;k<count;k++)
        {
            int i=order[k],j=Next[i];
            int target=j<0 ? -1 : downstreamLake[j];
            if(LakeIds[i]>=0 && Reservoirs[LakeIds[i]].Outlet==i) ReceivingLake[LakeIds[i]]=target;
            downstreamLake[i]=LakeIds[i]>=0 ? LakeIds[i] : target;
        }
        // Euler intervals make upstream spill corrections a range sum.
        var firstChild=new int[n]; var sibling=new int[n];
        Array.Fill(firstChild,-1);
        for(int i=0;i<n;i++) if(Next[i]>=0)
        { sibling[i]=firstChild[Next[i]]; firstChild[Next[i]]=i; }
        treeStart=new int[n];treeEnd=new int[n];int clock=0;
        var stack=new Stack<int>();
        for(int i=0;i<n;i++)
        {
            if(Next[i]>=0) continue;
            stack.Push(i);
            while(stack.TryPop(out int node))
            {
                if(node<0) { treeEnd[~node]=clock; continue; }
                treeStart[node]=clock++; stack.Push(~node);
                for(int child=firstChild[node];child>=0;child=sibling[child]) stack.Push(child);
            }
        }
        // Refine valley position below drainage resolution. Endpoints remain at shared confluences.
        Parallel.For(0,n,i=>
        {
            if(!land.Natural || !Visible(i)) return;
            var a=Points[i];var b=Points[Next[i]];
            var middle=Reach(i,.5);var normal=a.Cross(b).Normalized();
            double spacing=a.AngleTo(b)/16;
            double best=land.Ground(middle);
            for(int offset=-5;offset<=5;offset++)
            {
                double d=offset*spacing;
                var p=new Dir(middle.X+d*normal.X,middle.Y+d*normal.Y,middle.Z+d*normal.Z).Normalized();
                double cost=land.Ground(p)+Math.Abs(d)*radius*2;
                if(cost>=best) continue;
                best=cost; bend[i]=d;
            }
        });
        sortedOutlets=Enumerable.Range(0,Reservoirs.Length).OrderBy(l=>treeStart[Reservoirs[l].Outlet]).ToArray();
    }

    private double Distance(int i,int j)=>Points[i].AngleTo(Points[j])*radius*1000;
    public bool Lake(int i)=>lakes[i];
    public bool Visible(int i)=>Next[i]>=0 && Mean[i]>=MapThreshold && !(Lake(i) && Lake(Next[i]));

    public Channel At(int i,long hour)
    {
        int j=Next[i];
        if(j<0 || Mean[i]<=0) return default;
        double phase=hour%year/year*12;
        int m=(int)phase;
        double q=monthly[i*12+m]+(monthly[i*12+(m+1)%12]-monthly[i*12+m])*(phase-m);
        double slope=Math.Max(1e-5,(Level[i]-Level[j])/Distance(i,j));
        double width=4.8*Math.Sqrt(Mean[i]);
        // Wide rectangular Manning section, n=0.035 s/m^(1/3).
        double Depth(double flux)=>Math.Pow(.035*flux/(width*Math.Sqrt(slope)),.6);
        double depth=Depth(q);
        return new(q,width,depth,depth>0?q/(width*depth):0,Depth(Mean[i]*2),slope);
    }

    // Cubic centerline shared by the renderer and infrastructure intersections.
    public Dir Reach(int i,double t)
    {
        int j=Next[i];
        var a=Points[upstream[i]<0 ? i : upstream[i]];
        var b=Points[i]; var c=Points[j]; var d=Points[Next[j]<0 ? j : Next[j]];
        double Curve(double w,double x,double y,double z)=>
            x+.5*t*(y-w+t*(2*w-5*x+4*y-z+t*(3*(x-y)+z-w)));
        var p=new Dir(Curve(a.X,b.X,c.X,d.X),Curve(a.Y,b.Y,c.Y,d.Y),Curve(a.Z,b.Z,c.Z,d.Z)).Normalized();
        double shift=bend[i]*Math.Pow(Math.Sin(Math.PI*t),2);
        if(shift==0) return p;
        var normal=b.Cross(c).Normalized();
        return new Dir(p.X+shift*normal.X,p.Y+shift*normal.Y,p.Z+shift*normal.Z).Normalized();
    }

    public IEnumerable<Channel> Crossings(Dir a,Dir b,long hour,FluidFrame? frame=null)
    {
        double arc=a.AngleTo(b);
        if(arc<1e-9) yield break;
        var normal=a.Cross(b);
        var seen=new HashSet<int>();
        int steps=1+(int)(arc*Grid.Size*2);
        for(int k=0;k<=steps;k++)
        {
            int cell=Grid.CellOf(Geography.Between(a,b,k/(double)steps));
            foreach(int i in Grid.Nearby(cell))
            {
                int j=Next[i];
                if(!Visible(i) || !seen.Add(i)) continue;
                var c=Points[i];
                for(int s=1;s<=8;s++)
                {
                    var d=Reach(i,s/8.0);
                    var edge=c.Cross(d);
                    if((normal.Dot(c)>0)!=(normal.Dot(d)>0) && (edge.Dot(a)>0)!=(edge.Dot(b)>0))
                    {
                        yield return frame==null ? At(i,hour) : LiveChannel(i,hour,frame);
                        break;
                    }
                    c=d;
                }
            }
        }
    }
}
