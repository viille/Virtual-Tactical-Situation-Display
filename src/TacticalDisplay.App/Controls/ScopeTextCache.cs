using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TacticalDisplay.App.Controls;

/// <summary>Keeps the texts of the scope as ready drawings. Laying out a text costs far more than moving it, and most texts stay the same between frames.</summary>
internal sealed class ScopeTextCache
{
    private const int MaximumCount = 600;
    private static readonly Color HaloColor = Color.FromArgb(245, 0, 8, 10);
    private static readonly FontFamily Font = new("Consolas");
    private readonly Dictionary<Key, Entry> _entries = [];
    private double _pixelsPerDip = 1;
    private long _frame;

    public void StartFrame(double pixelsPerDip)
    {
        if (_pixelsPerDip != pixelsPerDip) _entries.Clear();
        _pixelsPerDip = pixelsPerDip;
        if (_entries.Count > MaximumCount)
        {
            foreach (var key in _entries.Where(entry => entry.Value.UsedInFrame != _frame).Select(entry => entry.Key).ToList())
                _entries.Remove(key);
        }

        _frame++;
    }

    public ScopeText Get(string text, Color color, double size, FontWeight weight, bool halo = false)
    {
        var key = new Key(text, color, size, weight, halo);
        if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry(Create(key));
        entry.UsedInFrame = _frame;
        return entry.Text;
    }

    public FormattedText CreateFormattedText(string text, Color color, double size, FontWeight weight) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        new Typeface(Font, FontStyles.Normal, weight, FontStretches.Normal),
        size,
        new SolidColorBrush(color),
        _pixelsPerDip);

    private ScopeText Create(Key key)
    {
        var formatted = CreateFormattedText(key.Text, key.Color, key.Size, key.Weight);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            if (key.Halo)
            {
                var halo = CreateFormattedText(key.Text, HaloColor, key.Size, key.Weight);
                dc.DrawText(halo, new Point(-1, 0));
                dc.DrawText(halo, new Point(1, 0));
                dc.DrawText(halo, new Point(0, -1));
                dc.DrawText(halo, new Point(0, 1));
            }

            dc.DrawText(formatted, new Point());
        }

        drawing.Freeze();
        return new ScopeText(drawing, formatted.Width, formatted.Height);
    }

    private readonly record struct Key(string Text, Color Color, double Size, FontWeight Weight, bool Halo);

    private sealed class Entry(ScopeText text)
    {
        public ScopeText Text { get; } = text;
        public long UsedInFrame { get; set; }
    }
}

internal sealed record ScopeText(Drawing Drawing, double Width, double Height)
{
    public void Draw(DrawingContext dc, double x, double y)
    {
        var place = new TranslateTransform(x, y);
        place.Freeze();
        dc.PushTransform(place);
        dc.DrawDrawing(Drawing);
        dc.Pop();
    }
}
