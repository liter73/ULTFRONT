using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Ultfront.Simulation.Colony;

namespace Ultfront.Client;

/// <summary>
/// The selected category over the last year: population share and influence share as two lines on one percent scale.
/// Hovering shows a crosshair and the values of the nearest recorded day.
/// </summary>
public partial class SocietyHistory : Control
{
    private const int Days = 360, FontSize = 11;
    private const float Left = 34, Top = 8, Bottom = 18, Right = 6;
    private SocietyDay[] _days = [];
    private int _category;
    private float? _hover;

    public SocietyHistory()
    {
        CustomMinimumSize = new Vector2(0, 130);
        MouseFilter = MouseFilterEnum.Stop;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        MouseExited += () => { _hover = null; QueueRedraw(); };
    }

    public int Points => _days.Length;

    public void Show(SocietyView view, int category)
    {
        long last = view.History.Length == 0 ? 0 : view.History[^1].Day;
        _days = view.History.Where(d => d.Day >= last - Days).ToArray();
        _category = category;
        QueueRedraw();
    }

    private Rect2 Plot => new(Left, Top, Math.Max(1, Size.X - Left - Right), Math.Max(1, Size.Y - Top - Bottom));

    /// <summary>The top of the scale: the larger series rounded up to a step of 10%, at least 10%.</summary>
    private int Ceiling()
    {
        int max = _days.Select(d => Math.Max(Share(d), d.InfluencePermille[_category])).DefaultIfEmpty(0).Max();
        return Math.Clamp((max + 99) / 100 * 100, 100, 1000);
    }

    private int Share(SocietyDay d) => ColonyWorld.Permille(d.Population)[_category];

    private Vector2 At(SocietyDay d, int permille, long first, long span, int ceiling)
    {
        var plot = Plot;
        float x = plot.Position.X + (span == 0 ? plot.Size.X : plot.Size.X * (d.Day - first) / span);
        return new Vector2(x, plot.End.Y - plot.Size.Y * permille / ceiling);
    }

    private SocietyDay? Nearest(float x)
    {
        if (_days.Length == 0) return null;
        long first = _days[0].Day, span = _days[^1].Day - first;
        var plot = Plot;
        double day = first + (span == 0 ? 0 : (x - plot.Position.X) / plot.Size.X * span);
        return _days.MinBy(d => Math.Abs(d.Day - day));
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseMotion motion) { _hover = motion.Position.X; QueueRedraw(); }
    }

    public override string _GetTooltip(Vector2 atPosition)
    {
        if (Nearest(atPosition.X) is not { } d) return "";
        return $"День {d.Day + 1}\nдоля населения {SocietyBars.Pct(Share(d))}\nдоля влияния {SocietyBars.Pct(d.InfluencePermille[_category])}";
    }

    public override void _Draw()
    {
        var font = ThemeDB.FallbackFont;
        var plot = Plot;
        int ceiling = Ceiling();
        // Recessive grid: baseline, middle and top of the scale, labelled on the left.
        foreach (int level in new[] { 0, ceiling / 2, ceiling })
        {
            float y = plot.End.Y - plot.Size.Y * level / ceiling;
            DrawLine(new Vector2(plot.Position.X, y), new Vector2(plot.End.X, y), SocietyBars.Grid, 1);
            DrawString(font, new Vector2(0, y + 4), $"{level / 10}%", HorizontalAlignment.Right, Left - 4, FontSize, SocietyBars.TextSecondary);
        }
        if (_days.Length == 0) return;
        long first = _days[0].Day, span = _days[^1].Day - first;
        DrawString(font, new Vector2(plot.Position.X, Size.Y - 4), $"день {first + 1}", HorizontalAlignment.Left, -1, FontSize, SocietyBars.TextSecondary);
        DrawString(font, new Vector2(plot.Position.X, Size.Y - 4), $"день {_days[^1].Day + 1}", HorizontalAlignment.Right, plot.Size.X, FontSize,
            SocietyBars.TextSecondary);
        var population = new List<Vector2>();
        var influence = new List<Vector2>();
        foreach (var d in _days)
        {
            population.Add(At(d, Share(d), first, span, ceiling));
            influence.Add(At(d, d.InfluencePermille[_category], first, span, ceiling));
        }
        Line(population, SocietyBars.PopulationColor);
        Line(influence, SocietyBars.InfluenceColor);
        if (_hover is float hx && Nearest(hx) is { } near)
        {
            var p = At(near, Share(near), first, span, ceiling);
            var i = At(near, near.InfluencePermille[_category], first, span, ceiling);
            DrawLine(new Vector2(p.X, plot.Position.Y), new Vector2(p.X, plot.End.Y), new Color(1, 1, 1, 0.35f), 1);
            Dot(p, SocietyBars.PopulationColor);
            Dot(i, SocietyBars.InfluenceColor);
        }
    }

    private void Line(List<Vector2> points, Color color)
    {
        if (points.Count == 1) Dot(points[0], color);
        else DrawPolyline(points.ToArray(), color, 2, true);
    }

    // A marker of at least 8 px with a ring in the panel color, so overlapping marks stay apart.
    private void Dot(Vector2 at, Color color)
    {
        DrawCircle(at, 5, new Color(0.05f, 0.08f, 0.11f));
        DrawCircle(at, 4, color);
    }
}
