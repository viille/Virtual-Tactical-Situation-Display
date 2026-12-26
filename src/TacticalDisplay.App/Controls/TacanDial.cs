using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TacticalDisplay.App.Controls;

/// <summary>
/// A cockpit TACAN indicator: miles on drums, the channel, and a compass card that turns with the aircraft under a bearing pointer.
/// The tablet draws the same one (tacanInstrument in WebDisplayServer), so change both.
/// </summary>
public sealed class TacanDial : FrameworkElement
{
    private const double DesignWidth = 140;
    private const double DesignHeight = 168;

    public static readonly DependencyProperty CardDegProperty = Register(nameof(CardDeg), typeof(double), 0.0);
    public static readonly DependencyProperty NeedleDegProperty = Register(nameof(NeedleDeg), typeof(double?), null);
    public static readonly DependencyProperty MilesProperty = Register(nameof(Miles), typeof(string), string.Empty);
    public static readonly DependencyProperty ChannelProperty = Register(nameof(Channel), typeof(string), string.Empty);

    private static readonly Brush Housing = Solid(0x1E, 0x23, 0x26);
    private static readonly Brush Face = Solid(0x05, 0x07, 0x08);
    private static readonly Brush Mark = Solid(0xF2, 0xF2, 0xEA);
    private static readonly Brush Pointer = Solid(0xFF, 0xD8, 0x4A);
    private static readonly Brush Flag = Solid(0xD0, 0x2A, 0x2A);
    private static readonly Brush Screw = Solid(0x4C, 0x55, 0x5A);
    private static readonly Brush Bezel = CreateBezel();
    private static readonly Pen HousingEdge = Line(Solid(0x4C, 0x55, 0x5A), 1);
    private static readonly Pen BezelEdge = Line(Solid(0x0A, 0x0C, 0x0D), 1);
    private static readonly Pen Major = Line(Mark, 1.4);
    private static readonly Pen Minor = Line(Mark, 0.8);
    private static readonly Pen Aircraft = Line(Mark, 2);
    private static readonly Pen PointerLine = Line(Pointer, 3.2);
    private static readonly Typeface Text = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Geometry PointerHead = Shape(new(0, -49), new(6.5, -36), new(-6.5, -36));
    private static readonly Geometry Lubber = Shape(new(0, -47), new(5, -57), new(-5, -57));

    /// <summary>The nose of the aircraft on the compass card.</summary>
    public double CardDeg { get => (double)GetValue(CardDegProperty); set => SetValue(CardDegProperty, value); }
    /// <summary>The station from the nose. Null shows the OFF flag.</summary>
    public double? NeedleDeg { get => (double?)GetValue(NeedleDegProperty); set => SetValue(NeedleDegProperty, value); }
    /// <summary>Four digits, the last one is tenths.</summary>
    public string Miles { get => (string)GetValue(MilesProperty); set => SetValue(MilesProperty, value); }
    public string Channel { get => (string)GetValue(ChannelProperty); set => SetValue(ChannelProperty, value); }

    private static DependencyProperty Register(string name, Type type, object? initial) =>
        DependencyProperty.Register(name, type, typeof(TacanDial), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }
    private static Brush Solid(byte red, byte green, byte blue) => Freeze(new SolidColorBrush(Color.FromRgb(red, green, blue)));
    private static Pen Line(Brush brush, double width) => Freeze(new Pen(brush, width));
    private static Brush CreateBezel() => Freeze(new LinearGradientBrush(Color.FromRgb(0x6A, 0x74, 0x7A), Color.FromRgb(0x14, 0x18, 0x1A), 60));
    private static Geometry Shape(Point first, params Point[] rest) => Freeze(new PathGeometry([new PathFigure(first, [new PolyLineSegment(rest, true)], true)]));

    protected override Size MeasureOverride(Size availableSize) => new(DesignWidth, DesignHeight);

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Write(string text, double x, double y, double size, Brush brush)
        {
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Text, size, brush, dpi);
            dc.DrawText(formatted, new Point(x - formatted.Width / 2, y - formatted.Height / 2));
        }

        var scale = Math.Min(RenderSize.Width / DesignWidth, RenderSize.Height / DesignHeight);
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.DrawRoundedRectangle(Housing, HousingEdge, new Rect(0.5, 0.5, DesignWidth - 1, DesignHeight - 1), 6, 6);
        foreach (var x in new[] { 8, DesignWidth - 8 }) dc.DrawEllipse(Screw, null, new Point(x, DesignHeight - 8), 3, 3);

        // The last drum has the tenths, in reversed colors.
        var hasSignal = NeedleDeg.HasValue;
        for (var index = 0; index < 4; index++)
        {
            var isTenths = index == 3;
            dc.DrawRectangle(isTenths ? Mark : Face, BezelEdge, new Rect(8 + index * 14, 7, 14, 20));
            Write(hasSignal && index < Miles.Length ? Miles[index].ToString() : "-", 15 + index * 14, 17, 16, isTenths ? Face : Mark);
        }
        if (!hasSignal) dc.DrawRectangle(Flag, null, new Rect(8, 14, 56, 6));
        dc.DrawRectangle(Face, BezelEdge, new Rect(82, 7, 50, 20));
        Write(Channel, 107, 17, 15, Mark);
        Write("MILES", 36, 33, 8, Mark);
        Write("CHAN", 107, 33, 8, Mark);

        dc.PushTransform(new TranslateTransform(70, 103));
        dc.DrawEllipse(Bezel, BezelEdge, new Point(), 62, 62);
        dc.DrawEllipse(Face, BezelEdge, new Point(), 57, 57);
        for (var degrees = 0; degrees < 360; degrees += 5)
        {
            dc.PushTransform(new RotateTransform(degrees - CardDeg));
            var isMajor = degrees % 10 == 0;
            dc.DrawLine(isMajor ? Major : Minor, new Point(0, -56), new Point(0, isMajor ? -48 : -52));
            if (degrees % 90 == 0) Write("NESW"[degrees / 90].ToString(), 0, -40, 13, Mark);
            else if (degrees % 30 == 0) Write((degrees / 10).ToString(CultureInfo.InvariantCulture), 0, -41, 10, Mark);
            dc.Pop();
        }

        if (NeedleDeg is { } needle)
        {
            dc.PushTransform(new RotateTransform(needle));
            dc.DrawGeometry(Pointer, null, PointerHead);
            dc.DrawLine(PointerLine, new Point(0, -37), new Point(0, -17));
            dc.DrawLine(PointerLine, new Point(0, 17), new Point(0, 47));
            dc.Pop();
        }
        else
        {
            dc.DrawRectangle(Flag, null, new Rect(12, -28, 28, 14));
            Write("OFF", 26, -21, 11, Mark);
        }

        dc.DrawLine(Aircraft, new Point(0, -11), new Point(0, 11));
        dc.DrawLine(Aircraft, new Point(-10, -1), new Point(10, -1));
        dc.DrawLine(Aircraft, new Point(-4, 9), new Point(4, 9));
        dc.DrawGeometry(Mark, null, Lubber);
        dc.Pop();
        dc.Pop();
    }
}
