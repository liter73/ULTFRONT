using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Ultfront.Simulation.Application;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

/// <summary>Panel with the saved games: named saves and autosaves.</summary>
public partial class ColonyView
{
    private SaveShelf _shelf = null!;
    private PanelContainer _savesPanel = null!;
    private VBoxContainer _saveRows = null!;
    private LineEdit _saveName = null!;
    private Button _saveButton = null!;

    public bool SavesOpen => _savesPanel.Visible;
    public int SaveRowCount => _saveRows.GetChildCount();
    public LineEdit SaveName => _saveName;
    public Button SaveButton => _saveButton;
    public Button LoadButton(int row) => _saveRows.GetChild(row).GetChild<Button>(1);
    public Button DeleteButton(int row) => _saveRows.GetChild(row).GetChild<Button>(2);

    /// <summary>Folder of the saves. The only save of earlier versions becomes the first one in it.</summary>
    public static SaveShelf OpenShelf(bool testing)
    {
        string folder = ProjectSettings.GlobalizePath(testing ? "res://.local/saves-check" : "user://saves");
        string former = ProjectSettings.GlobalizePath("user://colony-save.json");
        var shelf = new SaveShelf(folder);
        if (!testing && !Directory.Exists(folder) && File.Exists(former)) File.Copy(former, shelf.PathOf("Прежняя партия"));
        return shelf;
    }

    private void BuildSaves()
    {
        _savesPanel = Panel("ColonySaves", LayoutPreset.Center, -230, -190, 230, 160);
        _savesPanel.Visible = false;
        var column = new VBoxContainer();
        _savesPanel.AddChild(column);
        var header = new HBoxContainer();
        column.AddChild(header);
        header.AddChild(new Label { Text = "ПАРТИИ", SizeFlagsHorizontal = SizeFlags.ExpandFill });
        header.AddChild(MakeButton("✕", () => _savesPanel.Visible = false));
        var row = new HBoxContainer();
        column.AddChild(row);
        _saveName = new LineEdit { PlaceholderText = "Название сохранения", MaxLength = SaveShelf.LongestName, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _saveName.TextSubmitted += _ => Save();
        row.AddChild(_saveName);
        row.AddChild(_saveButton = MakeButton("Сохранить", Save, "Сохранение с тем же названием заменяется"));
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        column.AddChild(scroll);
        _saveRows = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        scroll.AddChild(_saveRows);
        var note = SmallText();
        note.Text = $"Автосохранение — раз в {AutosaveMinutes} минут игры, перед загрузкой другой партии и при выходе. Хранятся последние {SaveShelf.Autosaves}.";
        column.AddChild(note);
    }

    public const int AutosaveMinutes = 5;

    public void ToggleSaves()
    {
        _savesPanel.Visible = !_savesPanel.Visible;
        if (!_savesPanel.Visible) return;
        _saveName.Text = $"{Latest.World.Cities[0].Name}, день {Latest.World.Day}";
        ShowSaves();
    }

    /// <summary>Offers to continue when there is something to continue.</summary>
    public async void OfferSaves()
    {
        if ((await Task.Run(_shelf.List)).Count > 0 && !_savesPanel.Visible) ToggleSaves();
    }

    private async void ShowSaves()
    {
        IReadOnlyList<SaveSlot> saves;
        try { saves = await Task.Run(_shelf.List); }
        catch (Exception e) { Notice("Не удалось прочитать сохранения: " + e.Message); return; }
        foreach (var child in _saveRows.GetChildren()) { _saveRows.RemoveChild(child); child.QueueFree(); }
        foreach (var save in saves)
        {
            var row = new HBoxContainer();
            _saveRows.AddChild(row);
            string about = save.Problem ?? $"день {save.Hour / ColonyWorld.HoursPerDay + 1} · {N(save.Population)} жителей";
            row.AddChild(Text($"{save.Name}\n{about} · {save.Written:dd.MM.yyyy HH:mm}"));
            row.AddChild(MakeButton("Загрузить", () => Load(save)));
            row.GetChild<Button>(1).Disabled = save.Problem is not null;
            Button delete = null!;
            delete = MakeButton("Удалить", () => Delete(delete, save));
            row.AddChild(delete);
        }
    }

    private async void Save()
    {
        try
        {
            _saveName.ReleaseFocus();
            await _host.SaveAsync(_shelf.PathOf(_saveName.Text));
            Notice("Игра сохранена.");
            ShowSaves();
        }
        catch (Exception e) { Notice("Не удалось сохранить: " + e.Message); }
    }

    private async void Load(SaveSlot save)
    {
        try
        {
            await _host.LoadAsync(save.Path);
            CancelPlacement(); ClearSelection();
            _savesPanel.Visible = false;
            Notice("Сохранение загружено (пауза).");
        }
        catch (Exception e) { Notice("Не удалось загрузить: " + e.Message); }
    }

    // The first press asks, the second one deletes.
    private void Delete(Button button, SaveSlot save)
    {
        if (button.Text == "Удалить") { button.Text = "Точно?"; return; }
        try { _shelf.Delete(save); }
        catch (Exception e) { Notice("Не удалось удалить: " + e.Message); }
        ShowSaves();
    }
}
