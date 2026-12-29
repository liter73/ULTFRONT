using System;
using System.Diagnostics;
using InvalidDataException = System.IO.InvalidDataException;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Godot;
using Ultfront.Simulation;
using System.Linq;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

// Opt-in integration checks exercise the same input path and actual rendered scene as a player.
public partial class PrototypeChecks : Node
{
    private Bootstrap _app = null!;
    private int _count;
    public async void Run(Bootstrap app)
    {
        _app = app;
        try
        {
            await Frames(DisplayServer.GetName() == "headless" ? 3 : 45);
            CheckGraphics(app);
            Vector2 size = GetViewport().GetVisibleRect().Size;
            var orbit = app.Orbit;
            Vector3 original = orbit.Normal;
            Vector3 home = app.Colony.HomeDirection;
            await Screenshot("planet-near");

            // Rebind duplicate rejection, valid remap, held-wheel rejection, and serialization elsewhere.
            Check(!app.Controls.TryBind("focus", new InputEventKey { PhysicalKeycode = Key.Q }, out _), "Duplicate bindings rejected");
            Check(!app.Controls.TryBind("drag_select", new InputEventMouseButton { ButtonIndex = MouseButton.WheelUp }, out _), "Wheel cannot bind a held action");
            Check(app.Controls.TryBind("focus", new InputEventKey { PhysicalKeycode = Key.R }, out _), "Physical-key rebinding accepted");
            orbit.Drag(new Vector2(100, 70), 1, size);
            await SendKey(Key.R, true); await SendKey(Key.R, false);
            Check(orbit.Normal.Dot(home) > 0.9999f, "Remapped focus key returns the camera to the capital");
            app.Controls.Defaults();
            const string testSettings = "res://.local/controls-check.cfg";
            if (FileAccess.FileExists(testSettings)) DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(testSettings));
            var persisted = new CameraControls(false, testSettings) { RotationSensitivity = 2.1f, ZoomSensitivity = 0.7f, InvertZoom = true };
            Check(persisted.TryBind("focus", new InputEventKey { PhysicalKeycode = Key.R }, out _), "Binding saved to isolated test settings");
            if (!persisted.TryBind("tilt_up", new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton1 }, out _))
                throw new Exception("Side mouse button binding rejected");
            var loaded = new CameraControls(false, testSettings);
            Check(loaded.Matches(new InputEventKey { PhysicalKeycode = Key.R }, "focus") &&
                Math.Abs(loaded.RotationSensitivity - 2.1f) < 0.001f && loaded.InvertZoom && Math.Abs(loaded.ZoomSensitivity - 0.7f) < 0.001f,
                "Bindings and sensitivity survive settings reload");
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton1, Pressed = true });
            await Frames(2);
            bool sideHeld = loaded.Held("tilt_up");
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton1, Pressed = false });
            await Frames(2);
            Check(sideHeld && loaded.Matches(new InputEventMouseButton { ButtonIndex = MouseButton.Xbutton1 }, "tilt_up"),
                "Side mouse button remains bound and supports holding after reload");
            DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(testSettings));

            // Dragging from a point on the planet rotates the camera and never selects anything.
            app.Colony.ClearSelection();
            Vector2 grab = size / 2 + new Vector2(-160, 110);
            Vector3 beforeDrag = orbit.Normal;
            await Move(grab);
            await Button(grab, MouseButton.Left, true);
            await Move(grab + new Vector2(2, 0));
            Check(orbit.Normal.DistanceTo(beforeDrag) < 0.000001f, "Sub-threshold mouse motion does not drag camera");
            await Move(grab + new Vector2(120, 60));
            await Button(grab + new Vector2(120, 60), MouseButton.Left, false);
            Check(orbit.Normal.Dot(beforeDrag) < 0.9999f && app.Colony.SelectedKind == ColonyPick.None, "Drag rotates camera without selecting");

            float tilt = orbit.TargetTilt;
            await SendKey(Key.Q, true); await Frames(5); await SendKey(Key.Q, false);
            Check(orbit.TargetTilt > tilt, "Q increases surface tilt");
            await SendKey(Key.E, true); await Frames(8); await SendKey(Key.E, false);
            Check(orbit.TargetTilt < 0.03f, "E returns toward overhead view");

            await Move(new Vector2(500, 500));
            float oldZoom = orbit.TargetHeight;
            await Button(new Vector2(500, 500), MouseButton.WheelUp, true);
            await Button(new Vector2(500, 500), MouseButton.WheelUp, false);
            Check(orbit.TargetHeight < oldZoom, "Mouse wheel zooms in");
            app.Controls.InvertZoom = true;
            oldZoom = orbit.TargetHeight;
            await Button(new Vector2(500, 500), MouseButton.WheelUp, true);
            await Button(new Vector2(500, 500), MouseButton.WheelUp, false);
            Check(orbit.TargetHeight > oldZoom, "Zoom inversion works");
            app.Controls.InvertZoom = false;

            // Pole crossings: orthonormal transported frame, no world-up flip.
            for (int i = 0; i < 500; i++)
            {
                orbit.Drag(new Vector2(0, 14), 1, size); orbit.Update(0.1, size);
                CheckFrame(orbit);
            }
            Check(true, "Camera crosses poles with a finite orthonormal frame");
            orbit.Focus(home);
            orbit.Zoom(-1000, 1, false, size);
            orbit.ChangeTilt(10);
            for (int i = 0; i < 100; i++)
            {
                orbit.Drag(new Vector2(40, 10), 1, size); orbit.Update(0.2, size);
                CheckFrame(orbit);
                if (orbit.Camera.Position.Length() < app.Config.Radius + app.Config.CameraSafeAltitude - 0.01f) throw new Exception("Camera entered surface clearance");
            }
            Check(true, "Extreme zoom and tilt keep the camera above the safe altitude");
            await Screenshot("planet-close");
            orbit.Focus(home);
            orbit.Zoom(-2, 1, false, size); orbit.ChangeTilt(0.9f); orbit.Update(5, size);
            await Frames(5);
            await Screenshot("planet-landscape");
            await MeasureFrames("landscape");
            orbit.Focus(home);
            orbit.Zoom(1000, 1, false, size); orbit.Update(10, size);
            float angularRadius = Mathf.Asin(app.Config.Radius / orbit.Camera.Position.Length());
            float screenFraction = Mathf.Tan(angularRadius) / Mathf.Tan(Mathf.DegToRad(orbit.Camera.Fov / 2));
            Check(Math.Abs(screenFraction - app.Config.CameraMaxScreenFraction) < 0.005, "Farthest globe diameter matches the configured screen fraction");
            Check(app.ProjectVisible(-home * app.Config.Radius) == null, "Far-side markers are hidden by planet");
            await Screenshot("planet-overview");
            await MeasureFrames("overview");

            // Events over the controls button must not affect the world.
            oldZoom = orbit.TargetHeight;
            await Move(new Vector2(size.X - 100, 35));
            await Button(new Vector2(size.X - 100, 35), MouseButton.WheelUp, true);
            await Button(new Vector2(size.X - 100, 35), MouseButton.WheelUp, false); // A real wheel step is a press and a release.
            Check(orbit.TargetHeight == oldZoom, "Controls button blocks world zoom");
            Check(app.Hud.BlocksPointer(new Vector2(size.X - 100, 35)) && !app.Hud.BlocksPointer(size / 2),
                "UI hit testing uses event coordinates");

            // Menu suppresses gameplay input and cancels a pending drag.
            await SendKey(Key.Escape, true); await SendKey(Key.Escape, false);
            Check(app.Hud.MenuOpen, "Esc opens controls menu");
            oldZoom = orbit.TargetHeight;
            await Button(new Vector2(500, 500), MouseButton.WheelUp, true);
            await Button(new Vector2(500, 500), MouseButton.WheelUp, false);
            Check(orbit.TargetHeight == oldZoom, "Menu blocks world zoom");
            await Screenshot("planet-controls");
            await SendKey(Key.Escape, true); await SendKey(Key.Escape, false);
            await CheckColony(app, orbit, size);
            orbit.Focus(home);
            GD.Print($"PROTOTYPE CHECKS PASSED: {_count}");
            GetTree().Quit(0);
        }
        catch (Exception exception)
        {
            GD.PushError("PROTOTYPE CHECK FAILED: " + exception);
            GetTree().Quit(1);
        }
    }

    private void CheckGraphics(Bootstrap app)
    {
        var environment = app.GetNode<WorldEnvironment>("Lighting").Environment;
        Check(environment.Sky?.SkyMaterial is ProceduralSkyMaterial &&
            environment.AmbientLightSource == Godot.Environment.AmbientSource.Sky &&
            environment.ReflectedLightSource == Godot.Environment.ReflectionSource.Sky,
            "Sky supplies ambient lighting and reflections independently of background");
        Check(environment.TonemapMode == Godot.Environment.ToneMapper.Agx && environment.SsaoEnabled && environment.SsrEnabled &&
            environment.TonemapExposure == app.Config.Exposure,
            "AgX exposure, contact occlusion and screen-space reflections configured");
        Check(environment.SsilEnabled && environment.SsilIntensity == app.Config.IndirectLightIntensity &&
            environment.SsilRadius <= 3 && !environment.SdfgiEnabled && !environment.FogEnabled,
            "Subtle screen-space bounce without global GI or world-up fog");
        Vector3 home = app.Colony.HomeDirection;
        var sun = app.GetNode<DirectionalLight3D>("Sun");
        Check(sun.ShadowEnabled && sun.LightAngularDistance == app.Config.SunAngularDistance && sun.LightEnergy == app.Config.SunEnergy,
            "Sun uses configured energy and soft shadow angle");
        Basis lightFrame = PrototypeWorld.SurfaceBasis(home);
        Vector3 toSun = sun.Basis.Z;
        float elevation = Mathf.DegToRad(app.Config.SunElevationDegrees);
        float azimuth = Mathf.DegToRad(app.Config.SunAzimuthDegrees);
        Check(Math.Abs(toSun.Dot(home) - Mathf.Sin(elevation)) < 0.0001f &&
            Math.Abs(toSun.Dot(lightFrame.X) - Mathf.Cos(elevation) * Mathf.Cos(azimuth)) < 0.0001f &&
            Math.Abs(toSun.Dot(lightFrame.Z) - Mathf.Cos(elevation) * Mathf.Sin(azimuth)) < 0.0001f &&
            sun.DirectionalShadowMode == DirectionalLight3D.ShadowMode.Parallel4Splits && sun.DirectionalShadowBlendSplits,
            "Sun stands over the capital at the configured angles, with four blended shadow cascades");
        Action<PrototypeConfig>[] invalid =
        {
            c => c.SunEnergy = float.NaN, c => c.SunEnergy = 0,
            c => c.SunElevationDegrees = float.NaN, c => c.SunElevationDegrees = 0,
            c => c.SunAzimuthDegrees = float.PositiveInfinity, c => c.SunAzimuthDegrees = 361,
            c => c.SunAngularDistance = -1, c => c.SunAngularDistance = 6,
            c => c.AmbientEnergy = float.PositiveInfinity, c => c.AmbientEnergy = -0.1f,
            c => c.Exposure = float.NaN, c => c.Exposure = 0,
            c => c.IndirectLightIntensity = float.PositiveInfinity, c => c.IndirectLightIntensity = -1
        };
        foreach (var change in invalid)
        {
            var config = PrototypeConfig.Load();
            change(config);
            bool rejected = false;
            try { config.Validate(); } catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new Exception("Invalid graphics config accepted");
        }
        Check(true, $"Invalid and nonfinite lighting settings rejected ({invalid.Length} cases)");
        string text = FileAccess.GetFileAsString(PrototypeConfig.ConfigPath);
        bool Rejects(Action<JsonObject> edit)
        {
            var node = JsonNode.Parse(text)!.AsObject();
            edit(node);
            try { PrototypeConfig.Parse(node.ToJsonString()); return false; }
            catch (InvalidDataException) { return true; }
        }
        Check(PrototypeConfig.Parse(text).CameraSafeAltitude == app.Config.CameraSafeAltitude &&
            Rejects(o => o.Remove("SunAzimuthDegrees")) && Rejects(o => o.Remove("CameraSafeAltitude")) &&
            Rejects(o => o["SunAzimuthDegree"] = 30) && Rejects(o => o["TreeCount"] = 70) &&
            Rejects(o => o["CameraSafeAltitude"] = 9),
            "Missing, misspelled or unknown config parameters and a safe altitude above the closest zoom are rejected");
        var limits = PrototypeConfig.Load();
        limits.SunElevationDegrees = 10; limits.SunAzimuthDegrees = 0;
        limits.Exposure = 0.25f; limits.IndirectLightIntensity = 0;
        limits.Validate();
        limits.SunElevationDegrees = 80; limits.SunAzimuthDegrees = 360;
        limits.Exposure = 2; limits.IndirectLightIntensity = 2;
        limits.Validate();
        Check(true, "Lower and upper lighting parameter limits accepted");
        Check(ProjectSettings.GetSetting("rendering/lights_and_shadows/directional_shadow/size").AsInt32() == 4096 &&
            ProjectSettings.GetSetting("rendering/lights_and_shadows/directional_shadow/soft_shadow_filter_quality").AsInt32() ==
            (int)RenderingServer.ShadowQuality.SoftHigh,
            "Directional shadow atlas and PCSS filtering use intended quality");
        if (DisplayServer.GetName() != "headless")
        {
            string renderer = RenderingServer.GetCurrentRenderingMethod();
            GD.Print($"GRAPHICS renderer={renderer} driver={RenderingServer.GetCurrentRenderingDriverName()}");
            Check(renderer == "forward_plus", "Graphical run actually uses Forward+");
        }
    }

    private async Task CheckColony(Bootstrap app, PlanetCamera orbit, Vector2 size)
    {
        var view = app.Colony;
        var start = view.Latest.World;
        Check(start.Cities.Length == 1 && start.Hour == 0 && view.Latest.Speed == 0 && start.Enterprises.Length == 4,
            "Colony starts paused with one city and its state enterprises from config/colony.json");
        Check(start.Atlas.Regions.Length == 1 && start.Atlas.Neighbors.Length == 2, "Capital region and autonomous neighbors");
        var city = start.Cities[0];
        orbit.Focus(ColonyView.ToGodot(city.Position));
        orbit.Update(10, size);
        await Frames(4);
        Check(view.ModelCount >= start.Cities.Length + start.Enterprises.Length + 2 * start.Basins.Length,
            "Cities, enterprises and every basin (patch and outline) have 3D models");
        Vector2? marker = view.Point(city.Position);
        Check(marker.HasValue, "City icon is projected onto the visible planet");
        await Click(marker!.Value + new Vector2(2, 1), MouseButton.Left);
        Check(view.SelectedKind == ColonyPick.City && view.SelectedId == city.Id && view.SelectionTabCount == 6,
            "The capital panel includes the construction depot");
        Check(view.BlocksPointer(new Vector2(size.X - 60, size.Y / 2)) && view.BlocksPointer(new Vector2(size.X / 2, 20)) && !view.BlocksPointer(size / 2),
            "Colony panels block world input only over themselves");
        await Screenshot("colony-city");
        // The residents tab of the city: a click orders a new housing quarter.
        var residentsTab = view.BuildHomes.GetParent().GetParent<ScrollContainer>();
        residentsTab.GetParent<TabContainer>().CurrentTab = residentsTab.GetIndex();
        await Frames(2);
        residentsTab.EnsureControlVisible(view.BuildHomes);
        await Frames(2);
        await Screenshot("colony-city-residents");
        await Click(view.BuildHomes.GetGlobalRect().GetCenter(), MouseButton.Left);
        await Until(() => view.Latest.World.People.Cities[0].PlacesUnderConstruction > 0);
        Check(view.Latest.World.People.Cities[0].PlacesUnderConstruction > 0, "Click on the housing button starts a new quarter in the city");
        orbit.Zoom(-6, 1, false, size); orbit.ChangeTilt(0.8f); orbit.Update(10, size);
        await Frames(4);
        await Screenshot("colony-close");
        // A free plot of the coal basin next to the capital: a click opens the plot panel.
        var grid = new PlanetGrid(start.GridSize);
        var coalBasin = start.Basins.Where(b => start.Goods[b.Good].Id == "coal").OrderBy(b => b.Cells.Min(c => grid.Center(c).AngleTo(city.Position))).First();
        int freeCell = coalBasin.Cells.Where(c => start.Plot(c)!.EnterpriseId is null)
            .OrderByDescending(c => start.Enterprises.Min(e => grid.Survey(c).AngleTo(e.Position))).First();
        orbit.Focus(ColonyView.ToGodot(grid.Survey(freeCell))); orbit.Update(10, size);
        await Frames(4);
        Vector2? plotPoint = view.Point(grid.Survey(freeCell));
        Check(plotPoint.HasValue, "Basin plot is projected onto the visible planet");
        view.ClearSelection();
        await Click(plotPoint!.Value, MouseButton.Left);
        Check(view.SelectedKind == ColonyPick.Plot && view.SelectedId == freeCell && view.SelectionTabCount == 1,
            "Left click on a basin plot opens the plot panel");
        await Screenshot("colony-basin");
        orbit.Focus(ColonyView.ToGodot(city.Position)); orbit.Update(10, size);
        await Frames(3);

        // Found a colony with the build tool: click a free spot 80 km away.
        view.ClearSelection();
        view.StartTool(ColonyTool.City);
        Vector2 spot = view.Point(city.Position.Offset(2.2, 80 / start.PlanetRadiusKm)) ?? throw new Exception("Colony spot not visible");
        await Click(spot, MouseButton.Left);
        await Until(() => view.Latest.World.Projects.Any(p => p.Kind == ProjectKind.City));
        Check(!view.Placing && view.Latest.World.Projects.Any(p => p.Kind == ProjectKind.City), "Build tool click founds a new colony site: " + view.Feedback);

        // Magistral with two clicks: from the capital icon to the new site.
        view.StartTool(ColonyTool.Road);
        await Click(marker.Value, MouseButton.Left);
        await Click(spot, MouseButton.Left);
        await Until(() => view.Latest.World.Projects.Any(p => p.Kind == ProjectKind.Road));
        Check(view.Latest.World.Projects.Any(p => p.Kind == ProjectKind.Road), "Two clicks start a magistral between them: " + view.Feedback);

        view.StartTool(ColonyTool.Enterprise, "farm");
        await Click(size / 2 + new Vector2(30, 30), MouseButton.Right);
        Check(!view.Placing, "Right click cancels a build tool");
        await Frames(4);
        await Screenshot("colony-building");

        int projects = view.Latest.World.Projects.Length;
        var hour = await view.Host.Step();
        Check(hour.Hour == 1, "Manual step advances exactly one colony hour");
        string shelf = ProjectSettings.GlobalizePath("res://.local/saves-check");
        if (System.IO.Directory.Exists(shelf)) System.IO.Directory.Delete(shelf, true);
        view.ToggleSaves();
        view.SaveName.Text = "Проверка";
        view.SaveButton.EmitSignal(BaseButton.SignalName.Pressed);
        for (int i = 0; i < 120 && view.SaveRowCount == 0; i++) await Frames(1);
        Check(view.SavesOpen && view.SaveRowCount == 1, "A named save appears in the list");
        await Screenshot("colony-saves");
        await view.Host.Step(5);
        view.LoadButton(0).EmitSignal(BaseButton.SignalName.Pressed);
        for (int i = 0; i < 300 && view.SavesOpen; i++) await Frames(1);
        Check(!view.SavesOpen && view.Latest.World.Hour == 1 && view.Latest.World.Projects.Length == projects, "Colony save and load restore the same hour");
        view.ToggleSaves();
        await Frames(10);
        view.DeleteButton(0).EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(view.SaveRowCount == 1, "Deleting a save asks first");
        view.DeleteButton(0).EmitSignal(BaseButton.SignalName.Pressed);
        for (int i = 0; i < 120 && view.SaveRowCount > 0; i++) await Frames(1);
        Check(view.SaveRowCount == 0, "Confirmed deletion removes the save");
        view.ToggleSaves();
        long mineId = view.Latest.World.Enterprises.First(e => e.Cell is not null).Id;
        var upgrade = await view.Host.Send(w => w.UpgradeEnterprise(mineId));
        Check(upgrade.Ok && view.Latest.World.Enterprises.Single(e => e.Id == mineId).Upgrading, "Mine expansion command reaches the colony worker: " + upgrade.Message);
        long planId = view.Latest.World.Projects.Single(p => p.Kind == ProjectKind.Upgrade).Id;
        view.Select(ColonyPick.Project, planId);
        await Frames(2);
        view.GiveUpButton!.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(10);
        Check(!view.Latest.World.Projects.Single(p => p.Id == planId).Cancelled, "Cancelling a site asks first");
        await Screenshot("colony-cancel");
        view.GiveUpButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Until(() => view.Latest.World.Projects.All(p => p.Id != planId || p.Cancelled));
        Check(!view.Latest.World.Enterprises.Single(e => e.Id == mineId).Upgrading, "Confirmed cancelling stops the expansion: " + view.Feedback);
        view.Select(ColonyPick.Enterprise, mineId);
        await Frames(2);
        view.GiveUpButton.EmitSignal(BaseButton.SignalName.Pressed);
        view.GiveUpButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Until(() => view.Latest.World.Enterprises.Single(e => e.Id == mineId).Closing);
        Check(view.Latest.World.Projects.Any(p => p.Kind == ProjectKind.Demolition), "Pulling an enterprise down starts from its panel: " + view.Feedback);
        await Frames(20);
        await Screenshot("colony-demolition");
        view.ClearSelection();
        await Frames(3);

        // "Society" tab: eight categories that add up to the population; a click on a row shows that category; the open panel
        // is filled at once although the game is paused.
        await view.Host.Step(72);
        if (!view.StatePanelOpen) view.ToggleStatePanel();
        var societyScroll = view.SocietyBars.GetParent().GetParent<ScrollContainer>();
        societyScroll.GetParent<TabContainer>().CurrentTab = societyScroll.GetIndex();
        await Frames(3);
        var society = view.Latest.World.Society;
        Check(society.Categories.Length == 8 && society.Categories.Sum(c => c.Population) == view.Latest.World.Population &&
            society.Categories.Sum(c => c.PopulationPermille) == 1000 && society.Categories.Sum(c => c.InfluencePermille) == 1000,
            "Society tab shows eight categories that add up to the population and to 100%");
        var bars = view.SocietyBars.GetGlobalRect();
        await Click(bars.Position + new Vector2(bars.Size.X / 2, 34 * (int)SocialCategory.Precariat + 17), MouseButton.Left);
        Check(view.SocietyBars.Selected == (int)SocialCategory.Precariat && view.SocietyDetailText.StartsWith("ПРЕКАРИАТ") &&
            view.SelectedKind == ColonyPick.None, "Click on a society row shows that category without touching the map");
        Check(view.SocietyHistory.Points >= 3, "Society history chart has the recorded days");
        await Screenshot("colony-society");
        societyScroll.ScrollVertical = 330;
        await Frames(3);
        await Screenshot("colony-society-history");

        // "Residents" and "Laws": a click changes a law, and the changed law is locked for a while.
        var tabs = societyScroll.GetParent<TabContainer>();
        tabs.CurrentTab = societyScroll.GetIndex() + 1;
        await Frames(3);
        await Screenshot("colony-residents");
        tabs.CurrentTab = societyScroll.GetIndex() + 2;
        await Frames(3);
        int taxLevel = view.Latest.World.People.Policies[(int)PolicyKind.IncomeTax].Level;
        await Click(view.PolicyButton(PolicyKind.IncomeTax, taxLevel + 1).GetGlobalRect().GetCenter(), MouseButton.Left);
        await Until(() => view.Latest.World.People.Policies[(int)PolicyKind.IncomeTax].Level == taxLevel + 1);
        await Until(() => view.PolicyButton(PolicyKind.IncomeTax, taxLevel).Disabled);
        Check(view.Latest.World.People.Policies[(int)PolicyKind.IncomeTax].Level == taxLevel + 1 && view.PolicyButton(PolicyKind.IncomeTax, taxLevel).Disabled,
            "Click on a tax level passes the law and locks it for the waiting period");
        await Screenshot("colony-laws");

        // An open situation asks for a decision; a click on an answer closes the card.
        await view.Host.Send(w =>
        {
            w.State.Situations.Add(new Situation { Id = w.State.NextId++, Kind = SituationKind.MigrantShip, CityId = city.Id, StartHour = w.Hour, Deadline = w.Hour + 240, People = 120 });
            return new CommandResult(true, "");
        });
        await Until(() => view.SituationShown);
        await Frames(4);
        Check(view.SituationShown && view.SituationTitle.StartsWith("Корабль"), "A situation in the city shows its card with the possible answers");
        await Screenshot("colony-situation");
        long before = view.Latest.World.Population;
        await Click(view.SituationChoice(0).GetGlobalRect().GetCenter(), MouseButton.Left);
        await Until(() => !view.SituationShown);
        Check(!view.SituationShown && view.Latest.World.Population == before + 120, "Accepting the ship settles its people and closes the card");

        // "Finance" tab: every sector's day adds up from opening to closing money; a click on a sector row shows its flows.
        var financeScroll = view.FinanceRow(MoneySector.Government).GetParent().GetParent().GetParent<ScrollContainer>();
        financeScroll.GetParent<TabContainer>().CurrentTab = financeScroll.GetIndex();
        await Frames(3);
        var finance = view.Latest.World.Finance.Yesterday;
        Check(finance is not null && finance.Sectors.Length == 6 && finance.Sectors.All(x => x.Closing == x.Opening + x.In - x.Out) &&
            finance.Sectors.Sum(x => x.In) == finance.Sectors.Sum(x => x.Out) && finance.Sectors.Sum(x => x.Closing) == 0,
            "Finance journal: each sector's money reconciles and every credit received was paid by another sector");
        var row = view.FinanceRow(MoneySector.Government).GetGlobalRect();
        await Click(row.GetCenter(), MouseButton.Left);
        Check(view.FinanceSector == (int)MoneySector.Government && view.FinanceDetailText.StartsWith("КАЗНА") &&
            view.FinanceDetailText.Contains("подоходный налог") && view.FinanceCell(MoneySector.Government, 0) != "—" &&
            view.SelectedKind == ColonyPick.None, "Click on a finance row shows where the treasury's money came from");
        var exactPayment = view.Latest.World.Finance.Payments.BySector[(int)MoneySector.Government].FirstOrDefault();
        Check(exactPayment is not null && exactPayment.Debit.Debit == exactPayment.Credit.Credit &&
            view.FinancePaymentsText.Contains($"#{exactPayment.Id}") && view.FinancePaymentsText.Contains("Казна"),
            "Finance detail shows the actual identified cash payment and its participants");
        await Screenshot("colony-finance");
        financeScroll.ScrollVertical = 260;
        await Frames(3);
        await Screenshot("colony-finance-detail");
        financeScroll.ScrollVertical = (int)financeScroll.GetVScrollBar().MaxValue;
        await Frames(3);
        await Screenshot("colony-finance-payments");
        financeScroll.ScrollVertical = 0;
        await Frames(2);
        var month = view.FinanceWindowButton.GetGlobalRect();
        await Click(month.GetCenter(), MouseButton.Left);
        Check(view.FinanceWindowButton.ButtonPressed && view.FinanceDetailText.Contains("сутки 1–"),
            "Finance period switch shows the whole kept journal");
        view.ToggleStatePanel();
        await view.Host.Step(320);
        // Coal now competes for truck time. At this checkpoint all steel must have arrived.
        if (view.Latest.World.Projects.FirstOrDefault(p => p.Kind == ProjectKind.City) is { } building)
        {
            Check(building.SteelDeliveredKg == building.SteelRequiredKg, "Settlement construction has all its steel");
            await view.Host.Step(building.HoursLeft);
        }
        await Frames(3);
        view.OpenAtlas();
        orbit.Focus(view.HomeDirection);
        orbit.Zoom(3,1,false,size); orbit.Update(10,size);
        await Frames(5);
        Check(view.SelectionTabCount == 5, "Atlas includes the road network and the oil report");
        Check(view.Latest.World.Atlas.Regions.Length>=2,"Completed colony has its own region");
        await Screenshot("regions");
        var oilPage = view.FindChildren("*", "ScrollContainer", true, false).OfType<ScrollContainer>().Single(x => x.Name == "Нефть");
        var atlasTabs = oilPage.GetParent<TabContainer>();
        atlasTabs.CurrentTab = oilPage.GetIndex();
        await Frames(3);
        Check(oilPage.IsVisibleInTree() && oilPage.FindChildren("*", "Button", true, false).OfType<Button>()
            .Any(b => b.Text == "Подобрать участок"), "Oil report includes site survey");
        oilPage.FindChildren("*", "Button", true, false).OfType<Button>().Single(b => b.Text == "Подобрать участок")
            .EmitSignal(BaseButton.SignalName.Pressed);
        await Until(() => view.Latest.World.Oil.Site != null);
        Check(view.Latest.World.Oil.Site != null, "Survey returns a usable oil corridor");
        await Screenshot("colony-oil");
        oilPage.FindChildren("*", "Button", true, false).OfType<Button>().Single(b => b.Text == "Отчёт по нефти")
            .EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(oilPage.FindChildren("*", "Label", true, false).OfType<Label>()
            .Any(b => b.IsVisibleInTree() && b.Text.Contains("Выручка скважин")), "Oil report separates receipts and sales");
        await Screenshot("colony-oil-report");
        atlasTabs.CurrentTab = oilPage.GetIndex() - 1;
        await Frames(3);
        Check(view.FindChildren("*", "Button", true, false).OfType<Button>()
            .Any(b => b.IsVisibleInTree() && b.Text == "Пересчитать смету"), "Road estimates are available");
        await Screenshot("colony-lines");
        atlasTabs.CurrentTab = 0;
        await Click(view.Point(city.Position)!.Value,MouseButton.Left);
        Check(view.SelectedKind==ColonyPick.Area, "Political map selects district");
        await Screenshot("management");
        var apply = app.FindChildren("*","Button",true,false).OfType<Button>().First(b=>b.Text=="Применить");
        var transfer = app.FindChildren("*","SpinBox",true,false).OfType<SpinBox>().First(b=>b.IsVisibleInTree());
        transfer.Value = 12;
        await Click(apply.GetGlobalRect().GetCenter(),MouseButton.Left);
        await Until(()=>view.Latest.World.Atlas.Regions.Any(r=>r.DailyAid==12));
        Check(view.Latest.World.Atlas.Regions[0].DailyAid==12,"Apply button sends regional aid to simulation");
        await view.Host.Step(24);
        Check(view.Latest.World.Atlas.Regions[0].PaidYesterday==12000,"Aid reaches households at daily close");
        view.Select(ColonyPick.City, city.Id);
        await Frames(3);
        var truck = view.FindChildren("*", "Button", true, false).OfType<Button>().Single(b => b.Text.StartsWith("Купить грузовик"));
        var depotTab = truck.GetParent().GetParent<ScrollContainer>();
        depotTab.GetParent<TabContainer>().CurrentTab = depotTab.GetIndex();
        await Frames(3);
        truck.EmitSignal(BaseButton.SignalName.Pressed);
        Check(view.Latest.World.Fleet.Trucks == 0, "Buying the first truck requires confirmation");
        truck.EmitSignal(BaseButton.SignalName.Pressed);
        await Until(() => view.Latest.World.Fleet.Trucks == 1);
        Check(view.Latest.World.Fleet.StockKg > 0, "Depot received the expedition fuel");
        await Screenshot("colony-depot");
        var road = view.Latest.World.Roads.First();
        view.Select(ColonyPick.Road, road.Id);
        await Frames(3);
        var closeRoad = view.FindChildren("*", "Button", true, false).OfType<Button>().Single(b => b.Text == "Закрыть для новых рейсов");
        closeRoad.EmitSignal(BaseButton.SignalName.Pressed);
        await Until(() => view.Latest.World.Roads.Single(r => r.Id == road.Id).Access.Closed);
        Check(view.Latest.World.Roads.Single(r => r.Id == road.Id).Access.DetourHours != null, "Closing a road displays the detour");
        await Screenshot("colony-detour");
        view.ClearSelection();
        view.SetLayer(1);
        orbit.Zoom(10,1,false,size); orbit.Update(10,size);
        await Frames(4);
        await Screenshot("terrain");
        Check(app.Globe.RiverSegments>0 && app.Globe.Examples.Count==12,"Drainage and twelve landscape zones");
        orbit.Focus(ColonyView.ToGodot(app.Globe.Examples[Biome.Alpine]));
        orbit.ChangeTilt(.92f); orbit.Update(10,size);
        await Frames(4);
        await Screenshot("highlands");
    }

    // Commands run on the colony worker thread; wait in real time, since headless frames can be very short.
    private async Task Until(Func<bool> condition, double seconds = 5)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed.TotalSeconds < seconds) await Frames(1);
        await Frames(2);
    }

    private async Task MeasureFrames(string view)
    {
        if (DisplayServer.GetName() == "headless") return;
        await Frames(30);
        double[] samples = new double[90];
        var timer = Stopwatch.StartNew();
        double previous = timer.Elapsed.TotalMilliseconds;
        for (int i = 0; i < samples.Length; i++)
        {
            await Frames(1);
            double now = timer.Elapsed.TotalMilliseconds;
            samples[i] = now - previous;
            previous = now;
        }
        double total = 0;
        foreach (double sample in samples) total += sample;
        Array.Sort(samples);
        GD.Print($"FRAME SAMPLE view={view} viewport={GetViewport().GetVisibleRect().Size} frames={samples.Length} " +
            $"mean_ms={total / samples.Length:F2} p95_ms={samples[85]:F2} (wall time, includes VSync/OS; not GPU benchmark)");
    }

    private void Check(bool pass, string message)
    {
        if (!pass) throw new Exception(message);
        _count++; GD.Print("PASS: " + message);
    }
    private static void CheckFrame(PlanetCamera orbit)
    {
        if (!orbit.Camera.Position.IsFinite() || Math.Abs(orbit.Normal.Length() - 1) > 1e-5 ||
            Math.Abs(orbit.North.Length() - 1) > 1e-5 || Math.Abs(orbit.Normal.Dot(orbit.North)) > 1e-5)
            throw new Exception("Invalid camera frame");
    }
    private async Task Frames(int count) { for (int i = 0; i < count; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }
    private Vector2 _lastMouse;
    private async Task Move(Vector2 point)
    {
        // Synthetic checks must not depend on whether Windows gives the test window focus.
        _app.Notification((int)NotificationApplicationFocusIn);
        Vector2 prior = _lastMouse;
        _lastMouse = point;
        GetViewport().PushInput(new InputEventMouseMotion { Position = point, GlobalPosition = point, Relative = point - prior }, true);
        await Frames(2);
    }
    private async Task Button(Vector2 point, MouseButton button, bool pressed)
    {
        GetViewport().PushInput(new InputEventMouseButton { Position = point, GlobalPosition = point, ButtonIndex = button, Pressed = pressed }, true);
        await Frames(2);
    }
    private async Task Click(Vector2 point, MouseButton button) { await Move(point); await Button(point, button, true); await Button(point, button, false); }
    private async Task SendKey(Key key, bool pressed) { _app.Notification((int)NotificationApplicationFocusIn); Input.ParseInputEvent(new InputEventKey { PhysicalKeycode = key, Keycode = key, Pressed = pressed }); await Frames(2); }
    private async Task Screenshot(string name)
    {
        if (DisplayServer.GetName() == "headless") return;
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        string path = ProjectSettings.GlobalizePath($"res://.local/{name}.png");
        if (GetViewport().GetTexture().GetImage().SavePng(path) != Error.Ok) throw new Exception("Could not save screenshot " + path);
    }
}
