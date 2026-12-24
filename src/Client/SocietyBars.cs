using System;
using Godot;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

/// <summary>
/// Eight rows, one per social category: a population-share bar and an influence-share bar on one 0–100% scale.
/// Clicking a row selects the category; hovering shows its exact shares. Category names live here, not in the simulation.
/// </summary>
public partial class SocietyBars : Control
{
    // Two series on the panel's dark surface (validated pair: population blue, influence orange); text stays in text inks.
    public static readonly Color PopulationColor = new("338ced"), InfluenceColor = new("e76624");
    public static readonly Color TextPrimary = new("efefef"), TextSecondary = new("9c9c9c"), Grid = new(1, 1, 1, 0.08f);
    public static readonly string[] Names =
        ["Элита", "Буржуазия", "Креативный класс", "Пролетариат", "Прекариат", "Социальный класс", "Силовой аппарат", "Армия"];
    private const float RowHeight = 34, BarHeight = 6, FontSize = 12;

    private SocietyView? _view;
    private int[] _mood = [];
    public int Selected { get; private set; } = (int)SocialCategory.Proletariat;
    public event Action<int>? SelectedChanged;

    public SocietyBars()
    {
        CustomMinimumSize = new Vector2(0, RowHeight * Names.Length);
        MouseFilter = MouseFilterEnum.Stop;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
    }

    public void Show(SocietyView view, int[] mood) { _view = view; _mood = mood; QueueRedraw(); }

    /// <summary>Selects a category as a click would (also used by the scene checks).</summary>
    public void Select(int category)
    {
        if (category < 0 || category >= Names.Length) return;
        Selected = category;
        QueueRedraw();
        SelectedChanged?.Invoke(category);
    }

    public static string Pct(int permille) => $"{permille / 10},{permille % 10}%";

    private int RowAt(Vector2 at) => at.Y < 0 ? -1 : (int)(at.Y / RowHeight);

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click)
        {
            Select(RowAt(click.Position));
            AcceptEvent();
        }
    }

    public override string _GetTooltip(Vector2 atPosition)
    {
        int row = RowAt(atPosition);
        if (_view is null || row < 0 || row >= Names.Length) return "";
        var c = _view.Categories[row];
        return $"{Names[row]}: {c.Population:#,0} чел.\nдоля населения {Pct(c.PopulationPermille)}\nдоля влияния {Pct(c.InfluencePermille)}" + (c.Population > 0 ? $"\nнастроение {_mood[row] / 10}%" : "");
    }

    public override void _Draw()
    {
        if (_view is null) return;
        var font = ThemeDB.FallbackFont;
        float width = Size.X;
        for (int k = 0; k < Names.Length; k++)
        {
            var c = _view.Categories[k];
            float top = k * RowHeight;
            if (k == Selected) DrawRect(new Rect2(0, top, width, RowHeight - 2), new Color(1, 1, 1, 0.07f));
            bool empty = c.Population == 0 && c.InfluencePermille == 0;
            var ink = empty ? TextSecondary : TextPrimary;
            DrawString(font, new Vector2(4, top + 13), Names[k], HorizontalAlignment.Left, width * 0.6f, (int)FontSize, ink);
            // Mood: a coloured dot and its number between the name and the shares.
            if (c.Population > 0)
            {
                DrawCircle(new Vector2(width * 0.52f, top + 9), 4, ColonyView.MoodColor(_mood[k]));
                DrawString(font, new Vector2(width * 0.52f + 8, top + 13), $"{_mood[k] / 10}", HorizontalAlignment.Left, -1, (int)FontSize, TextPrimary);
            }
            string values = empty ? "нет основы" : $"{Pct(c.PopulationPermille)} · {Pct(c.InfluencePermille)}";
            DrawString(font, new Vector2(0, top + 13), values, HorizontalAlignment.Right, width - 4, (int)FontSize, TextSecondary);
            // Recessive track, then the two bars anchored at the left edge.
            float barLeft = 4, barWidth = width - 8;
            DrawRect(new Rect2(barLeft, top + 17, barWidth, BarHeight * 2 + 2), Grid);
            DrawRect(new Rect2(barLeft, top + 17, barWidth * c.PopulationPermille / 1000f, BarHeight), PopulationColor);
            DrawRect(new Rect2(barLeft, top + 17 + BarHeight + 2, barWidth * c.InfluencePermille / 1000f, BarHeight), InfluenceColor);
        }
    }
}
