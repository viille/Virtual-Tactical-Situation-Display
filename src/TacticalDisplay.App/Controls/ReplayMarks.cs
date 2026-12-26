using System.Windows;
using System.Windows.Media;

namespace TacticalDisplay.App.Controls;

/// <param name="Part">Where on the time line, from 0 to 1.</param>
public sealed record ReplayMark(double Part, bool IsImportant);

/// <summary>The noted events along the time line of a replay.</summary>
public sealed class ReplayMarks : FrameworkElement
{
    public static readonly DependencyProperty MarksProperty = DependencyProperty.Register(nameof(Marks), typeof(IReadOnlyList<ReplayMark>), typeof(ReplayMarks),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly Brush Important = Freeze("#F0C060");
    private static readonly Brush Other = Freeze("#7CB9A9");

    public IReadOnlyList<ReplayMark>? Marks
    {
        get => (IReadOnlyList<ReplayMark>?)GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        foreach (var mark in Marks ?? [])
        {
            var height = mark.IsImportant ? ActualHeight : ActualHeight * 0.6;
            drawingContext.DrawRectangle(mark.IsImportant ? Important : Other, null, new Rect(mark.Part * ActualWidth - 1, (ActualHeight - height) / 2, 2, height));
        }
    }

    private static Brush Freeze(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
