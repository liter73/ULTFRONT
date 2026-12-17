using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

public sealed class Globe
{
    private readonly Node3D root;
    private readonly float radius;
    private Geography? source;
    private PlanetGrid grid = null!;
    private Vector3[][] faces = null!;
    private MeshInstance3D? overlay;
    private string boundaryKey = "";
    private int stride;
    public Dictionary<Biome,Dir> Examples { get; } = new();
    public int RiverSegments { get; private set; }
    private static readonly Color[] Colors = Array.ConvertAll(
        new[]{"164363","3d9dba","e0c88f","d4a967","b1ad62","82a557","326849","195945","39635c","9ea58b","88837c","e0ecf0"},s=>new Color(s));
    public static readonly string[] Names = ["Океан","Озеро","Побережье","Пустыня","Степь","Луг","Лес","Тропический лес","Тайга","Тундра","Высокогорье","Ледник"];
    public static Color RegionColor(long id) => Color.FromHsv((float)((id*.61803398875)%1),.63f,.99f);

    public Globe(Node3D parent, float r)
    {
        radius = r;
        root = new Node3D { Name = "Atlas" };
        parent.AddChild(root);
    }

    private static ArrayMesh MeshOf(Vector3[] points, Color[] colors, Vector3[] normals, int[] indices)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles,arrays);
        return mesh;
    }

    public void Sync(ColonySnapshot s, bool politics)
    {
        var atlas = s.Atlas;
        if (source != atlas.Terrain)
        {
            foreach(var child in root.GetChildren()) { root.RemoveChild(child); child.QueueFree(); }
            source = atlas.Terrain;
            grid = new PlanetGrid(s.GridSize);
            stride = grid.Size+1;
            faces = new Vector3[6][];
            BuildSurface(source);
            overlay = null;
            boundaryKey = "";
        }
        var key = string.Join(";",atlas.Districts.Select(d => $"{d.CityId}/{d.RegionId}/{d.Radius}")) +
            "|" + string.Join(";",atlas.Neighbors.Select(n=>n.Radius)) + politics;
        if (key == boundaryKey) return;
        boundaryKey = key;
        Borders(s,politics);
    }

    private static Color TerrainColor(TerrainSample s)
    {
        static float Blend(float value, float threshold, float width) =>
            Mathf.SmoothStep(0, 1, (value-threshold+width)/(2*width));
        static Color C(Biome b) => Colors[(int)b];
        if (s.Zone == Biome.Ocean)
            return C(Biome.Ocean).Lerp(new Color("3194a2"),Mathf.Exp(s.Elevation/530f));
        if (s.Zone == Biome.Lake) return C(Biome.Lake);
        float r=s.Moisture, t=s.Celsius, h=s.Elevation;
        var dry=C(Biome.Steppe).Lerp(C(Biome.Desert),Blend(t,18,3)*(1-Blend(r,23,6)));
        var wet=C(Biome.Forest).Lerp(C(Biome.Rainforest),Blend(t,23,3)*Blend(r,72,6));
        var color=dry.Lerp(C(Biome.Meadow),Blend(r,40,7)).Lerp(wet,Blend(r,58,8));
        color=C(Biome.Taiga).Lerp(color,Blend(t,8,3));
        color=C(Biome.Tundra).Lerp(color,Blend(t,0,3));
        color=C(Biome.Coast).Lerp(color,Blend(h,70,65)).Lerp(C(Biome.Alpine),Blend(h,2200,320));
        return color.Lerp(C(Biome.Ice),Math.Max(1-Blend(t,-10,3),Blend(h,3700,320)));
    }

    private void BuildSurface(Geography land)
    {
        int n = grid.Size;
        int[] indices = new int[n*n*6];
        for (int j=0;j<n;j++)
        for (int i=0;i<n;i++)
        {
            int k = j*stride+i, t = (j*n+i)*6;
            indices[t]=k; indices[t+1]=k+stride+1; indices[t+2]=k+1;
            indices[t+3]=k; indices[t+4]=k+stride; indices[t+5]=k+stride+1;
        }
        var normals = new Vector3[6][];
        var colors = new Color[6][];
        Parallel.For(0,6,f =>
        {
            var v = faces[f] = new Vector3[stride*stride];
            var col = colors[f] = new Color[v.Length];
            var normal = normals[f] = new Vector3[v.Length];
            for (int j=0;j<=n;j++)
            for (int i=0;i<=n;i++)
            {
                int k=j*stride+i;
                var dir = grid.Point(f,i,j);
                var sample = land.At(dir);
                float rise = Math.Clamp(sample.Elevation*.00135f,0,5.25f);
                v[k]=ColonyView.ToGodot(dir)*(radius+rise);
                col[k]=TerrainColor(sample);
            }
            for (int j=0;j<=n;j++)
            for (int i=0;i<=n;i++)
            {
                int k=j*stride+i;
                Vector3 dx=v[k+(i<n?1:0)]-v[k-(i>0?1:0)];
                Vector3 dy=v[k+(j<n?stride:0)]-v[k-(j>0?stride:0)];
                normal[k]=dx.Cross(dy).Normalized();
            }
        });
        // Share lighting across duplicate vertices on the six face boundaries.
        var edges = new Dictionary<Vector3,Vector3>();
        for (int pass=0; pass<2; pass++)
        for (int f=0; f<6; f++)
        for (int j=0; j<=n; j++)
        for (int i=0; i<=n; i+=(j==0 || j==n ? 1 : n))
        {
            int k=j*stride+i;
            var key=faces[f][k];
            if (pass==0) edges[key]=edges.GetValueOrDefault(key)+normals[f][k];
            else normals[f][k]=edges[key].Normalized();
        }
        var mat = new ShaderMaterial { Shader = GD.Load<Shader>("res://src/Client/Landscape.gdshader") };
        for(int f=0;f<6;f++)
            root.AddChild(new MeshInstance3D { Name="Continent"+f, Mesh=MeshOf(faces[f],colors[f],normals[f],indices), MaterialOverride=mat });
        Rivers(land);
        Vegetation(land);
    }

    // Ray against the two triangles of the exact cube cell used for rendering.
    public float RadiusAt(Dir dir)
    {
        var (face,i,j)=grid.Decompose(grid.CellOf(dir));
        var vertices=faces[face];
        int k=j*stride+i;
        var a=vertices[k]; var c=vertices[k+stride+1];
        var d=ColonyView.ToGodot(dir);
        var side=a.Cross(c);
        var b=vertices[side.Dot(d)*side.Dot(vertices[k+1]) >= 0 ? k+1 : k+stride];
        var normal=(b-a).Cross(c-a);
        return normal.Dot(a)/normal.Dot(d);
    }

    public Vector3 Position(Dir at,float lift=0) => ColonyView.ToGodot(at)*(RadiusAt(at)+lift);

    // Accumulate runoff on the same cubed sphere, with a strictly downhill edge per cell.
    // Local depressions end a stream. No wrap seam at the face boundaries.
    private void Rivers(Geography land)
    {
        Examples.Clear();
        int n=grid.CellCount;
        int[] height=new int[n], flow=new int[n];
        var centers=new Dir[n];
        Parallel.For(0,n,i=>{
            centers[i]=grid.Survey(i);
            var sample=land.At(centers[i]);
            height[i]=sample.Water ? -10000 : sample.Elevation;
            flow[i]=sample.Moisture;
        });
        var tool=new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        RiverSegments=0;
        var downstream=new int[n];
        Array.Fill(downstream,-1);
        foreach(int i in Enumerable.Range(0,n).OrderByDescending(i=>height[i]))
        {
            if(height[i]<0) break;
            int dest=i;
            double steepest=0;
            var (face,x,y)=grid.Decompose(i);
            for(int dy=-1;dy<=1;dy++)
            for(int dx=-1;dx<=1;dx++)
            {
                if(dx==0 && dy==0) continue;
                int u=x+dx, v=y+dy;
                int j=u>=0 && v>=0 && u<grid.Size && v<grid.Size
                    ? (face*grid.Size+v)*grid.Size+u
                    : grid.CellOf(grid.Point(face,u+.5,v+.5));
                if(height[j]>=height[i]) continue;
                double slope=(height[i]-height[j])/Math.Sqrt(2-2*centers[i].Dot(centers[j]));
                if(slope>steepest) { steepest=slope; dest=j; }
            }
            if(dest==i) continue;
            flow[dest]+=flow[i];
            if(flow[i]<1150) continue;
            downstream[i]=dest;
        }
        // Round bends between successive edge midpoints and drape each short reach over the mesh.
        var tributary = new bool[n];
        foreach (int d in downstream) if (d>=0) tributary[d]=true;
        for(int i=0;i<n;i++)
        {
            int dest=downstream[i];
            if (dest<0) continue;
            var a=ColonyView.ToGodot(centers[i]);
            var b=ColonyView.ToGodot(centers[dest]);
            var mid=(a+b).Normalized();
            var end=downstream[dest]<0 ? b : (b+ColonyView.ToGodot(centers[downstream[dest]])).Normalized();
            float width=Math.Clamp(Mathf.Sqrt(flow[i])*.003f,.075f,.33f);
            var u=Position(ColonyView.ToDir(tributary[i] ? mid : a),.054f);
            var side=a.Cross(b).Normalized()*width;
            for(int step=tributary[i]?1:0;step<=6;step++)
            {
                float t=step/6f;
                var dir=mid.Lerp(b,t).Lerp(b.Lerp(end,t),t);
                var v=Position(ColonyView.ToDir(dir),.054f);
                var across=u.Cross(v).Normalized()*width;
                foreach(var point in new[]{u-side,u+side,v+across,u-side,v+across,v-across})
                {tool.SetNormal(point.Normalized()); tool.AddVertex(point);}
                side=across; u=v;
            }
            RiverSegments++;
        }
        if(RiverSegments>0) root.AddChild(new MeshInstance3D { Name="Rivers",Mesh=tool.Commit(),
            MaterialOverride=new StandardMaterial3D { AlbedoColor=new Color("398eac"),Roughness=.36f,
                CullMode=BaseMaterial3D.CullModeEnum.Disabled },CastShadow=GeometryInstance3D.ShadowCastingSetting.Off });
    }

    private void Vegetation(Geography terrain)
    {
        var trees = new List<Transform3D>();
        var random = new System.Random(unchecked((int)terrain.Seed));
        for (int cell=0;cell<grid.CellCount;cell++)
        {
            var (f,i,j)=grid.Decompose(cell);
            var zone=terrain.At(grid.Centers[cell]).Zone;
            Examples.TryAdd(zone,grid.Centers[cell]);
            if (random.NextSingle()>.35f) continue;
            double x=.25+.5*random.NextDouble(), y=.25+.5*random.NextDouble();
            int count=zone switch { Biome.Taiga or Biome.Forest or Biome.Rainforest => 11, Biome.Meadow => 2, _=>0 };
            for (int k=0;k<count;k++)
            {
                Dir p=grid.Point(f,i+x+.47*(random.NextDouble()-.5),j+y+.47*(random.NextDouble()-.5));
                float size=.36f+.48f*random.NextSingle();
                trees.Add(new Transform3D(PrototypeWorld.SurfaceBasis(ColonyView.ToGodot(p)).Scaled(Vector3.One*size),
                    Position(p,size*.44f)));
            }
        }
        var forest = new MultiMesh { TransformFormat=MultiMesh.TransformFormatEnum.Transform3D,
            Mesh=new CylinderMesh { TopRadius=0,BottomRadius=.36f,Height=1,RadialSegments=5,Rings=0,Material=PrototypeWorld.Material("276443") },
            InstanceCount=trees.Count };
        for(int i=0;i<trees.Count;i++) forest.SetInstanceTransform(i,trees[i]);
        root.AddChild(new MultiMeshInstance3D { Name="Forest", Multimesh=forest, VisibilityRangeEnd=635, CastShadow=GeometryInstance3D.ShadowCastingSetting.Off });
    }

    private void Borders(ColonySnapshot s,bool politics)
    {
        overlay?.QueueFree();
        var atlas=s.Atlas;
        var mesh = new SurfaceTool();
        mesh.Begin(Mesh.PrimitiveType.Triangles);
        int vertices=0;
        var sites = atlas.Districts.Select(d=>(d.Center,d.Radius,Owner:d.RegionId))
            .Concat(atlas.Neighbors.Select((n,i)=>(n.Center,n.Radius,Owner:-1L-i))).ToArray();
        long OwnerAt(Dir p)
        {
            if(atlas.Terrain.At(p).Water) return 0;
            var district=Atlas.DistrictAt(atlas.Districts,p,s.PlanetRadiusKm);
            if(district!=null) return district.RegionId;
            for(int i=0;i<atlas.Neighbors.Length;i++)
                if(atlas.Neighbors[i].Center.AngleTo(p)*s.PlanetRadiusKm<=atlas.Neighbors[i].Radius) return -1L-i;
            return 0;
        }
        Dir Crossing(Dir a,Dir b,long owner)
        {
            for(int step=0;step<12;step++)
            {
                var mid=Geography.Between(a,b,.5);
                if(OwnerAt(mid)==owner) a=mid; else b=mid;
            }
            return a;
        }
        void Triangle(Vector3 a,Vector3 b,Vector3 c,Color color)
        {
            mesh.SetColor(color);
            mesh.AddVertex(a);
            mesh.AddVertex(b);
            mesh.AddVertex(c);
            vertices+=3;
        }
        void Patch(Dir a,Dir b,Dir c,int depth)
        {
            Dir[] points=[a,b,c];
            long[] ids=[OwnerAt(a),OwnerAt(b),OwnerAt(c)];
            if(depth>0 && (ids[0]!=ids[1] || ids[0]!=ids[2]))
            {
                var ab=Geography.Between(a,b,.5);
                var bc=Geography.Between(b,c,.5);
                var ca=Geography.Between(c,a,.5);
                Patch(a,ab,ca,depth-1);
                Patch(ab,b,bc,depth-1);
                Patch(ca,bc,c,depth-1);
                Patch(ab,bc,ca,depth-1);
                return;
            }
            foreach(long id in ids.Distinct())
            {
                if(id==0) continue;
                Color color=id>0 ? RegionColor(id) : id==-1 ? new Color("ff8866") : new Color("d799ff");
                var fill=new List<Vector3>(4);
                var edge=new List<Vector3>(2);
                for(int k=0;k<3;k++)
                {
                    int next=(k+1)%3;
                    bool here=ids[k]==id;
                    if(here) fill.Add(Position(points[k],.06f));
                    if(here==(ids[next]==id)) continue;
                    Dir p=here ? Crossing(points[k],points[next],id) : Crossing(points[next],points[k],id);
                    fill.Add(Position(p,.06f));
                    edge.Add(Position(p,.12f));
                }
                if(politics)
                    for(int i=2;i<fill.Count;i++) Triangle(fill[0],fill[i-1],fill[i],color with { A=.43f });
                if(edge.Count!=2) continue;
                bool inner=id>0 && ids.Any(x=>x>0 && x!=id);
                if(inner && ids.Any(x=>x>id)) continue;
                var start=edge[0];
                var end=edge[1];
                var side=(end-start).Cross(start).Normalized()*(inner ? .145f : .26f);
                var line=inner ? new Color("ffe6a1") : id>0 ? new Color("4ff8de") : color;
                Triangle(start-side,start+side,end+side,line);
                Triangle(start-side,end+side,end-side,line);
            }
        }
        var visited=new HashSet<int>();
        foreach(var site in sites)
        {
            var pending=new Queue<int>();
            var seen=new HashSet<int>();
            pending.Enqueue(grid.CellOf(site.Center));
            while(pending.TryDequeue(out int cell))
            {
                if(!seen.Add(cell)) continue;
                if(grid.Center(cell).AngleTo(site.Center)>site.Radius/s.PlanetRadiusKm+3.0/grid.Size) continue;
                foreach(int next in grid.Neighbors(cell)) pending.Enqueue(next);
                if(!visited.Add(cell)) continue;
                var v=grid.Corners(cell);
                Patch(v[0],v[1],v[2],2);
                Patch(v[0],v[2],v[3],2);
            }
        }
        if(vertices==0) { overlay=null; return; }
        overlay=new MeshInstance3D { Name="Frontiers", Mesh=mesh.Commit(), CastShadow=GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride=new StandardMaterial3D { VertexColorUseAsAlbedo=true, Transparency=BaseMaterial3D.TransparencyEnum.Alpha,
                CullMode=BaseMaterial3D.CullModeEnum.Disabled, ShadingMode=BaseMaterial3D.ShadingModeEnum.Unshaded } };
        root.AddChild(overlay);
    }
}
