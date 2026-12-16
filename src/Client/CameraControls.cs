using System;
using System.Collections.Generic;
using Godot;

namespace Ultfront.Client;

public sealed class CameraControls
{
    public static readonly string[] Actions = { "drag_select", "command", "zoom_in", "zoom_out", "tilt_up", "tilt_down", "focus" };
    public static readonly string[] Titles = { "Обзор / выделение", "Отмена стройки", "Приблизить", "Отдалить", "Наклон к поверхности", "Вид сверху", "К столице" };
    private readonly Dictionary<string, string> _bindings = new();
    private readonly string _path;
    public float RotationSensitivity { get; set; } = 1;
    public float ZoomSensitivity { get; set; } = 1;
    public bool InvertZoom { get; set; }
    public string? Warning { get; private set; }

    private readonly bool _temporary;
    public CameraControls(bool temporary = false, string path = "user://controls.cfg")
    { _temporary = temporary; _path = path; Defaults(); if (!temporary) Load(); }

    public void Defaults()
    {
        string[] values = { "m:1", "m:2", "m:4", "m:5", $"k:{(long)Key.Q}", $"k:{(long)Key.E}", $"k:{(long)Key.F}" };
        for (int i = 0; i < Actions.Length; i++) _bindings[Actions[i]] = values[i];
        RotationSensitivity = ZoomSensitivity = 1;
        InvertZoom = false;
    }

    public bool Matches(InputEvent input, string action) => Encode(input) == _bindings[action];
    public bool Held(string action)
    {
        string value = _bindings[action];
        long code = long.Parse(value[2..]);
        return value.StartsWith("k:") ? Input.IsPhysicalKeyPressed((Key)code) :
            code is >= 1 and <= 9 and not (>= 4 and <= 7) && Input.IsMouseButtonPressed((MouseButton)code);
    }

    public bool TryBind(string action, InputEvent input, out string message)
    {
        string? encoded = Encode(input);
        if (encoded == null || input is InputEventKey { PhysicalKeycode: Key.Escape })
        { message = "Нажми клавишу или кнопку мыши; Esc отменяет назначение."; return false; }
        bool heldAction = action is "drag_select" or "tilt_up" or "tilt_down";
        if (heldAction && encoded is "m:4" or "m:5" or "m:6" or "m:7")
        { message = "Для удержания нужна клавиша или обычная кнопка мыши."; return false; }
        foreach (var pair in _bindings)
            if (pair.Key != action && pair.Value == encoded)
            { message = "Эта кнопка уже назначена другому действию."; return false; }
        _bindings[action] = encoded;
        message = "Назначение сохранено.";
        Save();
        return true;
    }

    public string Label(string action)
    {
        string value = _bindings[action];
        long code = long.Parse(value[2..]);
        if (value.StartsWith("k:")) return OS.GetKeycodeString((Key)code);
        return (MouseButton)code switch
        {
            MouseButton.Left => "ЛКМ", MouseButton.Right => "ПКМ", MouseButton.Middle => "СКМ",
            MouseButton.WheelUp => "Колесо вверх", MouseButton.WheelDown => "Колесо вниз",
            _ => $"Мышь {code}"
        };
    }

    public void Save()
    {
        if (_temporary) return;
        var file = new ConfigFile();
        foreach (var pair in _bindings) file.SetValue("bindings", pair.Key, pair.Value);
        file.SetValue("camera", "rotation", RotationSensitivity);
        file.SetValue("camera", "zoom", ZoomSensitivity);
        file.SetValue("camera", "invert", InvertZoom);
        Warning = file.Save(_path) == Error.Ok ? null : "Не удалось сохранить настройки управления.";
    }

    private void Load()
    {
        var file = new ConfigFile();
        Error error = file.Load(_path);
        if (error == Error.FileNotFound) return;
        if (error != Error.Ok) { Warning = "Настройки не прочитаны; используются стандартные."; return; }
        var seen = new HashSet<string>();
        foreach (string action in Actions)
        {
            string value = file.GetValue("bindings", action, _bindings[action]).AsString();
            bool held = action is "drag_select" or "tilt_up" or "tilt_down";
            if (!Valid(value) || !seen.Add(value) || (held && value is "m:4" or "m:5" or "m:6" or "m:7"))
            { Defaults(); Warning = "Некорректные назначения сброшены."; return; }
            _bindings[action] = value;
        }
        RotationSensitivity = SafeSensitivity(file.GetValue("camera", "rotation", 1).AsSingle());
        ZoomSensitivity = SafeSensitivity(file.GetValue("camera", "zoom", 1).AsSingle());
        InvertZoom = file.GetValue("camera", "invert", false).AsBool();
    }

    private static float SafeSensitivity(float value) => float.IsFinite(value) ? Mathf.Clamp(value, 0.2f, 3) : 1;
    private static bool Valid(string value) => value.Length > 2 && long.TryParse(value[2..], out long code) &&
        ((value.StartsWith("m:") && code >= 1 && code <= 9) ||
         (value.StartsWith("k:") && code > 0 && code != (long)Key.Escape && code <= 0x1ffffff));
    private static string? Encode(InputEvent input) => input switch
    {
        InputEventMouseButton mouse => $"m:{(long)mouse.ButtonIndex}",
        InputEventKey key when key.PhysicalKeycode != Key.None => $"k:{(long)key.PhysicalKeycode}",
        _ => null
    };
}
