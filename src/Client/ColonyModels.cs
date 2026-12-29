using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

/// <summary>
/// Simplest 3D stand-ins for colony objects: box clusters for cities, a block with a chimney for plants, a tower for mines (one
/// more headframe per level), a translucent patch of plots for a basin and a flat ribbon for a magistral. Rebuilt only
/// when the set of objects changes; basin patches are built once per world.
/// </summary>
public sealed class ColonyModels
{
    private const float RoadLift = 0.03f, BasinLift = 0.015f, PlotLift = 0.025f;
    private readonly Node3D _root;
    private readonly float _radius;
    private readonly Globe _globe;
    public bool Minerals { set => _basins.Visible = value; }
    private readonly Dictionary<string, StandardMaterial3D> _materials = new();
    private BasinView[]? _lastBasins;
    private string _key = "";
    private string _basinKey = "";
    private readonly Node3D _basins;

    public ColonyModels(Bootstrap parent, float radius)
    {
        _root = new Node3D { Name = "ColonyModels" };
        parent.AddChild(_root);
        _basins = new Node3D { Name = "ColonyBasins" };
        parent.AddChild(_basins);
        _radius = radius;
        _globe = parent.Globe;
    }

    public int Count => _root.GetChildCount() + _basins.GetChildCount();
    public static readonly Dictionary<string, string> ResourceColors = new()
    {
        ["coal"] = "2e2e2e", ["iron"] = "b0533c", ["oil"] = "4a3b6b", ["copper"] = "d9822b", ["gold"] = "e8c547", ["tungsten"] = "8a8f99"
    };
    public static Color OwnerColor(Owner owner) => new(owner == Owner.State ? "6f8fb0" : "c9904a");

    public void Sync(ColonySnapshot s)
    {
        if (!ReferenceEquals(_lastBasins,s.Basins))
        {
            _lastBasins=s.Basins;
            _key=_basinKey="";
        }
        string key = Key(s);
        if (key == _key) return;
        _key = key;
        foreach (Node child in _root.GetChildren()) { _root.RemoveChild(child); child.QueueFree(); }
        SyncBasins(s);
        AddOwnedPlots(s);
        foreach (var r in s.Roads) _root.AddChild(Ribbon("Road", r.A, r.B, 0.35f, Mat("55585e")));
        foreach (var p in s.Projects) AddProject(p);
        foreach (var e in s.Enterprises) if (!e.InCity) AddEnterprise(e);
        foreach (var c in s.Cities) AddCity(c, s.Access.Single(a => a.CityId == c.Id));
    }

    private static string Key(ColonySnapshot s)
    {
        var b = new StringBuilder().Append(s.Atlas.Terrain.Seed);
        foreach (var a in s.Access) b.Append('s').Append(a.Level).Append(':').Append(a.Blocks);
        foreach (var c in s.Cities) b.Append('c').Append(c.Id).Append(':').Append(c.Population / 400).Append(':').Append(c.Tier);
        foreach (var e in s.Enterprises) if (!e.InCity) b.Append('e').Append(e.Id).Append(':').Append(e.Level);
        foreach (var p in s.Plots) if (p.Owner != Owner.State) b.Append('o').Append(p.Cell);
        foreach (var p in s.Projects) b.Append('p').Append(p.Id);
        foreach (var r in s.Roads) b.Append('r').Append(r.Id);
        return b.ToString();
    }

    /// <summary>Models are drawn larger than true scale so they read at strategy zoom; their spacing stays true.</summary>
    private const float ModelScale = 2.2f;

    private Node3D Anchor(string name, Dir at, float scale = ModelScale)
    {
        Vector3 normal = ColonyView.ToGodot(at);
        var node = new Node3D { Name = name, Basis = PrototypeWorld.SurfaceBasis(normal).Scaled(Vector3.One * scale), Position = _globe.Position(at) };
        _root.AddChild(node);
        return node;
    }

    private static void Add(Node3D parent, Mesh mesh, Vector3 offset, Material material) =>
        parent.AddChild(new MeshInstance3D { Mesh = mesh, Position = offset, MaterialOverride = material, Layers = 4 });
    private static void Box(Node3D parent, Vector3 size, Vector3 bottomCenter, Material material) =>
        Add(parent, new BoxMesh { Size = size }, bottomCenter + Vector3.Up * size.Y / 2, material);

    private StandardMaterial3D Mat(string color, float alpha = 1)
    {
        string key = color + alpha;
        if (_materials.TryGetValue(key, out var material)) return material;
        material = PrototypeWorld.Material(color);
        if (alpha < 1)
        {
            material.AlbedoColor = new Color(color) { A = alpha };
            material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        }
        _materials[key] = material;
        return material;
    }

    private static float Hash(long id, int i, int salt) => (float)((ulong)(id * 7919 + i * 104729 + salt * 1299709) * 2654435761UL % 1000) / 1000f;

    private void AddCity(CityView c, AccessView access)
    {
        var node = Anchor("City" + c.Id, c.Position);
        int count = (int)Math.Clamp(3 + c.Population / 600 + access.Blocks / 3, 3, 25);
        float grow = 1 + 0.25f * c.Tier;
        int side = (int)Math.Ceiling(Math.Sqrt(count));
        const float spacing = .78f;
        float length = side * spacing, widthRoad = .064f + .02f * access.Level;
        var paving = Mat(access.Level == 0 ? "907d62" : "64727a");
        for (int k = 0; k <= side; k++)
        {
            float offset = k * spacing - length / 2;
            Box(node, new Vector3(length, .025f, widthRoad), new Vector3(0, 0, offset), paving);
            Box(node, new Vector3(widthRoad, .026f, length), new Vector3(offset, 0, 0), paving);
        }
        for (int i = 0; i < count; i++)
        {
            float origin = (spacing - length) / 2;
            var at = new Vector3(origin + (i % side) * spacing, 0, origin + (i / side) * spacing);
            float width = 0.32f + 0.22f * Hash(c.Id, i, 1), height = (0.35f + 1.1f * Hash(c.Id, i, 2)) * grow;
            Box(node, new Vector3(width, height, width * (0.8f + 0.4f * Hash(c.Id, i, 3))), at, Mat(i % 3 == 0 ? "c9c2b2" : "e2ddd0"));
        }
        if (c.Capital) Box(node, new Vector3(0.45f, 2.4f * grow, 0.45f), Vector3.Zero, Mat("e0b35a"));
    }

    private void AddEnterprise(EnterpriseView e)
    {
        var node = Anchor("Enterprise" + e.Id, e.Position);
        var owner = Mat(e.Owner == Owner.State ? "6f8fb0" : "c9904a");
        if (e.Cell is not null)
        {
            Box(node, new Vector3(0.9f + 0.25f * e.Level, 0.14f, 0.9f + 0.25f * e.Level), Vector3.Zero, Mat("6d6a64"));
            for (int k = 0; k < e.Level; k++)
            {
                // The first headframe in the middle, one more around it per level.
                float angle = k * Mathf.Tau / Mathf.Max(1, e.Level - 1), distance = k == 0 ? 0 : 0.55f;
                var at = new Vector3(Mathf.Cos(angle) * distance, 0.14f, Mathf.Sin(angle) * distance);
                float height = k == 0 ? 1.7f : 1.1f;
                Box(node, new Vector3(0.22f, height, 0.22f), at, owner);
                Box(node, new Vector3(0.5f, 0.2f, 0.5f), at + Vector3.Up * height, owner);
            }
        }
        else if (e.Type == "farm")
        {
            Box(node, new Vector3(1.8f, 0.04f, 1.3f), Vector3.Zero, Mat("7fae4f"));
            Box(node, new Vector3(0.55f, 0.45f, 0.45f), new Vector3(-0.55f, 0.04f, -0.35f), owner);
        }
        else
        {
            Box(node, new Vector3(1.05f, 0.5f, 0.75f), Vector3.Zero, owner);
            Add(node, new CylinderMesh { TopRadius = 0.08f, BottomRadius = 0.11f, Height = 1.4f }, new Vector3(0.3f, 0.7f, 0.2f), Mat("5b5550"));
        }
    }

    /// <summary>Basins never change during a game: one translucent patch per basin (alternate plots slightly
    /// lighter so single plots read), with a darker outline along the basin edge.</summary>
    private void SyncBasins(ColonySnapshot s)
    {
        string key = s.Atlas.Terrain.Seed + "/" + s.GridSize + ":" + string.Join(",", s.Basins.Select(b => b.Id + "/" + b.Cells.Length));
        if (key == _basinKey) return;
        _basinKey = key;
        foreach (Node child in _basins.GetChildren()) { _basins.RemoveChild(child); child.QueueFree(); }
        var grid = new PlanetGrid(s.GridSize);
        var patch = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Roughness = 1
        };
        var outline = new StandardMaterial3D { VertexColorUseAsAlbedo = true, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
        foreach (var b in s.Basins)
        {
            var members = new HashSet<int>(b.Cells);
            Color color = new(ResourceColors.GetValueOrDefault(s.Goods[b.Good].Id, "888888"));
            var tool = new SurfaceTool();
            tool.Begin(Mesh.PrimitiveType.Triangles);
            var lines = new SurfaceTool();
            lines.Begin(Mesh.PrimitiveType.Lines);
            foreach (int cell in b.Cells)
            {
                var corners = grid.ParcelOutline(cell);
                FillParcel(tool,grid.Survey(cell),corners,color with { A=.44f },BasinLift);
                for(int k=0;k<corners.Length;k++)
                {
                    var a=corners[k];
                    var end=corners[(k+1)%corners.Length];
                    var outside=Geography.Between(grid.Survey(cell),Geography.Between(a,end,.5),1.01);
                    if(members.Contains(grid.ParcelAt(outside))) continue;
                    lines.SetColor(color.Lightened(.17f));
                    lines.AddVertex(_globe.Position(a,.065f));
                    lines.AddVertex(_globe.Position(end,.065f));
                }
            }
            _basins.AddChild(new MeshInstance3D { Name = "Basin" + b.Id, Mesh = tool.Commit(), MaterialOverride = patch, Layers = 4, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
            _basins.AddChild(new MeshInstance3D { Name = "BasinEdge" + b.Id, Mesh = lines.Commit(), MaterialOverride = outline, Layers = 4, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
        }
    }

    private void FillParcel(SurfaceTool tool, Dir center, Dir[] corners, Color color, float lift)
    {
        void Vertex(Dir at)
        {
            tool.SetColor(color);
            tool.SetNormal(ColonyView.ToGodot(at));
            tool.AddVertex(_globe.Position(at,lift+.035f));
        }
        for(int i=0;i<corners.Length;i++)
        {
            Vertex(center);
            Vertex(corners[i]);
            Vertex(corners[(i+1)%corners.Length]);
        }
    }

    /// <summary>Privately owned plots get a tint of the private owner colour on top of the basin.</summary>
    private void AddOwnedPlots(ColonySnapshot s)
    {
        var owned = s.Plots.Where(p => p.Owner != Owner.State).ToArray();
        if (owned.Length == 0) return;
        var grid = new PlanetGrid(s.GridSize);
        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        Color color = OwnerColor(Owner.Private) with { A = 0.6f };
        foreach (var p in owned) FillParcel(tool,grid.Survey(p.Cell),grid.ParcelOutline(p.Cell),color,PlotLift);
        var material = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true, Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled, Roughness = 1
        };
        _root.AddChild(new MeshInstance3D { Name = "PrivatePlots", Mesh = tool.Commit(), MaterialOverride = material, Layers = 4, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }

    private void AddProject(ProjectView p)
    {
        var scaffold = Mat("e7a04a", 0.45f);
        if (p.Kind == ProjectKind.Housing) return; // stands inside its city
        if (p.Kind == ProjectKind.Road) { _root.AddChild(Ribbon("RoadProject" + p.Id, p.Position, p.End, 0.3f, scaffold)); return; }
        var node = Anchor("Project" + p.Id, p.Position);
        Box(node, new Vector3(1.0f, 0.6f, 1.0f), Vector3.Zero, scaffold);
        foreach (var corner in new[] { new Vector3(-0.5f, 0, -0.5f), new Vector3(0.5f, 0, -0.5f), new Vector3(-0.5f, 0, 0.5f), new Vector3(0.5f, 0, 0.5f) })
            Box(node, new Vector3(0.05f, 0.9f, 0.05f), corner, Mat("8a6a3a"));
    }

    /// <summary>A flat strip along the great circle between two points, lifted just above the sphere.</summary>
    private MeshInstance3D Ribbon(string name, Dir from, Dir to, float width, Material material)
    {
        Vector3 a = ColonyView.ToGodot(from), b = ColonyView.ToGodot(to);
        float length = a.AngleTo(b) * _radius;
        int samples = Math.Clamp((int)(length / 0.6f), 2, 400);
        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        Vector3? prevLeft = null, prevRight = null;
        for (int i = 0; i <= samples; i++)
        {
            Vector3 n = a.Slerp(b, i / (float)samples).Normalized();
            Vector3 ahead = a.Slerp(b, Mathf.Min(1, (i + 1) / (float)samples)).Normalized() - a.Slerp(b, Mathf.Max(0, (i - 1) / (float)samples)).Normalized();
            Vector3 side = ahead.Cross(n).Normalized() * width / 2;
            Vector3 center = _globe.Position(ColonyView.ToDir(n),RoadLift);
            Vector3 left = center - side, right = center + side;
            if (prevLeft is Vector3 pl && prevRight is Vector3 pr)
                foreach (var v in new[] { pl, pr, right, pl, right, left }) { tool.SetNormal(v.Normalized()); tool.AddVertex(v); }
            prevLeft = left; prevRight = right;
        }
        return new MeshInstance3D { Name = name, Mesh = tool.Commit(), MaterialOverride = material, Layers = 4 };
    }
}
