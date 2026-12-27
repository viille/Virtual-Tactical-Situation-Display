using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TacticalDisplay.App.Controls;

/// <summary>
/// A cockpit HSI on TACAN: miles, the course, and a compass card that turns with the aircraft. The pointer outside the card shows the
/// station. Inside, the course arrow carries a bar that shows on which side the course line is: 5 degrees for each dot, as on the real one.
/// The tablet draws the same one (tacanInstrument in WebDisplayServer), so change both.
/// </summary>
public sealed class TacanDial : FrameworkElement
{
    private const double DesignWidth = 220;
    private const double DesignHeight = 196;

    public static readonly DependencyProperty CardDegProperty = Register(nameof(CardDeg), typeof(double), 0.0);
    public static readonly DependencyProperty NeedleDegProperty = Register(nameof(NeedleDeg), typeof(double?), null);
    public static readonly DependencyProperty MilesProperty = Register(nameof(Miles), typeof(string), string.Empty);
    public static readonly DependencyProperty ChannelProperty = Register(nameof(Channel), typeof(string), string.Empty);

    public static readonly DependencyProperty CourseProperty = Register(nameof(Course), typeof(int), 360);
    public static readonly DependencyProperty DeviationDegProperty = Register(nameof(DeviationDeg), typeof(double?), null);
    public static readonly DependencyProperty IsCourseToProperty = Register(nameof(IsCourseTo), typeof(bool?), null);

    private static readonly Brush Housing = Solid(0x1E, 0x23, 0x26);
    private static readonly Brush Face = Solid(0x05, 0x07, 0x08);
    private static readonly Brush Mark = Solid(0xF2, 0xF2, 0xEA);
    private static readonly Brush Flag = Solid(0xD0, 0x2A, 0x2A);
    private static readonly Pen HousingEdge = Line(Solid(0x4C, 0x55, 0x5A), 1);
    private static readonly Pen Major = Line(Mark, 1.4);
    private static readonly Pen Minor = Line(Mark, 0.8);
    private static readonly Pen Aircraft = Line(Mark, 2);
    private static readonly Typeface Text = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private static readonly Pen CourseBar = Line(Mark, 3);
    private static readonly Geometry PointerHead = Shape(new(0, -89), new(5, -82), new(5, -76), new(-5, -76), new(-5, -82));
    private static readonly Geometry CourseArrow = Shape(new(0, -66), new(4.5, -52), new(1.5, -52), new(1.5, -41), new(-1.5, -41), new(-1.5, -52), new(-4.5, -52));
    private static readonly Geometry ToFlag = Shape(new(0, -31), new(6, -20), new(-6, -20));

    /// <summary>The nose of the aircraft on the compass card.</summary>
    public double CardDeg { get => (double)GetValue(CardDegProperty); set => SetValue(CardDegProperty, value); }
    /// <summary>The station from the nose. Null shows the OFF flag.</summary>
    public double? NeedleDeg { get => (double?)GetValue(NeedleDegProperty); set => SetValue(NeedleDegProperty, value); }
    public int Course { get => (int)GetValue(CourseProperty); set => SetValue(CourseProperty, value); }
    /// <summary>The course line to the right of the aircraft, in degrees.</summary>
    public double? DeviationDeg { get => (double?)GetValue(DeviationDegProperty); set => SetValue(DeviationDegProperty, value); }
    public bool? IsCourseTo { get => (bool?)GetValue(IsCourseToProperty); set => SetValue(IsCourseToProperty, value); }
    /// <summary>Four digits, the last one is tenths.</summary>
    public string Miles { get => (string)GetValue(MilesProperty); set => SetValue(MilesProperty, value); }
    public string Channel { get => (string)GetValue(ChannelProperty); set => SetValue(ChannelProperty, value); }

    private static DependencyProperty Register(string name, Type type, object? initial) =>
        DependencyProperty.Register(name, type, typeof(TacanDial), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }
    private static Brush Solid(byte red, byte green, byte blue) => Freeze(new SolidColorBrush(Color.FromRgb(red, green, blue)));
    private static Pen Line(Brush brush, double width) => Freeze(new Pen(brush, width));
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

        // The last drum of the miles has the tenths, in reversed colors.
        var hasSignal = NeedleDeg.HasValue;
        void Drum(string digit, double x, bool isTenths)
        {
            dc.DrawRectangle(isTenths ? Mark : Face, HousingEdge, new Rect(x, 7, 14, 20));
            Write(digit, x + 7, 17, 16, isTenths ? Face : Mark);
        }
        for (var index = 0; index < 4; index++) Drum(hasSignal && index < Miles.Length ? Miles[index].ToString() : "-", 6 + index * 14, index == 3);
        if (!hasSignal) dc.DrawRectangle(Flag, null, new Rect(6, 14, 56, 6));
        var course = Course.ToString("000", CultureInfo.InvariantCulture);
        for (var index = 0; index < 3; index++) Drum(course[index].ToString(), 172 + index * 14, false);
        Write("MILES", 34, 33, 9, Mark);
        Write("COURSE", 194, 33, 9, Mark);
        Write("CHAN", 24, 171, 9, Mark);
        Write(Channel, 24, 184, 14, Mark);

        dc.PushTransform(new TranslateTransform(110, 106));
        dc.DrawEllipse(Face, HousingEdge, new Point(), 75, 75);
        for (var degrees = 45; degrees < 360; degrees += 45)
        {
            dc.PushTransform(new RotateTransform(degrees));
            dc.DrawLine(Major, new Point(0, -88), new Point(0, -81));
            dc.Pop();
        }
        for (var degrees = 0; degrees < 360; degrees += 5)
        {
            dc.PushTransform(new RotateTransform(degrees - CardDeg));
            var isMajor = degrees % 10 == 0;
            dc.DrawLine(isMajor ? Major : Minor, new Point(0, -74), new Point(0, isMajor ? -66 : -70));
            if (degrees % 90 == 0) Write("NESW"[degrees / 90].ToString(), 0, -57, 16, Mark);
            else if (degrees % 30 == 0) Write((degrees / 10).ToString(CultureInfo.InvariantCulture), 0, -57, 13, Mark);
            dc.Pop();
        }

        dc.PushTransform(new RotateTransform(Course - CardDeg));
        dc.DrawGeometry(Mark, null, CourseArrow);
        dc.DrawRectangle(Mark, null, new Rect(-1.5, 41, 3, 21));
        foreach (var x in new[] { -32, -16, 16, 32 }) dc.DrawEllipse(Mark, null, new Point(x, 0), 1.8, 1.8);
        if (DeviationDeg is { } deviation)
        {
            var bar = Math.Clamp(deviation, -10, 10) * 3.2;
            dc.DrawLine(CourseBar, new Point(bar, -38), new Point(bar, 38));
        }
        if (IsCourseTo is { } isTo)
        {
            dc.PushTransform(new RotateTransform(isTo ? 0 : 180));
            dc.DrawGeometry(Mark, null, ToFlag);
            dc.Pop();
        }
        dc.Pop();

        if (NeedleDeg is { } needle)
        {
            dc.PushTransform(new RotateTransform(needle));
            dc.DrawGeometry(Mark, null, PointerHead);
            dc.DrawRectangle(Mark, null, new Rect(-5, 76, 10, 8));
            dc.Pop();
        }
        else
        {
            dc.DrawRectangle(Flag, null, new Rect(13, -36, 28, 14));
            Write("OFF", 27, -29, 11, Mark);
        }

        dc.DrawLine(Aircraft, new Point(0, -12), new Point(0, 13));
        dc.DrawLine(Aircraft, new Point(-12, -1), new Point(12, -1));
        dc.DrawLine(Aircraft, new Point(-4, 11), new Point(4, 11));
        dc.DrawLine(Aircraft, new Point(0, -90), new Point(0, -75));
        dc.Pop();
        dc.Pop();
    }
}
