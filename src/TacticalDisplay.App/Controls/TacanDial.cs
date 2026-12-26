using System.Windows;
using System.Windows.Media;

namespace TacticalDisplay.App.Controls;

/// <summary>A compass card that turns with the aircraft, with a needle to the tanker.</summary>
public sealed class TacanDial : FrameworkElement
{
    public static readonly DependencyProperty CardDegProperty = DependencyProperty.Register(
        nameof(CardDeg), typeof(double), typeof(TacanDial), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty NeedleDegProperty = DependencyProperty.Register(
        nameof(NeedleDeg), typeof(double?), typeof(TacanDial), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Back = Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x17, 0x1D)));
    private static readonly Brush Mark = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0xF2, 0xEC)));
    private static readonly Pen Edge = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x61, 0x74, 0x80))), 1));
    private static readonly Pen Tick = Freeze(new Pen(Mark, 1));
    private static readonly Pen Needle = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x83, 0xF2, 0xD0))), 2.5));
    private static readonly Typeface Face = new("Consolas");

    public double CardDeg { get => (double)GetValue(CardDegProperty); set => SetValue(CardDegProperty, value); }
    public double? NeedleDeg { get => (double?)GetValue(NeedleDegProperty); set => SetValue(NeedleDegProperty, value); }

    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }

    protected override void OnRender(DrawingContext dc)
    {
        var radius = Math.Min(RenderSize.Width, RenderSize.Height) / 2 - 1;
        if (radius < 10) return;
        dc.PushTransform(new TranslateTransform(RenderSize.Width / 2, RenderSize.Height / 2));
        dc.DrawEllipse(Back, Edge, new Point(), radius, radius);
        for (var degrees = 0; degrees < 360; degrees += 30)
        {
            dc.PushTransform(new RotateTransform(degrees - CardDeg));
            dc.DrawLine(Tick, new Point(0, -radius), new Point(0, -radius + 5));
            if (degrees % 90 == 0)
            {
                var text = new FormattedText("NESW"[degrees / 90].ToString(), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 11, Mark, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(text, new Point(-text.Width / 2, -radius + 5));
            }
            dc.Pop();
        }

        // The nose of the aircraft.
        dc.DrawLine(Tick, new Point(0, -5), new Point(0, 6));
        dc.DrawLine(Tick, new Point(-5, 0), new Point(5, 0));
        if (NeedleDeg is { } needle)
        {
            dc.PushTransform(new RotateTransform(needle));
            var tip = -radius + 17;
            dc.DrawLine(Needle, new Point(0, -9), new Point(0, tip));
            dc.DrawLine(Needle, new Point(-5, tip + 7), new Point(0, tip));
            dc.DrawLine(Needle, new Point(5, tip + 7), new Point(0, tip));
            dc.Pop();
        }

        dc.Pop();
    }
}
