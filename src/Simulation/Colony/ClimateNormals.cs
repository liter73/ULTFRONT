using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Ultfront.Simulation.Colony;

/// <summary>
/// Settled climate of a planet: the same model that makes the weather runs from a rough start until heat gained from the
/// star equals heat lost to space, then its last years are averaged by month.
/// </summary>
public sealed class ClimateNormals
{
    private const int Settling=6,Averaged=2;
    public FluidFrame Start { get; }
    /// <summary>Monthly means by [month][column]: °C at sea level, mm/hour, m/s.</summary>
    public double[][] Air { get; }=Months();
    public double[][] Rain { get; }=Months();
    public double[][] Evaporation { get; }=Months();
    public double[][] East { get; }=Months();
    public double[][] North { get; }=Months();
    private readonly double[][] release=Months();
    /// <summary>Planet means of the averaged years: sunlight kept, heat lost, W/m².</summary>
    public double AbsorbedWm2 { get; }
    public double EmittedWm2 { get; }
    private readonly double year;
    /// <summary>Mean height of the land inside each column, m.</summary>
    public double[] LandHeight { get; }
    private readonly double[] annualRain=new double[PlanetFluid.Grid.CellCount];
    /// <summary>Rain of a column, mm a year.</summary>
    public double AnnualRain(int column)=>annualRain[column];

    private static double[][] Months()
    {
        var table=new double[12][];
        for(int m=0;m<12;m++) table[m]=new double[PlanetFluid.Grid.CellCount];
        return table;
    }

    internal ClimateNormals(Geography land)
    {
        year=land.Climate.YearDays*24;
        var fluid=new PlanetFluid(land) { Accelerated=true };
        var s=fluid.Seedling();
        int steps=Math.Max(4,(int)Math.Round(year/6));
        var count=new int[12];
        double absorbed=0,emitted=0;
        for(int y=0;y<Settling+Averaged;y++)
        {
            if(y==Settling) fluid.Accelerated=false;
            double gain=0;
            for(int k=1;k<=steps;k++)
            {
                fluid.Advance(s,k*6L);
                gain+=(s.Absorbed-s.Emitted)/steps;
                if(y<Settling) continue;
                int m=Math.Min(11,(k-1)*12/steps);
                count[m]++;absorbed+=s.Absorbed;emitted+=s.Emitted;
                for(int i=0;i<s.Air.Length;i++)
                {
                    Air[m][i]+=s.Air[i];Rain[m][i]+=s.Rain[i];Evaporation[m][i]+=s.Evaporation[i];
                    East[m][i]+=s.East[i];North[m][i]+=s.North[i];release[m][i]+=s.Release[i];
                }
            }
            // Step the whole planet toward zero imbalance along its climate feedback (Gregory et al. 2004).
            if(y>=Settling-3) continue;
            double shift=Math.Clamp(gain/1.6,-6,6);
            for(int i=0;i<s.Air.Length;i++)
            {
                s.Air[i]+=shift;s.Upper[i]+=shift;s.Ground[i]+=shift;
                s.Sea[i]=PlanetFluid.Liquid(s.Sea[i]+shift);s.Mid[i]=PlanetFluid.Liquid(s.Mid[i]+shift);s.Deep[i]=PlanetFluid.Liquid(s.Deep[i]+shift);
            }
        }
        foreach(var table in new[]{Air,Rain,Evaporation,East,North,release})
            for(int m=0;m<12;m++) for(int i=0;i<s.Air.Length;i++) table[m][i]/=count[m];
        AbsorbedWm2=absorbed/(steps*Averaged);EmittedWm2=emitted/(steps*Averaged);
        for(int i=0;i<annualRain.Length;i++) for(int m=0;m<12;m++) annualRain[i]+=Rain[m][i]*year/12;
        LandHeight=fluid.LandHeight;
        Start=fluid.Snapshot(s,0);
    }

    /// <summary>Usual river feed of a column at this time of the year, mm/hour.</summary>
    internal double Release(int column,double hour)
    {
        double x=(hour%year/year*12+11.5)%12;
        int m=Math.Min(11,(int)x);
        return release[m][column]+(release[(m+1)%12][column]-release[m][column])*(x-m);
    }

    private static readonly ConcurrentDictionary<(ulong,Dir,double,PlanetClimate,bool),Lazy<ClimateNormals>> Cache=new();
    internal static ClimateNormals Of(Geography land,(ulong,Dir,double,PlanetClimate,bool) key)
    {
        if(Cache.Count>8) Cache.Clear();
        return Cache.GetOrAdd(key,_=>new(()=>new(land),LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }
}
