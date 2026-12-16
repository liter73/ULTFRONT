using System;
using Godot;

namespace Ultfront.Client;

public partial class PrototypeHud : Control
{
    private Label _status = null!;
    private Label _message = null!;
    private Label _bindingHint = null!;
    private PanelContainer _settings = null!;
    private Button _settingsButton = null!;
    private readonly Button[] _bindingButtons = new Button[CameraControls.Actions.Length];
    private CameraControls _controls = null!;
    public string? Rebinding { get; private set; }
    public bool MenuOpen => _settings.Visible;
    public event Action? Opened;
    private string _notice = "";
    private double _noticeTime;

    public void Build(CameraControls controls)
    {
        _controls = controls;
        Name = "Hud";
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        var hudPanel = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore, Theme = Font(11) };
        var background = new StyleBoxFlat { BgColor = new Color(0.05f, 0.08f, 0.11f, 0.75f), CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8, CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8, ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 4, ContentMarginBottom = 4 };
        hudPanel.AddThemeStyleboxOverride("panel", background);
        AddChild(hudPanel);
        // Compact camera help in the bottom-left corner; the colony interface owns the rest of the screen.
        hudPanel.SetAnchorsPreset(LayoutPreset.BottomLeft);
        hudPanel.GrowVertical = GrowDirection.Begin;
        hudPanel.OffsetLeft = 8; hudPanel.OffsetBottom = -8; hudPanel.OffsetTop = -8; hudPanel.OffsetRight = 454;
        var top = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        hudPanel.AddChild(top);
        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        top.AddChild(_status);
        _message = new Label { Modulate = new Color("f3cf8c") };
        top.AddChild(_message);
        foreach (Node child in top.GetChildren()) if (child is Control control) control.MouseFilter = MouseFilterEnum.Ignore;
        var settingsButton = new Button { Text = "Меню · Esc", CustomMinimumSize = new Vector2(120, 34), FocusMode = FocusModeEnum.None };
        _settingsButton = settingsButton;
        AddChild(settingsButton);
        settingsButton.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
        settingsButton.OffsetLeft = -138;
        settingsButton.OffsetRight = -8;
        settingsButton.OffsetTop = 6;
        settingsButton.OffsetBottom = 40;
        settingsButton.Pressed += ToggleMenu;
        _settings = new PanelContainer { Visible = false, Theme = Font(14) };
        AddChild(_settings);
        _settings.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
        _settings.OffsetLeft = -348;
        _settings.OffsetRight = -8;
        _settings.OffsetTop = 46;
        _settings.CustomMinimumSize = new Vector2(340, 0);
        var margin = new MarginContainer();
        foreach (string side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 14);
        _settings.AddChild(margin);
        var column = new VBoxContainer();
        margin.AddChild(column);
        column.AddChild(new Label { Text = "УПРАВЛЕНИЕ КАМЕРОЙ", Theme = Font(17) });
        column.AddChild(new Label { Text = "Нажми назначение, затем новую кнопку." });
        for (int i = 0; i < CameraControls.Actions.Length; i++)
        {
            string action = CameraControls.Actions[i];
            var button = new Button { CustomMinimumSize = new Vector2(0, 29), FocusMode = FocusModeEnum.None };
            button.Pressed += () => { Rebinding = action; _bindingHint.Text = "Нажми кнопку (Esc — отмена)."; };
            _bindingButtons[i] = button;
            column.AddChild(button);
        }
        AddSlider(column, "Чувствительность обзора", controls.RotationSensitivity,
            value => { controls.RotationSensitivity = value; controls.Save(); ShowWarning(); });
        AddSlider(column, "Скорость зума", controls.ZoomSensitivity,
            value => { controls.ZoomSensitivity = value; controls.Save(); ShowWarning(); });
        var invert = new CheckButton { Text = "Инверсия зума", ButtonPressed = controls.InvertZoom, FocusMode = FocusModeEnum.None };
        invert.Toggled += pressed => { controls.InvertZoom = pressed; controls.Save(); ShowWarning(); };
        column.AddChild(invert);
        var reset = new Button { Text = "Сбросить настройки", FocusMode = FocusModeEnum.None };
        reset.Pressed += () =>
        {
            Rebinding = null;
            controls.Defaults(); controls.Save(); RefreshBindings();
            foreach (Node child in column.GetChildren()) if (child is HSlider slider) slider.Value = 1;
            invert.ButtonPressed = false;
            _bindingHint.Text = "Стандартные настройки восстановлены.";
            ShowWarning();
        };
        column.AddChild(reset);
        _bindingHint = new Label { Text = "Сохраняется на этом компьютере.", AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(300, 38) };
        column.AddChild(_bindingHint);
        RefreshBindings();
        ShowWarning();
    }

    private void AddSlider(VBoxContainer column, string title, float initial, Action<float> changed)
    {
        var label = new Label { Text = $"{title}: {initial:0.0}" };
        column.AddChild(label);
        var slider = new HSlider { MinValue = 0.2, MaxValue = 3, Step = 0.1, Value = initial, CustomMinimumSize = new Vector2(0, 22), FocusMode = FocusModeEnum.None };
        slider.ValueChanged += value => { label.Text = $"{title}: {value:0.0}"; changed((float)value); };
        column.AddChild(slider);
    }

    // Use the event's position, not a potentially stale OS cursor/GUI hover state.
    public bool BlocksPointer(Vector2 point) => _settingsButton.GetGlobalRect().HasPoint(point) ||
        (MenuOpen && _settings.GetGlobalRect().HasPoint(point));

    public void ToggleMenu()
    {
        _settings.Visible = !_settings.Visible;
        Rebinding = null;
        if (MenuOpen) Opened?.Invoke();
    }

    public bool CaptureBinding(InputEvent input)
    {
        if (Rebinding == null) return false;
        if (input is InputEventKey { Pressed: true, PhysicalKeycode: Key.Escape })
        { Rebinding = null; _bindingHint.Text = "Назначение отменено."; return true; }
        if (input is InputEventKey { Pressed: true, Echo: false } or InputEventMouseButton { Pressed: true })
        {
            if (_controls.TryBind(Rebinding, input, out string message)) { Rebinding = null; RefreshBindings(); }
            _bindingHint.Text = _controls.Warning ?? message;
        }
        return true;
    }

    private void RefreshBindings()
    {
        for (int i = 0; i < _bindingButtons.Length; i++) _bindingButtons[i].Text = $"{CameraControls.Titles[i]}: {_controls.Label(CameraControls.Actions[i])}";
    }

    public void Notice(string message) { _notice = message; _noticeTime = 4; }
    private void ShowWarning() { if (_controls.Warning != null) Notice(_controls.Warning); }
    public void UpdateInfo(double delta, float height)
    {
        _noticeTime -= delta;
        _status.Text = $"{_controls.Label("drag_select")} выбор · {_controls.Label("command")} отмена · {_controls.Label("zoom_in")}/{_controls.Label("zoom_out")}\n" +
            $"{_controls.Label("tilt_up")}/{_controls.Label("tilt_down")} наклон · {_controls.Label("focus")} домой · " +
            $"Высота {height:0} ед.";
        _message.Text = _noticeTime > 0 ? _notice : "";
        _message.Visible = _noticeTime > 0;
    }

    private static Theme Font(int size) => new() { DefaultFontSize = size };
}
