using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using static Ultfront.Simulation.Colony.ColumnPhysics;

namespace Ultfront.Simulation.Colony;

public sealed partial class PlanetFluid
{
    private const double GroundHeat=2e6*.12; // daily damping depth of soil, J/m²/K
    private const double EddyWind=6;         // unresolved weather systems keep the surface air moving, m/s
    // Deep layers take a century to settle; spin-up shrinks their heat capacity, which leaves the equilibrium unchanged (Bryan 1984).
    private double thermocline=ThermoclineLayer,abyss=AbyssLayer;
    internal bool Accelerated { set { thermocline=value?30:ThermoclineLayer;abyss=value?20:AbyssLayer; } }

    /// <summary>Air mass that exchanges heat and vapour with the surface each second, kg/m²/s.</summary>
    private static double Drag(double east,double north,double coefficient)=>
        1.2*coefficient*Math.Sqrt(east*east+north*north+EddyWind*EddyWind);
    // Air lying warm over a cold surface stops mixing with it (Holtslag and Boville 1993), Richardson number over 60 m.
    private static double Calm(double colder,double east,double north)
    {
        if(colder<=0) return 1;
        double number=9.81/Kelvin*60*colder/(east*east+north*north+EddyWind*EddyWind);
        return 1/(1+10*number*(1+8*number));
    }
    // Snow and ice darken as they come to the melting point.
    private static double Whiteness(double celsius,double cold,double melting)=>cold+(melting-cold)*Math.Clamp(1+celsius/10,0,1);

    // Implicit rotation and friction.
    private static (double E,double N) Momentum(double e,double north,double forceE,double forceN,double f,double friction)
    {
        double d=1+StepSeconds*friction,rot=StepSeconds*f,den=d*d+rot*rot;
        double u=e+StepSeconds*forceE,v=north+StepSeconds*forceN;
        return ((d*u+rot*v)/den,(d*v-rot*u)/den);
    }
    private const double LayerFriction=1.0/(60*86400); // the halves drag each other through convection
    private const double Overlay=48; // dry static energy between the halves of the reference atmosphere, K

    private static double[] Buffer()=>new double[Grid.CellCount];
    private readonly double[] flowLower=new double[2*Grid.CellCount],flowUpper=new double[2*Grid.CellCount],
        pushLower=new double[2*Grid.CellCount],pushUpper=new double[2*Grid.CellCount];
    private readonly double[] rhs=Buffer(),along=Buffer(),across=Buffer(),balance=Buffer(),
        downLower=Buffer(),turnLower=Buffer(),downUpper=Buffer(),turnUpper=Buffer(),gainLower=Buffer(),gainUpper=Buffer(),slope=Buffer(),rub=Buffer(),tendencyA=Buffer(),tendencyU=Buffer(),tendencyW=Buffer(),mass=Buffer(),
        e1=Buffer(),n1=Buffer(),e2=Buffer(),n2=Buffer(),
        convergeLower=Buffer(),convergeUpper=Buffer(),modeA=Buffer(),modeB=Buffer();
    // Momentum travels as a vector in space, so its turning over the sphere needs no extra terms.
    private readonly double[] wind=new double[6*Grid.CellCount],windTendency=new double[6*Grid.CellCount];
    private static readonly Dir[] East=Grid.Centers.Select(p=>new Dir(p.Z,0,-p.X).Normalized()).ToArray();
    private static readonly Dir[] North=Grid.Centers.Select((p,i)=>p.Cross(East[i])).ToArray();

    /// <summary>Moves the planet six hours ahead, ending at the given hour.</summary>
    internal void Advance(Fields s,long hour)
    {
        Shear(s);
        Overturn(s);
        Transport(s);
        Columns(s,hour);
        Winds(s);
        Ocean(s);
    }

    // Wind at 750 and 250 hPa under the pressure slope, rotation, friction and the push of unresolved storms.
    private void Winds(Fields s)
    {
        double column=DryGas*280/climate.PressurePa,low=DryGas*Math.Log(1/.75),high=DryGas*Math.Log(2);
        double shared=.5*(1-Math.Exp(-2*StepSeconds*LayerFriction));
        for(int i=0;i<n;i++)
        {
            double pE=0,pN=0,aE=0,aN=0,uE=0,uN=0;
            for(int k=0;k<4;k++)
            {
                int j=neighbors[i][k];double ge=gradientE[i][k],gn=gradientN[i][k];
                double p=s.Pressure[j]-s.Pressure[i],a=s.Air[j]-s.Air[i],u=s.Upper[j]-s.Upper[i];
                pE+=ge*p;pN+=gn*p;aE+=ge*a;aN+=gn*a;uE+=ge*u;uN+=gn*u;
            }
            var lower=Momentum(s.East[i],s.North[i],-column*pE-low*aE,-column*pN-low*aN,coriolis[i],1.5*rub[i]);
            var upper=Momentum(s.UpperEast[i],s.UpperNorth[i],-column*pE-high*(aE+uE),-column*pN-high*(aN+uN),coriolis[i],0);
            double braked=1+1.5*rub[i]*StepSeconds;
            gainLower[i]=lower.E*braked-s.East[i];gainUpper[i]=upper.E-s.UpperEast[i];
            (s.East[i],s.North[i])=lower;(s.UpperEast[i],s.UpperNorth[i])=upper;
            // Slope of potential vorticity made by the leaning isotherms, against beta made by the turning sphere.
            slope[i]=coriolis[i]/(DryGas*.5493*Overlay)*((high-low)*aN+high*uN);
        }
        KeepSpin(s,s.East,gainLower,flowLower);KeepSpin(s,s.UpperEast,gainUpper,flowUpper);
        for(int i=0;i<n;i++)
        {
            double e=shared*(s.UpperEast[i]-s.East[i]),v=shared*(s.UpperNorth[i]-s.North[i]);
            s.East[i]+=e;s.North[i]+=v;s.UpperEast[i]-=e;s.UpperNorth[i]-=v;
        }
        Storms(s);
    }

    // The ground brakes the wind at the ground, which is the wind of the two levels carried on downwards: 1.5 lower - 0.5 upper
    // (Held and Suarez 1978). The part owed to the upper level enters here, the rest inside the implicit step.
    private void Shear(Fields s)
    {
        for(int i=0;i<n;i++)
        {
            double part=.5*rub[i]*StepSeconds;
            s.East[i]+=part*s.UpperEast[i];s.North[i]+=part*s.UpperNorth[i];
        }
    }
    internal static (double East,double North) Near(Fields s,int i)=>
        (1.5*s.East[i]-.5*s.UpperEast[i],1.5*s.North[i]-.5*s.UpperNorth[i]);

    // Around a full circle of latitude pressure cannot push the air on average, and air that nears the axis spins up by exactly
    // the momentum of the rotation it leaves behind. The coarse grid keeps this only roughly, so every belt is corrected
    // as a whole. Gain: change of the eastward wind by pressure and rotation in this step.
    private void KeepSpin(Fields s,double[] east,double[] gain,double[] flow)
    {
        Array.Clear(rhs);Array.Clear(beltGap);Array.Clear(beltArm);
        for(int f=0;f<faces.Length;f++)
        {
            var x=faces[f];
            double carried=x.Length*flow[f]*.5*(cosine[x.A]*cosine[x.A]-cosine[x.B]*cosine[x.B]);
            rhs[x.A]+=carried;rhs[x.B]+=carried;
        }
        for(int i=0;i<n;i++)
        {
            double w=area[i]*s.Pressure[i]*cosine[i],due=StepSeconds*Math.Tau/86400*metres*rhs[i]/(area[i]*cosine[i]);
            beltGap[belt[i]]+=w*(due-gain[i]);beltArm[belt[i]]+=w*cosine[i];
        }
        for(int i=0;i<n;i++) east[i]+=beltGap[belt[i]]/beltArm[belt[i]]*cosine[i];
    }
    private static readonly int[] belt=Grid.Centers.Select(p=>Math.Clamp((int)((p.LatitudeDeg+90)/180*Belts),0,Belts-1)).ToArray();
    private readonly double[] beltGap=new double[Belts],beltArm=new double[Belts];
    private const int Belts=12;

    // Storms mix potential vorticity inside each half of the air (Green 1970). The part that carries heat is already in the diffusion of temperature;
    // the rest is a flux of momentum which gathers westerlies under the steepest isotherms. The ratio of mixing aloft
    // to mixing below follows from the planet's total momentum, which storms cannot change.
    private void Storms(Fields s)
    {
        double below=0,aloft=0;
        for(int i=0;i<n;i++)
        {
            double arm=area[i]*eddies[i]*cosine[i];
            below-=arm*(beta[i]+slope[i]);aloft+=arm*(beta[i]-slope[i]);
        }
        if(below<=0) return; // isotherms too flat: no baroclinic instability (Charney and Stern 1962)
        double ratio=below/aloft,mixed=2/(1+ratio);
        for(int i=0;i<n;i++)
        {
            double common=-.5*(1-ratio)*slope[i];
            s.East[i]+=StepSeconds*eddies[i]*mixed*(common-beta[i]);
            s.UpperEast[i]+=StepSeconds*eddies[i]*mixed*(common-ratio*beta[i]);
        }
    }

    // Air flow through every face. Pressure and temperature waves outrun the step, so both are solved implicitly and together:
    // split into the external and the internal vertical mode of a reference atmosphere, each mode is one linear equation
    // with a constant matrix (Robert 1969). Rotation stays inside the matrix.
    private void Overturn(Fields s)
    {
        double g=climate.Gravity,column=DryGas*280/climate.PressurePa,low=DryGas*Math.Log(1/.75),high=DryGas*Math.Log(2);
        for(int i=0;i<n;i++)
        {
            convergeLower[i]=convergeUpper[i]=0;
            modeA[i]=column*s.Pressure[i]+low*s.Air[i];modeB[i]=column*s.Pressure[i]+high*(s.Air[i]+s.Upper[i]);
        }
        // The wind in balance with the pressure is far larger than what remains. It is taken from the slopes at the faces,
        // where it gathers no air by construction, and only the remainder is averaged between the cells.
        for(int i=0;i<n;i++)
        {
            double lE=0,lN=0,uE=0,uN=0,b=balance[i];
            for(int k=0;k<4;k++)
            {
                int j=neighbors[i][k];double l=modeA[j]-modeA[i],u=modeB[j]-modeB[i];
                lE+=gradientE[i][k]*l;lN+=gradientN[i][k]*l;uE+=gradientE[i][k]*u;uN+=gradientN[i][k]*u;
            }
            (e1[i],n1[i])=Momentum(s.East[i]+b*lN,s.North[i]-b*lE,0,0,coriolis[i],1.5*rub[i]);
            (e2[i],n2[i])=Momentum(s.UpperEast[i]+b*uN,s.UpperNorth[i]-b*uE,0,0,coriolis[i],0);
        }
        for(int f=0;f<faces.Length;f++) { flowLower[f]=Across(faces[f],e1,n1);flowUpper[f]=Across(faces[f],e2,n2); }
        Push(modeA,flowLower,downLower,turnLower);Push(modeB,flowUpper,downUpper,turnUpper);
        for(int f=0;f<faces.Length;f++)
        {
            var x=faces[f];int a=x.A,b=x.B;
            double lower=flowLower[f],upper=flowUpper[f];
            double carried=StepSeconds*x.Length*(s.Pressure[a]+s.Pressure[b])/(4*g);
            convergeLower[a]-=carried*lower;convergeLower[b]+=carried*lower;
            convergeUpper[a]-=carried*upper;convergeUpper[b]+=carried*upper;
        }
        var v=waves;
        for(int i=0;i<n;i++)
        {
            double c1=convergeLower[i],c2=convergeUpper[i];
            modeA[i]=v.A21*c1+(v.External-v.A11)*c2;modeB[i]=v.A21*c1+(v.Internal-v.A11)*c2;
        }
        Multiply(v.ExternalInverse,modeA,e1);Multiply(v.InternalInverse,modeB,n1);
        for(int i=0;i<n;i++)
        {
            double upper=(e1[i]-n1[i])/(v.External-v.Internal),lower=(e1[i]-(v.External-v.A11)*upper)/v.A21;
            modeA[i]=v.A11*lower+v.A12*upper;modeB[i]=v.A21*lower+v.A22*upper;
        }
        // The matrix moves the reference mass; scaling the wind keeps the gathered mass exactly as solved.
        Array.Clear(pushLower);Array.Clear(pushUpper);Push(modeA,pushLower,along,across);Push(modeB,pushUpper,along,across);
        for(int f=0;f<faces.Length;f++)
        {
            double scale=2*climate.PressurePa/(s.Pressure[faces[f].A]+s.Pressure[faces[f].B]);
            flowLower[f]+=scale*pushLower[f];flowUpper[f]+=scale*pushUpper[f];
        }
    }
    private static double Across(in Face x,double[] east,double[] north)=>
        .5*(east[x.A]*x.EastA+north[x.A]*x.NorthA+east[x.B]*x.EastB+north[x.B]*x.NorthB);

    // Flow that a geopotential field adds within one step: down the slope between the cells and, turned by rotation,
    // along the slope between the ends of the face. A uniform turn then gathers no air anywhere.
    private void Push(double[] potential,double[] flow,double[] down,double[] turn)
    {
        for(int c=0;c<corners.Length;c++)
        {
            double sum=0;
            foreach(int i in corners[c]) sum+=potential[i];
            cornerPotential[c]=sum/corners[c].Length;
        }
        for(int f=0;f<faces.Length;f++)
        {
            var x=faces[f];
            flow[f]+=.5*((down[x.A]+down[x.B])*(potential[x.A]-potential[x.B])/x.Distance+
                (turn[x.A]+turn[x.B])*(cornerPotential[x.End]-cornerPotential[x.Start])/x.Length);
        }
    }

    // Flow per unit slope after a step that starts from the balanced wind: down the slope and across it.
    private static (double Down,double Turn) Response(double d,double rot,double balanced)
    {
        double den=d*d+rot*rot;
        return ((StepSeconds*d-rot*balanced)/den,(StepSeconds*rot+d*balanced)/den);
    }

    private sealed record Waves(double A11,double A12,double A21,double A22,double External,double Internal,double[] ExternalInverse,double[] InternalInverse);
    private Waves waves=null!;
    private void PrepareWaves()
    {
        for(int i=0;i<n;i++)
        {
            rub[i]=Drag(7,0,.0013+.0027*share[i])*2*climate.Gravity/climate.PressurePa;
            double d1=1+StepSeconds*1.5*rub[i],d2=1,rot=StepSeconds*coriolis[i];
            // Balanced wind over the slope: 1/f, faded out near the equator where no balance exists.
            double f=coriolis[i],b=balance[i]=f/(f*f+4e-10);
            (downLower[i],turnLower[i])=Response(d1,rot,b);(downUpper[i],turnUpper[i])=Response(d2,rot,b);
            var (down1,turn1)=Response(d1,rot,0);var (down2,turn2)=Response(d2,rot,0);
            along[i]=.5*(down1+down2);across[i]=.5*(turn1+turn2);
        }
        // Geopotential of both levels after a mass gain of the lower (c1) and upper (c2) half: compression warms, lifting cools.
        double g=climate.Gravity,half=climate.PressurePa/(2*g);
        double column=DryGas*280/climate.PressurePa,low=DryGas*Math.Log(1/.75),high=DryGas*Math.Log(2);
        double gainLower=2*g*column+low*LowerLift/half,gainUpper=2*g*column+high*(LowerLift+UpperLift)/half;
        double liftLower=low*Overlay/(2*half),liftUpper=high*Overlay/half;
        double a11=(gainLower-liftLower)/2,a12=(gainLower+liftLower)/2,a21=(gainUpper-liftUpper)/2,a22=(gainUpper+liftUpper)/2;
        double middle=(a11+a22)/2,spread=Math.Sqrt(middle*middle-(a11*a22-a12*a21));
        // Mass gathered in every cell by the push of a unit potential in one cell.
        var gathered=new double[n*n];var unit=Buffer();var flow=new double[faces.Length];
        for(int j=0;j<n;j++)
        {
            Array.Clear(flow);unit[j]=1;Push(unit,flow,along,across);unit[j]=0;
            for(int f=0;f<faces.Length;f++)
            {
                double carried=StepSeconds*faces[f].Length*half*flow[f];
                gathered[faces[f].A*n+j]-=carried;gathered[faces[f].B*n+j]+=carried;
            }
        }
        double[] Inverse(double speed)
        {
            var m=new double[n*n];
            for(int k=0;k<m.Length;k++) m[k]=-speed*gathered[k];
            for(int i=0;i<n;i++) m[i*n+i]+=area[i];
            return Invert(m,n);
        }
        waves=new(a11,a12,a21,a22,middle+spread,middle-spread,Inverse(middle+spread),Inverse(middle-spread));
    }

    // Gauss-Jordan in place. The matrix is diagonally dominant or close to it, partial pivoting is not needed.
    private static double[] Invert(double[] m,int n)
    {
        for(int k=0;k<n;k++)
        {
            double pivot=1/m[k*n+k];m[k*n+k]=1;
            var row=m.AsSpan(k*n,n);
            for(int j=0;j<n;j++) row[j]*=pivot;
            for(int i=0;i<n;i++)
            {
                if(i==k) continue;
                double factor=m[i*n+k];m[i*n+k]=0;
                var other=m.AsSpan(i*n,n);
                for(int j=0;j<n;j++) other[j]-=factor*row[j];
            }
        }
        return m;
    }

    // Four fixed lanes give the same sum on every processor.
    private static void Multiply(double[] matrix,double[] vector,double[] result)
    {
        int n=vector.Length;ref double v=ref MemoryMarshal.GetArrayDataReference(vector);
        for(int i=0;i<n;i++)
        {
            ref double row=ref matrix[i*n];var sum=Vector256<double>.Zero;int j=0;
            for(;j<=n-4;j+=4) sum+=Vector256.LoadUnsafe(ref row,(nuint)j)*Vector256.LoadUnsafe(ref v,(nuint)j);
            double tail=0;
            for(;j<n;j++) tail+=Unsafe.Add(ref row,j)*Unsafe.Add(ref v,j);
            result[i]=Vector256.Sum(sum)+tail;
        }
    }

    // Paired face fluxes of air mass, dry static energy, vapour and momentum.
    private void Transport(Fields s)
    {
        double g=climate.Gravity;
        double busiest=0;
        for(int i=0;i<n;i++)
        {
            double aE=0,aN=0;mass[i]=0;
            for(int k=0;k<4;k++) { double a=s.Air[neighbors[i][k]]-s.Air[i];aE+=gradientE[i][k]*a;aN+=gradientN[i][k]*a; }
            // Storms mix in proportion to the temperature gradient that feeds them (Stone 1972), 51 K per radian on Earth.
            eddies[i]=mixing*Math.Clamp(Math.Sqrt(aE*aE+aN*aN)*metres/51,.1,3);
        }
        for(int f=0;f<faces.Length;f++)
        {
            var x=faces[f];double speed=Math.Max(Math.Abs(flowLower[f]),Math.Abs(flowUpper[f]));
            double eddy=.5*(eddies[x.A]+eddies[x.B])/x.Distance;
            double swept=StepSeconds*x.Length*(speed+eddy);
            mass[x.A]+=swept/area[x.A];mass[x.B]+=swept/area[x.B];
        }
        for(int i=0;i<n;i++)
        {
            busiest=Math.Max(busiest,mass[i]);
            var e=East[i];var u=North[i];int at=6*i;
            wind[at]=s.East[i]*e.X+s.North[i]*u.X;wind[at+1]=s.East[i]*e.Y+s.North[i]*u.Y;wind[at+2]=s.East[i]*e.Z+s.North[i]*u.Z;
            wind[at+3]=s.UpperEast[i]*e.X+s.UpperNorth[i]*u.X;wind[at+4]=s.UpperEast[i]*e.Y+s.UpperNorth[i]*u.Y;
            wind[at+5]=s.UpperEast[i]*e.Z+s.UpperNorth[i]*u.Z;
        }
        int parts=Math.Clamp((int)Math.Ceiling(busiest/.8),1,12);
        double dt=StepSeconds/parts;
        for(int part=0;part<parts;part++)
        {
            Array.Clear(tendencyA);Array.Clear(tendencyU);Array.Clear(tendencyW);Array.Clear(rhs);Array.Clear(mass);
            Array.Clear(windTendency);
            for(int f=0;f<faces.Length;f++)
            {
                var x=faces[f];int a=x.A,b=x.B;
                double m=(s.Pressure[a]+s.Pressure[b])/(4*g),width=dt*x.Length,eddy=.5*(eddies[a]+eddies[b])/x.Distance;
                double lower=flowLower[f],upper=flowUpper[f];
                // Centred flux with the diffusion that makes it second order in time (Lax and Wendroff 1960).
                double mixLower=eddy+.5*lower*lower*dt/x.Distance,mixUpper=eddy+.5*upper*upper*dt/x.Distance;
                double sa=s.Air[a]+LowerMean+LowerLift,sb=s.Air[b]+LowerMean+LowerLift;
                double ua=s.Upper[a]+UpperMean+UpperLift,ub=s.Upper[b]+UpperMean+UpperLift;
                double one=width*m*(lower*.5*(sa+sb)-mixLower*(sb-sa)),two=width*m*(upper*.5*(ua+ub)-mixUpper*(ub-ua));
                // Vapour never leaves a dry column: a steep front falls back to the upwind flux.
                double wa=s.Water[a],wb=s.Water[b],steep=Math.Abs(wb-wa)/Math.Max(1e-9,wa+wb);
                double wet=width*(lower*.5*(wa+wb)-Math.Max(mixLower,.5*Math.Abs(lower)*steep)*(wb-wa));
                tendencyA[a]-=one;tendencyA[b]+=one;tendencyU[a]-=two;tendencyU[b]+=two;tendencyW[a]-=wet;tendencyW[b]+=wet;
                for(int k=0;k<6;k++)
                {
                    double from=wind[6*a+k],to=wind[6*b+k];
                    // Storms move momentum up its gradient, that is the business of Storms(); here only the wind itself does.
                    double moved=width*m*(k<3?lower*.5*(from+to)-(mixLower-eddy)*(to-from):upper*.5*(from+to)-(mixUpper-eddy)*(to-from));
                    windTendency[6*a+k]-=moved;windTendency[6*b+k]+=moved;
                }
                rhs[a]-=width*m*lower;rhs[b]+=width*m*lower;mass[a]-=width*m*upper;mass[b]+=width*m*upper;
            }
            for(int i=0;i<n;i++)
            {
                // Air rises where the lower half gathers more than the upper one.
                double lower=rhs[i]/area[i],upper=mass[i]/area[i],rising=.5*(lower-upper);
                double old=s.Pressure[i]/(2*g),fresh=old+.5*(lower+upper);
                double exchange=rising*.5*(s.Air[i]+LowerMean+LowerLift+s.Upper[i]+UpperMean+UpperLift);
                s.Air[i]=(old*(s.Air[i]+LowerMean)+tendencyA[i]/area[i]-exchange)/fresh-LowerMean;
                s.Upper[i]=(old*(s.Upper[i]+UpperMean)+tendencyU[i]/area[i]+exchange)/fresh-UpperMean;
                s.Water[i]=Math.Max(0,s.Water[i]+tendencyW[i]/area[i]);
                for(int k=6*i;k<6*i+3;k++)
                {
                    double lifted=rising*.5*(wind[k]+wind[k+3]);
                    wind[k]=(old*wind[k]+windTendency[k]/area[i]-lifted)/fresh;
                    wind[k+3]=(old*wind[k+3]+windTendency[k+3]/area[i]+lifted)/fresh;
                }
                s.Pressure[i]=fresh*2*g;
            }
        }
        for(int i=0;i<n;i++)
        {
            var e=East[i];var u=North[i];int at=6*i;
            s.East[i]=wind[at]*e.X+wind[at+1]*e.Y+wind[at+2]*e.Z;s.North[i]=wind[at]*u.X+wind[at+1]*u.Y+wind[at+2]*u.Z;
            s.UpperEast[i]=wind[at+3]*e.X+wind[at+4]*e.Y+wind[at+5]*e.Z;s.UpperNorth[i]=wind[at+3]*u.X+wind[at+4]*u.Y+wind[at+5]*u.Z;
        }
    }

    private readonly Dir[] star=new Dir[6]; // where the sun stands in every hour of the step
    private void Columns(Fields s,long hour)
    {
        double g=climate.Gravity,lapse=Lapse(g),emitted=0,absorbed=0,total=0,seaGain=0;
        for(int k=0;k<6;k++) star[k]=land.SunAt(hour-5.5+k);
        for(int i=0;i<n;i++)
        {
            var p=Grid.Centers[i];double dry=share[i],wet=1-dry;
            double heat=s.Pressure[i]/(2*g)*AirHeat;var (east,north)=Near(s,i);
            // Sunlight, six hourly positions of the star.
            double thin=Math.Min(1,s.Ice[i]/.5),whiteness=s.Snow[i]/(s.Snow[i]+15);
            double openAlbedo=.07,iceAlbedo=Whiteness(s.Air[i],.65,.5),landAlbedo=.2+(Whiteness(s.Ground[i],.7,.45)-.2)*whiteness;
            double sunOpen=0,sunIce=0,sunLand=0,sunAir=0;
            for(int k=0;k<6;k++)
            {
                double sun=climate.SolarFlux*p.Dot(star[k])/6;
                if(sun<=0) continue;
                double reflected=cloud/(cloud+6*sun/climate.SolarFlux);
                var (open,airOpen)=Sunlight(reflected,AirAbsorption,openAlbedo);
                sunOpen+=sun*open;sunAir+=sun*airOpen*wet*(1-thin);
                if(thin>0) { var (ice,airIce)=Sunlight(reflected,AirAbsorption,iceAlbedo);sunIce+=sun*ice;sunAir+=sun*airIce*wet*thin; }
                if(dry>0) { var (soil,airSoil)=Sunlight(reflected,AirAbsorption,landAlbedo);sunLand+=sun*soil;sunAir+=sun*airSoil*dry; }
            }
            // Heat radiation down through the two halves of the air.
            var (tau1,tau2)=OpticalDepth(climate.Greenhouse,s.Pressure[i],g,s.Water[i]);
            double bottom=Planck(s.Air[i]),middle=Planck(s.Upper[i]),peak=Planck(s.Upper[i]-36);
            double downMiddle=Through(0,peak,middle,tau2),down=Through(downMiddle,middle,bottom,tau1);
            double up=0,sensible=0,evaporation=0,vapor=s.Water[i]/VaporMass;
            double seaEvaporation=0,landEvaporation=0;
            if(wet>0)
            {
                double drag=Drag(east,north,.0013);
                var open=Surface(s.Sea[i],s.Air[i],vapor,s.Pressure[i],drag*Calm(s.Air[i]-s.Sea[i],east,north),1,Vaporization,sunOpen+down,SeaHeat*SurfaceLayer/StepSeconds,0);
                double ice=s.Ice[i],opened=1-thin,water=opened*open.Storage;
                double emission=opened*open.Emission,warmth=opened*open.Sensible,vaporized=opened*open.Evaporation;
                if(thin>0)
                {
                    // Conducting slab without heat capacity (Semtner 1976). Heat drawn through it freezes water at its base.
                    double conductance=2.03*thin/ice,skin=Math.Min(0,s.Air[i]),surplus=0;
                    drag*=Calm(5,east,north);
                    var frozen=Surface(skin,s.Air[i],vapor,s.Pressure[i],drag,1,Vaporization+Fusion,sunIce+down,conductance,conductance*(Freezing-skin));
                    double surface=skin+frozen.Change;
                    if(surface>0)
                    {
                        surface=0;
                        frozen=Surface(0,s.Air[i],vapor,s.Pressure[i],drag,1,Vaporization+Fusion,sunIce+down,1e12,0);
                        surplus=sunIce+down-frozen.Emission-frozen.Sensible-(Vaporization+Fusion)*frozen.Evaporation+conductance*Freezing;
                    }
                    water-=thin*conductance*(Freezing-surface);
                    ice-=thin*StepSeconds*(surplus/IceMelt+frozen.Evaporation/917);
                    if(ice<0) { water-=ice*IceMelt/StepSeconds;ice=0; }
                    emission+=thin*frozen.Emission;warmth+=thin*frozen.Sensible;vaporized+=thin*frozen.Evaporation;
                }
                s.Sea[i]+=water*StepSeconds/(SeaHeat*SurfaceLayer);
                s.Ice[i]=ice;
                Freeze(s,i);
                up+=wet*emission;sensible+=wet*warmth;seaEvaporation=vaporized;evaporation+=wet*vaporized;
            }
            if(dry>0)
            {
                double local=s.Air[i]-lapse*height[i],pressure=s.Pressure[i]*Math.Exp(-height[i]/8000);
                double drag=Drag(east,north,.004)*Math.Exp(-height[i]/8000)*Calm(local-s.Ground[i],east,north),near=vapor*Math.Exp(-height[i]/VaporScale);
                double moist=whiteness+(1-whiteness)*Math.Min(1,s.Soil[i]/(.75*FieldCapacity));
                double fromSnow=whiteness>0?whiteness/moist:0,latent=Vaporization+fromSnow*Fusion;
                var soil=Surface(s.Ground[i],local,near,pressure,drag,moist,latent,sunLand+down,GroundHeat/StepSeconds,0);
                s.Ground[i]+=soil.Change;
                // Evaporation stops with the store; unspent heat stays in the ground.
                double lost=soil.Evaporation*StepSeconds,snowed=Math.Min(s.Snow[i],lost*fromSnow),wetted=Math.Min(s.Soil[i],lost*(1-fromSnow));
                s.Ground[i]+=(lost*latent-(snowed+wetted)*Vaporization-snowed*Fusion)/GroundHeat;
                s.Snow[i]-=snowed;s.Soil[i]-=wetted;landEvaporation=(snowed+wetted)/StepSeconds;
                if(s.Ground[i]>0 && s.Snow[i]>0)
                {
                    double melt=Math.Min(s.Snow[i],s.Ground[i]*GroundHeat/Fusion);
                    s.Snow[i]-=melt;s.Soil[i]+=melt;s.Ground[i]-=melt*Fusion/GroundHeat;
                }
                up+=dry*soil.Emission;sensible+=dry*soil.Sensible;evaporation+=dry*landEvaporation;
            }
            double upMiddle=Through(up,bottom,middle,tau1),top=Through(upMiddle,middle,peak,tau2);
            s.Air[i]+=StepSeconds*(up+downMiddle-upMiddle-down+sensible+.6*sunAir)/heat;
            s.Upper[i]+=StepSeconds*(upMiddle-downMiddle-top+.4*sunAir)/heat;
            s.Water[i]+=StepSeconds*evaporation;s.Evaporation[i]=evaporation*3600;
            Convect(s,i);
            // Rain falls when the broad column passes 85% relative humidity (Weaver et al. 2001).
            double limit=.85*VaporMass*Saturated(s.Air[i],s.Pressure[i]);
            double condensed=Math.Max(0,(s.Water[i]-limit)/(1+limit*SaturationSlope(s.Air[i])*Vaporization/heat));
            s.Water[i]-=condensed;s.Air[i]+=condensed*Vaporization/heat;
            s.Cloud[i]+=condensed;
            double rain=s.Cloud[i]*(1-Math.Exp(-6.0/4));
            s.Cloud[i]-=rain;s.Rain[i]=rain/6;
            if(wet>0)
            {
                if(s.Air[i]<0) { s.Air[i]+=wet*rain*Fusion/heat;s.Sea[i]-=rain*Fusion/(SeaHeat*SurfaceLayer);Freeze(s,i); }
                s.Salt[i]*=1+(seaEvaporation*StepSeconds-rain)/(SeaDensity*SurfaceLayer);
            }
            if(dry>0)
            {
                if(s.Air[i]-lapse*height[i]<0) { s.Snow[i]+=rain;s.Air[i]+=dry*rain*Fusion/heat; }
                else
                {
                    // Wetter ground passes more rain to the rivers (HBV, Bergstrom 1976).
                    double filled=Math.Min(1,s.Soil[i]/FieldCapacity),passed=rain*filled*filled;
                    s.Soil[i]+=rain-passed;s.Aquifer[i]+=passed;
                }
                if(s.Soil[i]>FieldCapacity) { s.Aquifer[i]+=s.Soil[i]-FieldCapacity;s.Soil[i]=FieldCapacity; }
                if(s.Snow[i]>1000)
                {
                    // Glaciers shed what the snowfield cannot hold. The heat that melts it is taken on the spot.
                    double calved=s.Snow[i]-1000;s.Snow[i]=1000;s.Aquifer[i]+=calved;s.Ground[i]-=calved*Fusion/GroundHeat;
                }
                double release=s.Aquifer[i]*(1-Math.Exp(-6.0/(24*30)));
                s.Aquifer[i]-=release;s.Release[i]=release/6;
                seaGain+=area[i]*dry*release;
            }
            Convect(s,i);
            seaGain+=area[i]*wet*(rain-seaEvaporation*StepSeconds);
            total+=area[i];emitted+=area[i]*top;
            absorbed+=area[i]*(sunAir+wet*((1-thin)*sunOpen+thin*sunIce)+dry*sunLand);
        }
        s.Absorbed=absorbed/total;s.Emitted=emitted/total;SeaGain=seaGain;
    }

    private static void Freeze(Fields s,int i)
    {
        double gap=(Freezing-s.Sea[i])*SeaHeat*SurfaceLayer/IceMelt; // positive: ice to form, m
        if(gap<=0 && s.Ice[i]<=0) return;
        double change=Math.Max(gap,-s.Ice[i]);
        s.Ice[i]+=change;s.Sea[i]+=change*IceMelt/(SeaHeat*SurfaceLayer);
    }

    // Moist convection keeps the column from being steeper than the saturated adiabat (Manabe, Smagorinsky and Strickler 1965).
    private static void Convect(Fields s,int i)
    {
        for(int k=0;k<2;k++)
        {
            double allowed=AdiabaticDrop(s.Air[i]),excess=s.Air[i]-s.Upper[i]-allowed;
            if(excess<=0) return;
            double slope=AdiabaticDrop(s.Air[i]+.5)-AdiabaticDrop(s.Air[i]-.5),moved=excess/(2-slope);
            s.Air[i]-=moved;s.Upper[i]+=moved;
        }
    }

    // Two-layer slab with Ekman flow above and its return below (Codron 2012), heat only.
    private void Ocean(Fields s)
    {
        const double friction=1e-5;
        for(int i=0;i<n;i++)
        {
            if(share[i]>=1) { s.CurrentE[i]=s.CurrentN[i]=0;continue; }
            var (east,north)=Near(s,i);
            double drag=Drag(east,north,.0013),x=drag*east,y=drag*north,f=coriolis[i],den=friction*friction+f*f;
            s.CurrentE[i]=(friction*x+f*y)/(den*SeaDensity*SurfaceLayer);
            s.CurrentN[i]=(friction*y-f*x)/(den*SeaDensity*SurfaceLayer);
            tendencyA[i]=tendencyU[i]=tendencyW[i]=rhs[i]=mass[i]=0;
        }
        double mixing=25000*SurfaceLayer/(SurfaceLayer+ThermoclineLayer);
        foreach(var x in faces)
        {
            if(x.Sea<=0) continue;
            int a=x.A,b=x.B;double width=StepSeconds*x.Length*x.Sea;
            double flow=.5*(s.CurrentE[a]*x.EastA+s.CurrentN[a]*x.NorthA+s.CurrentE[b]*x.EastB+s.CurrentN[b]*x.NorthB);
            double eddy=mixing/x.Distance,volume=width*SurfaceLayer*flow;
            double top=(flow>=0?s.Sea[a]:s.Sea[b])*volume-width*SurfaceLayer*eddy*(s.Sea[b]-s.Sea[a]);
            double under=-(flow>=0?s.Mid[b]:s.Mid[a])*volume-width*thermocline*eddy*(s.Mid[b]-s.Mid[a]);
            double deep=-width*abyss*eddy*(s.Deep[b]-s.Deep[a]);
            double salt=((flow>=0?s.Salt[a]:s.Salt[b])-35)*volume-width*SurfaceLayer*eddy*(s.Salt[b]-s.Salt[a]);
            tendencyA[a]-=top;tendencyA[b]+=top;tendencyU[a]-=under;tendencyU[b]+=under;tendencyW[a]-=salt;tendencyW[b]+=salt;
            rhs[a]-=volume;rhs[b]+=volume;mass[a]-=deep;mass[b]+=deep;
        }
        for(int i=0;i<n;i++)
        {
            if(share[i]>=1) continue;
            double surface=area[i]*(1-share[i]),sinking=rhs[i]/surface; // metres of water pressed down in the step
            double carried=sinking*(sinking>=0?s.Sea[i]:s.Mid[i]),brine=sinking*(sinking>=0?s.Salt[i]-35:0);
            // Turbulent mixing across the layers, 1e-4 m²/s (Munk 1966).
            double stir=1e-4*StepSeconds*(s.Sea[i]-s.Mid[i])/175,below=1e-4*StepSeconds*(s.Mid[i]-s.Deep[i])/1150;
            double fresh=1e-4*StepSeconds*(s.Salt[i]-35)/175;
            s.Sea[i]+=(tendencyA[i]/surface-carried-stir)/SurfaceLayer;
            s.Mid[i]+=(tendencyU[i]/surface+carried+stir-below)/thermocline;
            s.Deep[i]+=(mass[i]/surface+below)/abyss;
            s.Salt[i]+=(tendencyW[i]/surface-brine-fresh)/SurfaceLayer;
            // Dense water sinks: salt adds 0.76, warmth takes 0.2 kg/m³ per unit.
            if(.00076*(s.Salt[i]-35)-.0002*(s.Sea[i]-s.Mid[i])>0)
            {
                double mean=(SurfaceLayer*s.Sea[i]+thermocline*s.Mid[i])/(SurfaceLayer+thermocline);
                s.Sea[i]=s.Mid[i]=mean;s.Salt[i]=(SurfaceLayer*s.Salt[i]+thermocline*35)/(SurfaceLayer+thermocline);
            }
            if(s.Mid[i]<s.Deep[i]) s.Mid[i]=s.Deep[i]=(thermocline*s.Mid[i]+abyss*s.Deep[i])/(thermocline+abyss);
            Freeze(s,i);
        }
    }
}
