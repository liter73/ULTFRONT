using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

public sealed partial class Globe
{
    private readonly Node3D root;
    private readonly float radius;
    private Geography? source;
    private PlanetGrid grid = null!;
    private Vector3[][] faces = null!;
    private MeshInstance3D? overlay;
    private string boundaryKey = "";
    private int stride;
    private const int WaterTextureWidth=512;
    private ImageTexture waterTexture=null!;
    private byte[] waterPixels=[];
    private int[] visibleReaches=[];
    private int[] reachPixels=[];
    private FluidFrame? activeFrame;
    private long waterHour=-1;
    private Vector2 WaterUv(int id)=>new((id%WaterTextureWidth+.5f)/WaterTextureWidth,
        (id/WaterTextureWidth+.5f)/(waterPixels.Length/(16*WaterTextureWidth)));
    private void UpdateWater(ColonySnapshot snapshot,bool initialize)
    {
        if(!initialize && waterHour==snapshot.Environment.Hour) return;
        waterHour=snapshot.Environment.Hour;
        activeFrame=snapshot.Environment;
        var net=snapshot.Atlas.Terrain.Waterways;
        if(initialize)
        {
            visibleReaches=Enumerable.Range(0,net.Next.Length).Where(net.Visible).ToArray();
            reachPixels=new int[net.Next.Length];
            for(int k=0;k<visibleReaches.Length;k++) reachPixels[visibleReaches[k]]=k;
            int rows=1+(visibleReaches.Length+net.Reservoirs.Length+PlanetFluid.Grid.CellCount)/WaterTextureWidth;
            waterPixels=new byte[rows*WaterTextureWidth*16];
        }
        var values=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(waterPixels.AsSpan());
        foreach(int i in visibleReaches)
        {
            var c=net.LiveChannel(i,snapshot.Hour,snapshot.Environment);
            var baseline=net.At(i,0);
            values[4*reachPixels[i]]=(float)Math.Clamp(Math.Pow(c.Flow/Math.Max(.0001,baseline.Flow),.25),.16,2.1);
            values[4*reachPixels[i]+1]=(float)Math.Clamp(c.Depth/Math.Max(.001,baseline.Depth),0,3);
        }
        for(int l=0;l<net.Reservoirs.Length;l++)
        {
            var lake=net.Reservoirs[l];
            values[4*(visibleReaches.Length+l)]=(float)(net.Stage(l,snapshot.Environment.LakeVolumes[l]).Level-net.Level[lake.Outlet]);
        }
        int weatherStart=visibleReaches.Length+net.Reservoirs.Length;
        for(int i=0;i<snapshot.Environment.Columns.Length;i++)
            values[4*(weatherStart+i)]=(float)snapshot.Environment.Columns[i].CloudKgM2;
        using var img=Image.CreateFromData(WaterTextureWidth,waterPixels.Length/(16*WaterTextureWidth),false,Image.Format.Rgbaf,waterPixels);
        if(initialize) waterTexture=ImageTexture.CreateFromImage(img);
        else waterTexture.Update(img);
    }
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

    private static ArrayMesh MeshOf(Vector3[] points, Color[] colors, Vector3[] normals, int[] indices,Vector2[]? uv=null,Vector2[]? uv2=null)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        if(uv!=null) arrays[(int)Mesh.ArrayType.TexUV]=uv;
        if(uv2!=null) arrays[(int)Mesh.ArrayType.TexUV2]=uv2;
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
            closeTerrain=null;patchVertices=null;
            source = atlas.Terrain;
            grid = new PlanetGrid(s.GridSize);
            stride = grid.Size+1;
            faces = new Vector3[6][];
            UpdateWater(s,true);
            BuildSurface(source);
            overlay = null;
            boundaryKey = "";
        }
        UpdateWater(s,false);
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
        var wet=C(Biome.Forest).Lerp(C(Biome.Rainforest),Blend(t,18,3)*Blend((float)s.AnnualRainMm,2000,300));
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
        var lakeUv=new Vector2[6][]; var lakeDepth=new Vector2[6][];
        Parallel.For(0,6,f =>
        {
            var v = faces[f] = new Vector3[stride*stride];
            var col = colors[f] = new Color[v.Length];
            var coords=lakeUv[f]=new Vector2[v.Length]; var depths=lakeDepth[f]=new Vector2[v.Length];
            var normal = normals[f] = new Vector3[v.Length];
            for (int j=0;j<=n;j++)
            for (int i=0;i<=n;i++)
            {
                int k=j*stride+i;
                var dir = grid.Point(f,i,j);
                var sample = land.At(dir);
                var net=land.Waterways;
                int cell=net.Grid.CellOf(dir),lake=net.LakeIds[cell];
                if(lake>=0)
                {
                    coords[k]=WaterUv(visibleReaches.Length+lake);
                    depths[k]=new Vector2(1,(float)(net.Level[cell]-land.Ground(dir)));
                }
                float rise = Math.Clamp(sample.Elevation*.0021f,0,20f);
                v[k]=ColonyView.ToGodot(dir)*(radius+rise);
                col[k]=TerrainColor(sample.Zone==Biome.Lake ? land.Raw(dir) : sample) with { A=Mathf.Clamp(.5f+sample.Elevation/512f,0,1) };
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
        groundMaterial=mat;
        mat.SetShaderParameter("hydrology",waterTexture);
        for(int f=0;f<6;f++)
            root.AddChild(new MeshInstance3D { Name="Continent"+f, Mesh=MeshOf(faces[f],colors[f],normals[f],indices,lakeUv[f],lakeDepth[f]), MaterialOverride=mat });
        Rivers(land);
        Vegetation(land);
        Clouds(land);
    }

    // Ray against the two triangles of the exact cube cell used for rendering.
    private float BaseRadius(Dir dir)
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

    // Each reach has two sloping banks, shallow margins and a recessed thalweg.
    private void Rivers(Geography land)
    {
        Examples.Clear();
        var net=land.Waterways;
        int reaches=Enumerable.Range(0,net.Next.Length).Count(net.Visible);
        var vertices=new Vector3[reaches*63];
        var normals=new Vector3[vertices.Length];
        var colors=new Color[vertices.Length];
        var uv=new Vector2[vertices.Length]; var uv2=new Vector2[vertices.Length];
        var indices=new int[reaches*288];
        int vertex=0,index=0;
        RiverSegments=0;
        var deep=new Color("144869");
        var margin=new Color("428f9e");
        var bank=new Color("938362");
        var grass=new Color("70804c");
        Color[] tint=[grass,bank,margin,deep,margin,bank,grass];
        float[] lateral=[-2,-1.34f,-1,0,1,1.34f,2];
        for(int i=0;i<net.Next.Length;i++)
        {
            int j=net.Next[i];
            if(!net.Visible(i)) continue;
            var a=net.Points[i]; var b=net.Points[j];
            var channel=net.At(i,0);
            float endWidth=net.Next[j]<0 ? (float)channel.Width : (float)net.At(j,0).Width;
            float scale=radius/(float)(1000*land.RadiusKm);
            float width=Mathf.Max(.014f,(float)channel.Width*scale*2.5f);
            float crest=(float)channel.Bank*.00135f;
            float depth=(float)channel.Depth*.00135f;

            const int steps=8;
            for(int step=0;step<=steps;step++)
            {
                double t=(double)step/steps;
                var dir=net.Reach(i,t);
                var center=ColonyView.ToGodot(dir);
                var side=ColonyView.ToGodot(net.Reach(i,t-.001).Cross(net.Reach(i,t+.001)).Normalized());
                for(int k=0;k<7;k++)
                {
                    float lift=k switch { 0 or 6=>.005f,1 or 5=>.035f+crest,3=>.035f-Math.Min(depth,.025f),_=>.035f };
                    var p=(center+side*(lateral[k]*Mathf.Lerp(width,Mathf.Max(.014f,endWidth*scale*2.5f),Mathf.SmoothStep(0,1,(float)t))/radius)).Normalized();
                    int v=vertex++;
                    vertices[v]=Position(ColonyView.ToDir(p),lift);
                    colors[v]=tint[k];
                    normals[v]=side;
                    uv[v]=WaterUv(reachPixels[i]);
                    uv2[v]=new Vector2(k is 0 or 6 ? 0 : (vertices[v]-Position(dir,lift)).Dot(side), k is 2 or 3 or 4 ? depth : 0);
                    if(step==0 || k==0) continue;
                    indices[index++]=v-8; indices[index++]=v-7; indices[index++]=v;
                    indices[index++]=v-8; indices[index++]=v; indices[index++]=v-1;
                }
            }
            RiverSegments++;
        }
        var riverMaterial=new ShaderMaterial { Shader=GD.Load<Shader>("res://src/Client/RiverWater.gdshader") };
        riverMaterial.SetShaderParameter("hydrology",waterTexture);
        if(RiverSegments>0) root.AddChild(new MeshInstance3D { Name="Rivers",Mesh=MeshOf(vertices,colors,normals,indices,uv,uv2),
            MaterialOverride=riverMaterial,CastShadow=GeometryInstance3D.ShadowCastingSetting.Off });
    }

    private void Clouds(Geography land)
    {
        var atmosphere=new PlanetGrid(18);
        var material=new ShaderMaterial { Shader=GD.Load<Shader>("res://src/Client/CloudCover.gdshader") };
        material.SetShaderParameter("hydrology",waterTexture);
        int start=visibleReaches.Length+land.Waterways.Reservoirs.Length;
        for(int face=0;face<6;face++)
        {
            var tool=new SurfaceTool(); tool.Begin(Mesh.PrimitiveType.Triangles);
            for(int y=0;y<atmosphere.Size;y++) for(int x=0;x<atmosphere.Size;x++)
            {
                void Vertex(int i,int j)
                {
                    var p=atmosphere.Point(face,i,j);var n=ColonyView.ToGodot(p);
                    tool.SetNormal(n);tool.SetUV(WaterUv(start+PlanetFluid.Grid.CellOf(p)));
                    tool.AddVertex(n*(radius+21));
                }
                Vertex(x,y);Vertex(x+1,y+1);Vertex(x+1,y);
                Vertex(x,y);Vertex(x,y+1);Vertex(x+1,y+1);
            }
            root.AddChild(new MeshInstance3D { Name="Weather"+face,Mesh=tool.Commit(),MaterialOverride=material,
                CastShadow=GeometryInstance3D.ShadowCastingSetting.Off });
        }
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
