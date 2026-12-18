using System;
using System.Collections.Generic;

namespace Ultfront.Simulation.Colony;

public sealed partial class PlanetGrid
{
    // Stable save IDs index survey points. Ownership follows spherical distance to these points.
    public Dir Survey(int id)
    {
        var (face,i,j) = Decompose(id);
        static double Offset(uint value)
        {
            unchecked
            {
                value = (value ^ (value >> 16)) * 0x7feb352du;
                value = (value ^ (value >> 15)) * 0x846ca68bu;
                return .5 + .42 * (value / (double)uint.MaxValue - .5);
            }
        }
        return Point(face,i+Offset((uint)id),j+Offset((uint)id ^ 0xb3474321u));
    }

    internal IEnumerable<int> Nearby(int id)
    {
        var (face,i,j) = Decompose(id);
        for(int y=j-3;y<=j+3;y++)
        for(int x=i-3;x<=i+3;x++)
        {
            if(x>=0 && y>=0 && x<Size && y<Size)
                yield return (face*Size+y)*Size+x;
            else if(Size>=8)
                yield return CellOf(Point(face,x+.5,y+.5));
        }
        if(Size<8) for(int k=0;k<CellCount;k++) yield return k;
    }

    public int ParcelAt(Dir at)
    {
        int best=CellOf(at);
        double score=at.Dot(Survey(best));
        foreach(int id in Nearby(best))
        {
            double dot=at.Dot(Survey(id));
            if(dot>score || (dot==score && id<best)) { best=id; score=dot; }
        }
        return best;
    }

    // Clip a tangent patch by the great-circle bisectors of neighboring survey points.
    public Dir[] ParcelOutline(int id)
    {
        var site=Survey(id);
        double span=Math.Min(1.4,4.0/Size);
        var polygon=new List<Dir>();
        for(int k=0;k<4;k++) polygon.Add(site.Offset(k*Math.PI/2,span));
        var scratch=new List<Dir>();
        foreach(int other in Nearby(id))
        {
            if(other==id) continue;
            var q=Survey(other);
            var normal=new Dir(site.X-q.X,site.Y-q.Y,site.Z-q.Z);
            var a=polygon[^1];
            double da=normal.Dot(a);
            foreach(var b in polygon)
            {
                double db=normal.Dot(b);
                if((da<0)!=(db<0))
                {
                    double t=da/(da-db);
                    scratch.Add(new Dir(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t,a.Z+(b.Z-a.Z)*t).Normalized());
                }
                if(db>=0) scratch.Add(b);
                a=b; da=db;
            }
            (polygon,scratch)=(scratch,polygon);
            scratch.Clear();
        }
        return polygon.ToArray();
    }
}
