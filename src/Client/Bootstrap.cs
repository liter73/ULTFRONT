using System;
using Godot;
using Ultfront.Simulation;
using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;
using NVector3 = System.Numerics.Vector3;

namespace Ultfront.Client;

public partial class Bootstrap : Node3D
{
    public PrototypeConfig Config { get; private set; } = null!;
    public PlanetCamera Orbit { get; private set; } = null!;
    public PrototypeHud Hud { get; private set; } = null!;
    public CameraControls Controls { get; private set; } = null!;
    public ColonyView Colony { get; private set; } = null!;
    public Globe Globe { get; private set; } = null!;
    private ColonyHost _colonyHost = null!;
    private bool _dragging, _moved, _focused = true;
    private Vector2 _dragStart;
    private bool _testing;

    public override void _Ready()
    {
        _testing = Array.Exists(OS.GetCmdlineUserArgs(), arg => arg == "--prototype-test");
        Config = PrototypeConfig.Load();
        Controls = new CameraControls(_testing);
        // Colony simulation runs on its own worker; the view only reads snapshots and sends commands.
        _colonyHost = new ColonyHost(ColonyConfig.Parse(Godot.FileAccess.GetFileAsString(ColonyView.ConfigPath),
            Godot.FileAccess.GetFileAsString("res://config/economy-catalog.json")));
        Vector3 home = ColonyView.ToGodot(_colonyHost.Latest.World.Cities[0].Position);
        PrototypeWorld.Build(this, Config, home);
        Globe = new Globe(this, Config.Radius);
        Globe.Sync(_colonyHost.Latest.World,false);
        var camera = new Camera3D { Name = "OrbitCamera", Current = true };
        AddChild(camera);
        Orbit = new PlanetCamera(Config, camera, Globe);
        Orbit.Focus(home);
        Orbit.Update(1, ViewSize);
        var layer = new CanvasLayer { Name = "Interface" };
        AddChild(layer);
        Colony = new ColonyView();
        layer.AddChild(Colony);
        var shelf = ColonyView.OpenShelf(_testing);
        Colony.Build(this, _colonyHost, shelf);
        Hud = new PrototypeHud();
        layer.AddChild(Hud);
        Hud.Build(Controls);
        Hud.Opened += CancelDrag;
        Hud.UpdateInfo(0, Orbit.Camera.Position.Length() - Config.Radius);
        GD.Print($"ULTFRONT_BOOT_OK display={DisplayServer.GetName()} runtime={System.Environment.Version}");
        if (_testing) { CallDeferred(MethodName.StartChecks); return; }
        _colonyHost.Autosave(shelf, TimeSpan.FromMinutes(ColonyView.AutosaveMinutes));
        Colony.OfferSaves();
    }

    private Vector2 ViewSize => GetViewport().GetVisibleRect().Size;
    private bool OverUi => GetViewport().GuiGetHoveredControl() != null;
    private void CancelDrag() { _dragging = false; _moved = false; }
    public override void _Notification(int what)
    {
        if (what == NotificationApplicationFocusOut) { _focused = false; CancelDrag(); }
        if (what == NotificationApplicationFocusIn) _focused = true;
    }

    public override void _Input(InputEvent input)
    {
        if (Hud == null) return;
        if (GetViewport().GuiGetFocusOwner() is LineEdit && input is InputEventKey) return;
        if (Hud.CaptureBinding(input)) { GetViewport().SetInputAsHandled(); return; }
        if (input is InputEventKey { PhysicalKeycode: Key.Escape, Pressed: true, Echo: false })
        {
            if (Colony.Placing && !Hud.MenuOpen) Colony.CancelPlacement(); else Hud.ToggleMenu();
            CancelDrag(); GetViewport().SetInputAsHandled(); return;
        }
        // Release must be handled even over a menu; selecting there is forbidden.
        if (Controls.Matches(input, "drag_select") && Released(input) && _dragging)
        {
            _dragging = false;
            Vector2 point = input is InputEventMouseButton releasedMouse ? releasedMouse.Position : GetViewport().GetMousePosition();
            if (!_moved && !BlocksPointer(point) && !Hud.MenuOpen) SelectAt(point);
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _UnhandledInput(InputEvent input)
    {
        Vector2 mouse = input is InputEventMouse mouseEvent ? mouseEvent.Position : GetViewport().GetMousePosition();
        if (GetViewport().GuiGetFocusOwner() is LineEdit && input is InputEventKey) return;
        if (!_focused || Hud.MenuOpen || BlocksPointer(mouse)) return;
        if (Pressed(input))
        {
            if (Controls.Matches(input, "drag_select")) { _dragging = true; _moved = false; _dragStart = mouse; }
            else if (Controls.Matches(input, "command")) CommandAt(mouse);
            else if (Controls.Matches(input, "focus")) { Orbit.Focus(Colony.HomeDirection); CancelDrag(); }
            else if (Controls.Matches(input, "zoom_in")) Orbit.Zoom(-1, Controls.ZoomSensitivity, Controls.InvertZoom, ViewSize);
            else if (Controls.Matches(input, "zoom_out")) Orbit.Zoom(1, Controls.ZoomSensitivity, Controls.InvertZoom, ViewSize);
            else return;
            GetViewport().SetInputAsHandled();
        }
        if (input is InputEventMouseMotion motion && _dragging)
        {
            Vector2 travel = motion.Position - _dragStart;
            if (!_moved && travel.Length() < Config.DragThresholdPixels) return;
            Orbit.Drag(_moved ? motion.Relative : travel, Controls.RotationSensitivity, ViewSize);
            _moved = true;
            GetViewport().SetInputAsHandled();
        }
    }

    private bool BlocksPointer(Vector2 point) => Hud.BlocksPointer(point) || Colony.BlocksPointer(point);

    // While a build tool is active a click places; otherwise it selects the colony object under it (or clears the selection).
    public void SelectAt(Vector2 point)
    {
        if (Colony.Placing) Colony.PlaceAt(point); else Colony.SelectAt(point);
    }

    // Right click cancels a build tool; there are no movable units yet.
    public void CommandAt(Vector2 point)
    {
        if (Colony.Placing) Colony.CancelPlacement();
    }

    public override void _ExitTree() => _colonyHost?.Dispose();

    public override void _Process(double delta)
    {
        if (Config == null) return;
        if ((_focused || _testing) && !Hud.MenuOpen && !OverUi && GetViewport().GuiGetFocusOwner() is not LineEdit)
        {
            float tilt = (Controls.Held("tilt_up") ? 1 : 0) - (Controls.Held("tilt_down") ? 1 : 0);
            Orbit.ChangeTilt(tilt * (float)delta);
        }
        Orbit.Update(delta, ViewSize);
        Globe.Detail(Orbit.Normal,Orbit.Height);
        Hud.UpdateInfo(delta, Orbit.Camera.Position.Length() - Config.Radius);
    }

    public NVector3? SurfaceAt(Vector2 screen)
    {
        Vector3 from = Orbit.Camera.ProjectRayOrigin(screen), ray = Orbit.Camera.ProjectRayNormal(screen);
        double? hit = SphereMath.RayIntersection(ToNumerics(from), ToNumerics(ray), Config.Radius+20.1f);
        if (!hit.HasValue) return null;
        float t = from.Length()<=Config.Radius+20.1f ? 0f : (float)hit.Value;
        for (int i=0;i<80;i++)
        {
            var point = from+ray*t;
            float gap = point.Length()-Globe.RadiusAt(ColonyView.ToDir(point));
            if (Math.Abs(gap)<.001f) return ToNumerics(point.Normalized());
            if (point.Dot(ray)>=0) break;
            t += gap*.68f;
        }
        return null;
    }

    public Vector2? ProjectVisible(Vector3 point)
    {
        Camera3D camera = Orbit.Camera;
        if (camera.IsPositionBehind(point)) return null;
        Vector3 ray = point - camera.GlobalPosition;
        double? hit = SphereMath.RayIntersection(ToNumerics(camera.GlobalPosition), ToNumerics(ray), Config.Radius);
        if (hit.HasValue && hit.Value < ray.Length() - 0.12f) return null;
        Vector2 screen = camera.UnprojectPosition(point);
        return new Rect2(Vector2.Zero, ViewSize).HasPoint(screen) ? screen : null;
    }

    private void StartChecks() { var checks = new PrototypeChecks(); AddChild(checks); checks.Run(this); }
    private static bool Pressed(InputEvent input) => input is InputEventMouseButton { Pressed: true } or InputEventKey { Pressed: true, Echo: false };
    private static bool Released(InputEvent input) => input is InputEventMouseButton { Pressed: false } or InputEventKey { Pressed: false };
    public static NVector3 ToNumerics(Vector3 value) => new(value.X, value.Y, value.Z);
    public static Vector3 ToGodot(NVector3 value) => new(value.X, value.Y, value.Z);
}
