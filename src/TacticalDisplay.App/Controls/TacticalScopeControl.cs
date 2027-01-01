using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using TacticalDisplay.Core.Formatting;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using TacticalDisplay.App.Rendering;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App.Controls;

public sealed class TacticalScopeControl : FrameworkElement
{
    private const double LabelPaddingX = 4;
    private const double LabelPaddingY = 2;
    private const double LabelMargin = 8;
    private const double LabelLineGap = 1;
    private const double LabelSeparation = 4;
    private const double MaxOverlayCoordinate = 100_000;
    private const double TrailStepPixels = 2;

    private readonly List<(string id, Point point)> _hitTargets = [];
    private readonly List<HitLabel> _hitLabels = [];
    private DragState? _dragState;

    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(
        nameof(Picture),
        typeof(TacticalPicture),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, OnPictureChanged));

    /// <summary>While the scope turns with the map, a picture with only a new heading is drawn when the map shows that heading.</summary>
    private static void OnPictureChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var scope = (TacticalScopeControl)d;
        if (scope.TurnsWithMap && scope.MapBearingDeg is not null &&
            e.OldValue is TacticalPicture previous && e.NewValue is TacticalPicture picture &&
            ReferenceEquals(previous.Targets, picture.Targets)) return;
        scope.InvalidateVisual();
    }

    private bool TurnsWithMap => Settings is { ShowMapLayer: true, OrientationMode: ScopeOrientationMode.HeadingUp };

    public static readonly DependencyProperty MapBearingDegProperty = DependencyProperty.Register(
        nameof(MapBearingDeg), typeof(double?), typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double? MapBearingDeg
    {
        get => (double?)GetValue(MapBearingDegProperty);
        set => SetValue(MapBearingDegProperty, value);
    }

    public static readonly DependencyProperty SettingsProperty = DependencyProperty.Register(
        nameof(Settings),
        typeof(TacticalDisplaySettings),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ManualTargetMetadataProperty = DependencyProperty.Register(
        nameof(ManualTargetMetadata),
        typeof(IReadOnlyDictionary<string, ManualTargetMetadata>),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AirspacesProperty = DependencyProperty.Register(
        nameof(Airspaces),
        typeof(IReadOnlyList<AirspaceArea>),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AtcSectorsProperty = DependencyProperty.Register(
        nameof(AtcSectors),
        typeof(IReadOnlyList<AtcSector>),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>What open ATC is drawn with, in the color that the pilot chose.</summary>
    private sealed class AtcStyle(MapColor color)
    {
        public MapColor Source { get; } = color;
        public Color Color { get; } = WithAlpha(color, 255);
        public Brush AirportBrush { get; } = CreateFrozenBrush(WithAlpha(color, 255));
        // Drawn on top of each other inside the border, so that the band fades inwards and the middle of the map stays clear.
        // Approach has a wide band. Area control is large, so it has a thicker line and only a narrow, dim band.
        public Pen[] ApproachBandPens { get; } =
            [CreateFrozenPen(WithAlpha(color, 26), 24), CreateFrozenPen(WithAlpha(color, 26), 16), CreateFrozenPen(WithAlpha(color, 31), 8)];
        public Pen[] SectorBandPens { get; } = [CreateFrozenPen(WithAlpha(color, 26), 8)];
        public Pen ApproachPen { get; } = CreateFrozenPen(WithAlpha(color, 170), 1.1);
        public Pen SectorPen { get; } = CreateFrozenPen(WithAlpha(color, 170), 1.8);
    }

    private AtcStyle _atcStyle = new(MapColors.Atc(new TacticalDisplaySettings()));

    private static Color WithAlpha(MapColor color, byte alpha, double opacity = 1) =>
        WithScaledAlpha(alpha, color.Red, color.Green, color.Blue, opacity);

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    public static readonly DependencyProperty InterceptTargetIdProperty = DependencyProperty.Register(
        nameof(InterceptTargetId),
        typeof(string),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TankerTracksProperty = DependencyProperty.Register(
        nameof(TankerTracks),
        typeof(IReadOnlyList<AarTrackLine>),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<AarTrackLine>? TankerTracks
    {
        get => (IReadOnlyList<AarTrackLine>?)GetValue(TankerTracksProperty);
        set => SetValue(TankerTracksProperty, value);
    }

    public static readonly DependencyProperty StationMarksProperty = DependencyProperty.Register(
        nameof(StationMarks),
        typeof(IReadOnlyList<AarStationMark>),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<AarStationMark>? StationMarks
    {
        get => (IReadOnlyList<AarStationMark>?)GetValue(StationMarksProperty);
        set => SetValue(StationMarksProperty, value);
    }

    public static readonly DependencyProperty InterceptSelectionArmedProperty = DependencyProperty.Register(
        nameof(InterceptSelectionArmed),
        typeof(bool),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty BullseyeSelectionArmedProperty = DependencyProperty.Register(
        nameof(BullseyeSelectionArmed),
        typeof(bool),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(false, (d, e) => ((TacticalScopeControl)d).Cursor = (bool)e.NewValue ? Cursors.Cross : null));

    public static readonly DependencyProperty TargetLabelBackgroundOpacityProperty = DependencyProperty.Register(
        nameof(TargetLabelBackgroundOpacity),
        typeof(double),
        typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(0.75, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CloudMapFeaturesProperty = DependencyProperty.Register(
        nameof(CloudMapFeatures), typeof(IReadOnlyList<MapFeature>), typeof(TacticalScopeControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public TacticalPicture? Picture
    {
        get => (TacticalPicture?)GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    public TacticalDisplaySettings? Settings
    {
        get => (TacticalDisplaySettings?)GetValue(SettingsProperty);
        set => SetValue(SettingsProperty, value);
    }

    public IReadOnlyDictionary<string, ManualTargetMetadata>? ManualTargetMetadata
    {
        get => (IReadOnlyDictionary<string, ManualTargetMetadata>?)GetValue(ManualTargetMetadataProperty);
        set => SetValue(ManualTargetMetadataProperty, value);
    }

    public IReadOnlyList<AirspaceArea>? Airspaces
    {
        get => (IReadOnlyList<AirspaceArea>?)GetValue(AirspacesProperty);
        set => SetValue(AirspacesProperty, value);
    }

    public IReadOnlyList<AtcSector>? AtcSectors
    {
        get => (IReadOnlyList<AtcSector>?)GetValue(AtcSectorsProperty);
        set => SetValue(AtcSectorsProperty, value);
    }

    public string? InterceptTargetId
    {
        get => (string?)GetValue(InterceptTargetIdProperty);
        set => SetValue(InterceptTargetIdProperty, value);
    }

    public bool InterceptSelectionArmed
    {
        get => (bool)GetValue(InterceptSelectionArmedProperty);
        set => SetValue(InterceptSelectionArmedProperty, value);
    }

    public bool BullseyeSelectionArmed
    {
        get => (bool)GetValue(BullseyeSelectionArmedProperty);
        set => SetValue(BullseyeSelectionArmedProperty, value);
    }

    public double TargetLabelBackgroundOpacity
    {
        get => (double)GetValue(TargetLabelBackgroundOpacityProperty);
        set => SetValue(TargetLabelBackgroundOpacityProperty, value);
    }

    public IReadOnlyList<MapFeature>? CloudMapFeatures
    {
        get => (IReadOnlyList<MapFeature>?)GetValue(CloudMapFeaturesProperty);
        set => SetValue(CloudMapFeaturesProperty, value);
    }

    public event EventHandler<ScopeTargetClickEventArgs>? TargetClicked;
    public event EventHandler<ScopeLabelMovedEventArgs>? LabelMoved;
    public event EventHandler<ScopeBullseyePickedEventArgs>? BullseyePicked;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _hitTargets.Clear();
        _hitLabels.Clear();
        _texts.StartFrame(GetPixelsPerDip());
        DrawBackground(dc);
        if (Picture is null || Settings is null)
        {
            return;
        }

        var center = new Point(RenderSize.Width / 2.0, RenderSize.Height / 2.0);
        var radius = GetCompassRadius();
        var ownshipHeadingDeg = GetDisplayedHeadingDeg(Picture);
        UpdateTurningLayers(radius);
        var turn = GetTurn(center, ownshipHeadingDeg);
        DrawTurningLayer(dc, _areaLayer, turn);
        DrawOptionalOverlay(() => DrawAirspaceLabels(dc, turn));
        DrawOptionalOverlay(() => DrawAirportLabels(dc, turn));
        DrawTurningLayer(dc, _sectorLayer, turn);
        DrawOptionalOverlay(() => DrawBullseye(dc, center, radius, ownshipHeadingDeg));
        DrawRings(dc, center, radius);
        // Below the heading: a label must not cover it.
        DrawOptionalOverlay(() => DrawTankerTracks(dc, center, radius, ownshipHeadingDeg));
        DrawFrameCompass(dc, center, ownshipHeadingDeg);
        DrawHeadingReadout(dc, center, Picture.Ownship.HeadingDeg);
        DrawTurningLayer(dc, _trailLayer, turn);
        DrawTargets(dc, center, radius, ownshipHeadingDeg);
        DrawOptionalOverlay(() => CollectionOverlayLayer.Draw(dc, CloudMapFeatures, Picture, Settings, center, radius,
            ownshipHeadingDeg, VisualTreeHelper.GetDpi(this).PixelsPerDip));
        DrawOptionalOverlay(() => DrawIntercept(dc, center, radius, ownshipHeadingDeg));
        DrawOwnship(dc, center, ownshipHeadingDeg);
        DrawOptionalOverlay(() => DrawStationMarks(dc, center, radius, ownshipHeadingDeg));
        if (Picture.OutdatedText is { } outdated)
            DrawCenteredText(dc, outdated, center.X, center.Y + 44, Color.FromRgb(255, 120, 120), 15, FontWeights.Bold);
    }

    private static void DrawOptionalOverlay(Action draw)
    {
        try
        {
            draw();
        }
        catch
        {
            // Optional overlays must never prevent traffic from rendering.
        }
    }

    private static readonly Brush BackgroundBrush = CreateBackgroundBrush();

    private static Brush CreateBackgroundBrush()
    {
        var brush = new LinearGradientBrush(
            Color.FromRgb(4, 12, 18),
            Color.FromRgb(8, 26, 28),
            new Point(0, 0),
            new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    private void DrawBackground(DrawingContext dc)
    {
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0)
        {
            return;
        }

        if (Settings?.ShowMapLayer == true)
        {
            return;
        }

        var rect = new Rect(0, 0, RenderSize.Width, RenderSize.Height);
        dc.DrawRectangle(BackgroundBrush, null, rect);
    }

    private static readonly Pen RingHaloPen = CreateFrozenPen(Color.FromArgb(230, 0, 8, 10), 3.6);
    private static readonly Pen RingPen = CreateFrozenPen(Color.FromArgb(210, 180, 255, 235), 1.2);
    private Drawing? _rings;
    private (double Radius, int RangeNm, double PixelsPerDip) _ringsKey;

    private void DrawRings(DrawingContext dc, Point center, double radius)
    {
        if (Settings is null || !Settings.ShowRangeRings)
        {
            return;
        }

        var key = (radius, Settings.SelectedRangeNm, GetPixelsPerDip());
        if (_rings is null || _ringsKey != key)
        {
            _rings = CreateRings(radius, Settings.SelectedRangeNm);
            _ringsKey = key;
        }

        dc.PushTransform(new TranslateTransform(center.X, center.Y));
        dc.DrawDrawing(_rings);
        dc.Pop();
    }

    private Drawing CreateRings(double radius, int selectedRangeNm)
    {
        var rings = new DrawingGroup();
        using (var dc = rings.Open())
        {
            var lastLabelNm = int.MinValue;
            for (var i = 1; i <= 4; i++)
            {
                var ringRadius = radius * i / 4.0;
                dc.DrawEllipse(null, RingHaloPen, new Point(), ringRadius, ringRadius);
                dc.DrawEllipse(null, RingPen, new Point(), ringRadius, ringRadius);
                var rangeNm = (int)Math.Round(selectedRangeNm * i / 4.0, MidpointRounding.AwayFromZero);
                if (rangeNm <= lastLabelNm)
                {
                    continue;
                }

                lastLabelNm = rangeNm;
                var label = _texts.Get($"{rangeNm} NM", Color.FromRgb(175, 255, 220), 10, FontWeights.SemiBold, halo: true);
                label.Draw(dc, -label.Width / 2.0, -ringRadius - 13 - label.Height / 2.0);
            }
        }

        rings.Freeze();
        return rings;
    }

    private double GetDisplayedHeadingDeg(TacticalPicture picture) => TurnsWithMap
        ? MapBearingDeg ?? picture.Ownship.HeadingDeg
        : picture.Ownship.HeadingDeg;

    private double GetCompassRadius() => Math.Max(12, Math.Min(RenderSize.Width, RenderSize.Height) / 2.0 - 8);

    private static readonly Pen CompassHaloPen = CreateFrozenPen(Color.FromArgb(220, 0, 7, 10), 3.4);
    private static readonly Pen CompassMinorPen = CreateFrozenPen(Color.FromArgb(155, 170, 205, 210), 1.1);
    private static readonly Pen CompassMajorPen = CreateFrozenPen(Color.FromArgb(210, 215, 245, 240), 1.7);
    private static readonly Pen CompassRingHaloPen = CreateFrozenPen(Color.FromArgb(180, 0, 7, 10), 3.2);
    private static readonly Pen CompassRingPen = CreateFrozenPen(Color.FromArgb(140, 170, 205, 210), 1.0);
    private static readonly Pen CardinalHaloPen = CreateFrozenPen(Color.FromArgb(245, 0, 7, 10), 3.2);
    private static readonly Brush CardinalBrush = CreateFrozenBrush(Color.FromRgb(236, 250, 246));
    private Drawing? _compassRose;
    private double _compassRoseRadius;
    private Drawing[]? _cardinals;

    private void DrawFrameCompass(DrawingContext dc, Point center, double ownshipHeadingDeg)
    {
        if (Settings is null || RenderSize.Width <= 24 || RenderSize.Height <= 24)
        {
            return;
        }

        var headingOffset = Settings.OrientationMode == ScopeOrientationMode.HeadingUp ? ownshipHeadingDeg : 0;
        var rotation = DisplayDirectionVariationDeg - headingOffset;
        var compassRadius = GetCompassRadius();
        // Only the angle changes from frame to frame, so the shapes are made once and turned.
        if (_compassRose is null || _compassRoseRadius != compassRadius)
        {
            _compassRose = CreateCompassRose(compassRadius);
            _compassRoseRadius = compassRadius;
        }

        _cardinals ??= [CreateCardinal("N"), CreateCardinal("E"), CreateCardinal("S"), CreateCardinal("W")];
        dc.PushTransform(new TranslateTransform(center.X, center.Y));
        dc.PushTransform(new RotateTransform(rotation));
        dc.DrawDrawing(_compassRose);
        dc.Pop();
        for (var i = 0; i < _cardinals.Length; i++)
        {
            var point = PointOnCircle(new Point(), compassRadius - 27, i * 90 + rotation);
            dc.PushTransform(new TranslateTransform(point.X, point.Y));
            dc.DrawDrawing(_cardinals[i]);
            dc.Pop();
        }

        dc.Pop();
    }

    private static Drawing CreateCompassRose(double radius)
    {
        var rose = new DrawingGroup();
        using (var dc = rose.Open())
        {
            dc.DrawEllipse(null, CompassRingHaloPen, new Point(), radius, radius);
            dc.DrawEllipse(null, CompassRingPen, new Point(), radius, radius);
            for (var bearing = 0; bearing < 360; bearing += 10)
            {
                var isMajor = bearing % 30 == 0;
                var edge = PointOnCircle(new Point(), radius, bearing);
                var inner = PointOnCircle(new Point(), radius - (isMajor ? 12.0 : 7.0), bearing);
                dc.DrawLine(CompassHaloPen, edge, inner);
                dc.DrawLine(isMajor ? CompassMajorPen : CompassMinorPen, edge, inner);
            }
        }

        rose.Freeze();
        return rose;
    }

    /// <summary>The letter centered on the origin, drawn as a shape so that it can stand between two pixels without jumping.</summary>
    private Drawing CreateCardinal(string label)
    {
        var formatted = _texts.CreateFormattedText(label, Color.FromRgb(236, 250, 246), 18, FontWeights.Bold);
        var geometry = formatted.BuildGeometry(new Point(-formatted.Width / 2.0, -formatted.Height / 2.0));
        var cardinal = new DrawingGroup();
        cardinal.Children.Add(new GeometryDrawing(null, CardinalHaloPen, geometry));
        cardinal.Children.Add(new GeometryDrawing(CardinalBrush, null, geometry));
        cardinal.Freeze();
        return cardinal;
    }

    private static Point PointOnCircle(Point center, double radius, double bearingDeg)
    {
        var rad = bearingDeg * Math.PI / 180.0;
        return new Point(
            center.X + radius * Math.Sin(rad),
            center.Y - radius * Math.Cos(rad));
    }

    private void DrawHeadingReadout(DrawingContext dc, Point center, double ownHeadingDeg)
    {
        if (RenderSize.Width <= 0)
        {
            return;
        }

        DrawTopReadout(dc, $"HDG {FormatDirection(ownHeadingDeg)}", center.X, 10.0, Color.FromRgb(175, 255, 225));
    }

    private static readonly Brush ReadoutBrush = CreateFrozenBrush(Color.FromArgb(176, 3, 10, 16));
    private static readonly Pen ReadoutPen = CreateFrozenPen(Color.FromArgb(110, 110, 180, 170), 1);

    private void DrawTopReadout(DrawingContext dc, string text, double centerX, double y, Color foreground)
    {
        var formatted = _texts.Get(text, foreground, 14, FontWeights.Bold, halo: true);
        var point = new Point(centerX - formatted.Width / 2.0, y);
        if (RenderSize.Width > 0)
        {
            point.X = Math.Clamp(point.X, 2, Math.Max(2, RenderSize.Width - formatted.Width - 18));
        }

        dc.DrawRoundedRectangle(
            ReadoutBrush,
            ReadoutPen,
            new Rect(point.X - 8, point.Y - 3, formatted.Width + 16, formatted.Height + 6),
            2,
            2);
        formatted.Draw(dc, point.X, point.Y);
    }

    private static readonly Pen OwnshipHaloPen = CreateFrozenPen(Color.FromArgb(245, 0, 8, 10), 3.2);
    private static readonly Pen OwnshipPen = CreateFrozenPen(Color.FromRgb(220, 252, 246), 1.5);

    private void DrawOwnship(DrawingContext dc, Point center, double headingDeg)
    {
        var rotation = Settings?.OrientationMode == ScopeOrientationMode.HeadingUp ? 0 : headingDeg;
        dc.PushTransform(new RotateTransform(rotation, center.X, center.Y));
        DrawOwnshipCross(dc, center, OwnshipHaloPen);
        DrawOwnshipCross(dc, center, OwnshipPen);
        dc.Pop();
    }

    private static void DrawOwnshipCross(DrawingContext dc, Point center, Pen pen)
    {
        dc.DrawLine(pen, new Point(center.X, center.Y - 13), new Point(center.X, center.Y + 13));
        dc.DrawLine(pen, new Point(center.X - 13, center.Y), new Point(center.X + 13, center.Y));
        dc.DrawLine(pen, new Point(center.X - 4.5, center.Y + 13), new Point(center.X + 4.5, center.Y + 13));
    }

    // The areas and trails are projected north up around the ownship when there is new data, at most about ten times a second.
    // On the frames of a turn they are only rotated.
    private readonly ScopeTextCache _texts = new();
    private LayerKey? _layerKey;
    private Drawing? _areaLayer;
    private Drawing? _sectorLayer;
    private Drawing? _trailLayer;
    private List<AreaLabel> _areaLabels = [];
    private List<(Point Place, string Services)> _airportLabels = [];

    private void UpdateTurningLayers(double radius)
    {
        var (picture, settings) = (Picture!, Settings!);
        var key = new LayerKey(picture.Targets, Airspaces, AtcSectors, picture.Ownship.LatitudeDeg, picture.Ownship.LongitudeDeg, radius,
            RenderSize, settings.SelectedRangeNm, settings.AirspaceOpacity, settings.ShowAirspaceBoundaries, settings.ShowOnlyActiveAirspaceBoundaries,
            settings.ShowUpcomingAirspaceBookings, settings.ShowAtcSectors, settings.TrailsEnabled && !settings.Declutter,
            MapColors.Active(settings), MapColors.Upcoming(settings), MapColors.Atc(settings));
        if (key == _layerKey) return;
        _layerKey = key;
        _areaLabels = [];
        _airportLabels = [];
        _areaLayer = CreateLayer(dc => DrawAirspaces(dc, radius));
        _sectorLayer = CreateLayer(dc => DrawAtcSectors(dc, radius));
        _trailLayer = CreateLayer(dc => DrawTrails(dc, radius));
    }

    /// <summary>What was drawn before an error is kept, and an error in one layer does not affect the others.</summary>
    private static Drawing CreateLayer(Action<DrawingContext> draw)
    {
        var layer = new DrawingGroup();
        using (var dc = layer.Open()) DrawOptionalOverlay(() => draw(dc));
        layer.Freeze();
        return layer;
    }

    private void DrawTurningLayer(DrawingContext dc, Drawing? layer, Matrix turn)
    {
        if (layer is null) return;
        var transform = new MatrixTransform(turn);
        transform.Freeze();
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, RenderSize.Width, RenderSize.Height)));
        dc.PushTransform(transform);
        dc.DrawDrawing(layer);
        dc.Pop();
        dc.Pop();
    }

    /// <summary>From north up around the ownship to the scope.</summary>
    private Matrix GetTurn(Point center, double ownshipHeadingDeg)
    {
        var turn = Matrix.Identity;
        if (Settings!.OrientationMode == ScopeOrientationMode.HeadingUp) turn.Rotate(-ownshipHeadingDeg);
        turn.Translate(center.X, center.Y);
        return turn;
    }

    private Point ProjectNorthUp(double latitudeDeg, double longitudeDeg, double radius) =>
        ProjectGeographicPoint(latitudeDeg, longitudeDeg, new Point(), radius, 0, clampToRange: false);

    private void DrawAirspaces(DrawingContext dc, double radius)
    {
        if (Picture is null ||
            Settings is null ||
            Airspaces is null)
        {
            return;
        }

        var opacity = Math.Clamp(Settings.AirspaceOpacity, 0.1, 1.0);
        var (activeColor, upcomingColor) = (MapColors.Active(Settings), MapColors.Upcoming(Settings));
        var pen = CreateFrozenPen(WithAlpha(activeColor, 210, opacity), 1.2);
        var activeFill = CreateFrozenBrush(WithAlpha(activeColor, 34, opacity));
        var inactivePen = CreateFrozenPen(WithScaledAlpha(70, 110, 180, 170, opacity), 0.8);
        var inactiveFill = CreateFrozenBrush(WithScaledAlpha(12, 110, 180, 170, opacity));
        var upcomingPen = new Pen(CreateFrozenBrush(WithAlpha(upcomingColor, 190, opacity)), 1.0) { DashStyle = DashStyles.Dash };
        upcomingPen.Freeze();

        var now = DateTimeOffset.UtcNow;
        var upcomingAirspaces = new List<AirspaceArea>();
        // The ADIZ comes first, so that nothing in the reservations can keep it from being drawn.
        foreach (var sourceAirspace in Airspaces.OrderByDescending(AdizAirspace.IsAlwaysShown))
        {
            // The ADIZ stays visible also when the reservations are hidden or dimmed.
            if (!Settings.ShowAirspaceBoundaries && !AdizAirspace.IsAlwaysShown(sourceAirspace)) continue;
            var airspace = AirspaceBookingVisibility.Resolve(sourceAirspace, now, Settings.ShowUpcomingAirspaceBookings);
            var isForbidden = AdizAirspace.IsForbidden(airspace);
            var isAdiz = isForbidden || AdizAirspace.IsAdiz(airspace);
            var isActive = airspace.IsActive || airspace.IsUpcoming && airspace.ReservationStartUtc <= now && airspace.ReservationEndUtc > now;
            var isUpcoming = airspace.IsUpcoming && !isActive && airspace.ReservationStartUtc > now;
            if (Settings.ShowOnlyActiveAirspaceBoundaries && !isActive && !isUpcoming && !isAdiz)
            {
                continue;
            }

            foreach (var polygon in airspace.Polygons)
            {
                var projected = ProjectAirspacePolygon(polygon, radius);
                if (projected.Count < 2 || !CanBeSeen(projected))
                {
                    continue;
                }

                var geometry = BuildAirspaceGeometry(projected);
                // The ADIZ already has a line along the border, and the other sides of the forbidden area are not real borders.
                if (isForbidden) dc.DrawGeometry(ForbiddenBrush, null, geometry);
                else if (isAdiz) dc.DrawGeometry(AdizBrush, AdizPen, geometry);
                else if (isUpcoming) dc.DrawGeometry(null, upcomingPen, geometry);
                else dc.DrawGeometry(isActive ? activeFill : inactiveFill, isActive ? pen : inactivePen, geometry);
            }

            if ((isActive || isUpcoming || isAdiz) && !string.IsNullOrWhiteSpace(airspace.Name))
            {
                if (isUpcoming && !isAdiz) upcomingAirspaces.Add(airspace);
                else AddAirspaceLabel(airspace, radius, opacity, isAdiz);
            }
        }

        // Bookings that have not started give way to everything else, and the next one to start comes first.
        foreach (var airspace in upcomingAirspaces.OrderBy(area => area.ReservationStartUtc))
            AddAirspaceLabel(airspace, radius, opacity, false);
    }

    private static readonly Pen AdizPen = CreateFrozenPen(Color.FromArgb(220, 255, 80, 80), 1.4);
    private static readonly Brush AdizBrush = CreateFrozenBrush(Color.FromArgb(28, 255, 80, 80));
    private static readonly Brush ForbiddenBrush = CreateFrozenBrush(Color.FromArgb(52, 255, 40, 40));

    private void DrawAtcSectors(DrawingContext dc, double radius)
    {
        if (Settings is null || !Settings.ShowAtcSectors) return;
        if (MapColors.Atc(Settings) is var color && color != _atcStyle.Source) _atcStyle = new AtcStyle(color);
        foreach (var sector in AtcSectors ?? [])
        {
            foreach (var polygon in sector.Polygons)
            {
                var projected = ProjectAirspacePolygon(polygon, radius);
                if (projected.Count < 3 || !CanBeSeen(projected)) continue;
                var geometry = BuildAirspaceGeometry(projected);
                dc.PushClip(geometry);
                foreach (var pen in sector.IsApproach ? _atcStyle.ApproachBandPens : _atcStyle.SectorBandPens) dc.DrawGeometry(null, pen, geometry);
                dc.Pop();
                dc.DrawGeometry(null, sector.IsApproach ? _atcStyle.ApproachPen : _atcStyle.SectorPen, geometry);
            }

            if (sector.Location is not { } position) continue;
            var place = ProjectNorthUp(position.LatitudeDeg, position.LongitudeDeg, radius);
            dc.DrawEllipse(_atcStyle.AirportBrush, null, place, 4.5, 4.5);
            if (sector.Services.Length > 0) _airportLabels.Add((place, sector.Services));
        }

        // Where airports are close together, the nearest ones keep their letters.
        _airportLabels.Sort((a, b) => ((Vector)a.Place).LengthSquared.CompareTo(((Vector)b.Place).LengthSquared));
    }

    /// <summary>The open services of each airport under its dot, upright in turns. The map has the airport names.</summary>
    private void DrawAirportLabels(DrawingContext dc, Matrix turn)
    {
        var usedAreas = new List<Rect>(_airportLabels.Count);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, RenderSize.Width, RenderSize.Height)));
        foreach (var (place, services) in _airportLabels)
        {
            var point = turn.Transform(place);
            var letters = _texts.Get(services, _atcStyle.Color, 11, FontWeights.Bold, halo: true);
            var area = new Rect(point.X - letters.Width / 2.0, point.Y + 6, letters.Width, letters.Height);
            if (usedAreas.Any(area.IntersectsWith)) continue;
            letters.Draw(dc, area.Left, area.Top);
            usedAreas.Add(area);
        }

        dc.Pop();
    }

    private List<Point> ProjectAirspacePolygon(AirspacePolygon polygon, double radius)
    {
        var projected = new List<Point>(polygon.Exterior.Count);
        foreach (var coordinate in polygon.Exterior)
        {
            var point = ProjectNorthUp(coordinate.LatitudeDeg, coordinate.LongitudeDeg, radius);
            if (IsDrawableOverlayPoint(point.X, point.Y)) projected.Add(point);
        }

        return projected;
    }

    private static StreamGeometry BuildAirspaceGeometry(IReadOnlyList<Point> points)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(points[0], true, true);
        for (var i = 1; i < points.Count; i++)
        {
            ctx.LineTo(points[i], true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>Whether a shape around the ownship can come into view on any heading.</summary>
    private bool CanBeSeen(IReadOnlyList<Point> points)
    {
        var reach = new Vector(RenderSize.Width, RenderSize.Height).Length / 2.0;
        return Intersects(points, new Rect(-reach, -reach, reach * 2, reach * 2));
    }

    private bool IntersectsViewport(IReadOnlyList<Point> points) => Intersects(points, new Rect(0, 0, RenderSize.Width, RenderSize.Height));

    private static bool Intersects(IReadOnlyList<Point> points, Rect viewport)
    {
        var bounds = new Rect(points[0], points[0]);
        foreach (var point in points)
        {
            bounds.Union(point);
            if (viewport.Contains(point))
            {
                return true;
            }
        }

        return bounds.IntersectsWith(viewport) || bounds.Contains(viewport);
    }

    private static bool IsDrawableOverlayPoint(double x, double y) =>
        double.IsFinite(x) &&
        double.IsFinite(y) &&
        Math.Abs(x) <= MaxOverlayCoordinate &&
        Math.Abs(y) <= MaxOverlayCoordinate;

    private void AddAirspaceLabel(AirspaceArea airspace, double radius, double opacity, bool isAdiz)
    {
        var (count, latitude, longitude) = (0, 0.0, 0.0);
        foreach (var coordinate in airspace.Polygons.SelectMany(p => p.Exterior))
        {
            count++;
            latitude += coordinate.LatitudeDeg;
            longitude += coordinate.LongitudeDeg;
        }

        if (count == 0)
        {
            return;
        }

        latitude /= count;
        longitude /= count;
        var range = GeoMath.DistanceNm(Picture!.Ownship.LatitudeDeg, Picture.Ownship.LongitudeDeg, latitude, longitude);
        if (range > Settings!.SelectedRangeNm)
        {
            return;
        }

        var labelColor = isAdiz
            ? Color.FromRgb(255, 120, 120)
            : WithAlpha(MapColors.Active(Settings), 255, opacity);
        var upcoming = airspace.IsUpcoming && airspace.ReservationStartUtc > DateTimeOffset.UtcNow;
        var color = upcoming ? WithAlpha(MapColors.Upcoming(Settings), 215, opacity) : labelColor;
        IEnumerable<string> titles = upcoming ? AirspaceLabel.UpcomingTitles(airspace) : [airspace.Name];
        if (upcoming && AirspaceLabel.SmallestExtentNm(airspace) * radius / Settings.SelectedRangeNm < AirspaceLabel.EndTimeMinimumPixels && airspace.ReservationEndUtc.HasValue)
            titles = titles.Skip(1);
        _areaLabels.Add(new AreaLabel(ProjectNorthUp(latitude, longitude, radius), titles.ToArray(), AirspaceLabel.Block(airspace), color, upcoming));
    }

    private void DrawAirspaceLabels(DrawingContext dc, Matrix turn)
    {
        var usedAreas = new List<Rect>(_areaLabels.Count);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, RenderSize.Width, RenderSize.Height)));
        foreach (var label in _areaLabels)
        {
            var point = turn.Transform(label.Place);
            var block = label.Block.Length == 0 ? null : _texts.Get(label.Block, label.Color, 11, FontWeights.SemiBold);
            foreach (var titleText in label.Titles)
            {
                var title = _texts.Get(titleText, label.Color, 11, FontWeights.SemiBold);
                var width = Math.Max(title.Width, block?.Width ?? 0);
                var height = title.Height + (block?.Height ?? 0);
                var area = new Rect(point.X - width / 2.0, point.Y - height / 2.0, width, height);
                if (label.GivesWay && usedAreas.Any(area.IntersectsWith)) continue;
                title.Draw(dc, point.X - title.Width / 2.0, area.Top);
                block?.Draw(dc, point.X - block.Width / 2.0, area.Top + title.Height);
                usedAreas.Add(area);
                break;
            }
        }

        dc.Pop();
    }

    private static Color WithScaledAlpha(byte alpha, byte red, byte green, byte blue, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(alpha * opacity, 0, 255), red, green, blue);

    private void DrawBullseye(DrawingContext dc, Point center, double radius, double ownshipHeadingDeg)
    {
        if (Picture is null ||
            Settings is null ||
            !Settings.ShowBullseye ||
            !Settings.BullseyeLatitudeDeg.HasValue ||
            !Settings.BullseyeLongitudeDeg.HasValue)
        {
            return;
        }

        var range = GeoMath.DistanceNm(
            Picture.Ownship.LatitudeDeg,
            Picture.Ownship.LongitudeDeg,
            Settings.BullseyeLatitudeDeg.Value,
            Settings.BullseyeLongitudeDeg.Value);
        if (range > Settings.SelectedRangeNm)
        {
            return;
        }

        var bearing = GeoMath.InitialBearingDeg(
            Picture.Ownship.LatitudeDeg,
            Picture.Ownship.LongitudeDeg,
            Settings.BullseyeLatitudeDeg.Value,
            Settings.BullseyeLongitudeDeg.Value);
        var point = ScopeProjection.ProjectGeographicToScope(
            center.X,
            center.Y,
            radius,
            Picture.Ownship.LatitudeDeg,
            Picture.Ownship.LongitudeDeg,
            Settings.BullseyeLatitudeDeg.Value,
            Settings.BullseyeLongitudeDeg.Value,
            Settings.SelectedRangeNm,
            ownshipHeadingDeg,
            Settings.OrientationMode == ScopeOrientationMode.HeadingUp);
        var p = new Point(point.x, point.y);
        if (!new Rect(0, 0, RenderSize.Width, RenderSize.Height).Contains(p))
        {
            return;
        }

        var brush = new SolidColorBrush(Color.FromRgb(247, 200, 115));
        var pen = new Pen(brush, 1.4);
        dc.DrawEllipse(null, pen, p, 8, 8);
        dc.DrawLine(pen, new Point(p.X - 12, p.Y), new Point(p.X + 12, p.Y));
        dc.DrawLine(pen, new Point(p.X, p.Y - 12), new Point(p.X, p.Y + 12));
        DrawText(dc, FormattableString.Invariant($"BULL {FormatDirection(bearing)}/{range:0.0}"), p.X + 12, p.Y + 8, Color.FromRgb(247, 200, 115), 11, FontWeights.SemiBold);
    }

    private void DrawTargets(DrawingContext dc, Point center, double radius, double ownshipHeadingDeg)
    {
        if (Picture is null || Settings is null)
        {
            return;
        }

        var visibleTargets = Picture.Targets
            .Where(t => t.RangeNm <= Settings.SelectedRangeNm);

        if (Settings.Declutter)
        {
            // Declutter mode keeps the closest non-stale contacts and removes extra noise.
            visibleTargets = visibleTargets
                .Where(t => !t.IsStale)
                .OrderBy(t => t.RangeNm)
                .Take(12);
        }

        var targetsToDraw = visibleTargets.ToList();
        var labelRects = new List<Rect>(targetsToDraw.Count);

        foreach (var target in targetsToDraw)
        {
            var projected = ScopeProjection.ProjectToScope(
                center.X,
                center.Y,
                radius,
                target.RangeNm,
                target.BearingDegTrue,
                Settings.SelectedRangeNm,
                ownshipHeadingDeg,
                Settings.OrientationMode == ScopeOrientationMode.HeadingUp);

            var projectedPoint = new Point(projected.x, projected.y);
            DrawTargetSymbol(
                dc,
                projectedPoint,
                target,
                ownshipHeadingDeg,
                Settings.OrientationMode == ScopeOrientationMode.HeadingUp,
                Settings.TargetSymbolScale);
            if (IsInterceptTarget(target.Id))
            {
                DrawInterceptTargetHighlight(dc, projectedPoint, Settings.TargetSymbolScale);
            }

            _hitTargets.Add((target.Id, projectedPoint));
            var effectiveLabelMode = Settings.LabelMode;
            if (effectiveLabelMode != LabelMode.Off && !IsLabelHidden(target.Id))
            {
                DrawTargetLabel(dc, target, projectedPoint, effectiveLabelMode, labelRects);
            }
        }
    }

    private static readonly Pen TrailPen = CreateFrozenPen(Color.FromArgb(90, 140, 230, 220), 1);

    private void DrawTrails(DrawingContext dc, double radius)
    {
        if (Picture is null || Settings is null || !Settings.TrailsEnabled || Settings.Declutter) return;
        var trails = new StreamGeometry();
        using (var context = trails.Open())
        {
            foreach (var target in Picture.Targets)
            {
                if (target.RangeNm > Settings.SelectedRangeNm || target.History.Count < 2) continue;
                var points = TrailThinner.Thin(target.History, TrailStepPixels * Settings.SelectedRangeNm / radius)
                    .ConvertAll(point => ProjectNorthUp(point.LatitudeDeg, point.LongitudeDeg, radius));
                context.BeginFigure(points[0], isFilled: false, isClosed: false);
                context.PolyLineTo(points.GetRange(1, points.Count - 1), isStroked: true, isSmoothJoin: false);
            }
        }

        trails.Freeze();
        dc.DrawGeometry(null, TrailPen, trails);
    }

    private void DrawTargetSymbol(
        DrawingContext dc,
        Point p,
        ComputedTarget target,
        double ownHeadingDeg,
        bool headingUp,
        double symbolScale)
    {
        var scale = Math.Clamp(symbolScale, 0.6, 1.8);
        var pen = GetSymbolPen(target.Category, target.IsStale, scale);
        DrawTargetHeading(dc, p, target, pen, ownHeadingDeg, headingUp, scale);

        switch (target.Category)
        {
            case TargetCategory.Friend:
                dc.DrawEllipse(null, pen, p, 5 * scale, 5 * scale);
                break;
            case TargetCategory.Enemy:
                dc.DrawLine(pen, new Point(p.X - 5 * scale, p.Y - 5 * scale), new Point(p.X + 5 * scale, p.Y + 5 * scale));
                dc.DrawLine(pen, new Point(p.X - 5 * scale, p.Y + 5 * scale), new Point(p.X + 5 * scale, p.Y - 5 * scale));
                break;
            case TargetCategory.Package:
                DrawDiamond(dc, p, pen, scale);
                break;
            case TargetCategory.Support:
                dc.DrawRectangle(null, pen, new Rect(p.X - 4 * scale, p.Y - 4 * scale, 8 * scale, 8 * scale));
                break;
            default:
                dc.DrawEllipse(pen.Brush, null, p, 2.5 * scale, 2.5 * scale);
                break;
        }
    }

    private bool IsInterceptTarget(string targetId) =>
        !string.IsNullOrWhiteSpace(InterceptTargetId) &&
        string.Equals(InterceptTargetId, targetId, StringComparison.OrdinalIgnoreCase);

    private void DrawIntercept(DrawingContext dc, Point center, double radius, double ownshipHeadingDeg)
    {
        if (Picture is null || Settings is null || string.IsNullOrWhiteSpace(InterceptTargetId))
        {
            return;
        }

        var target = Picture.Targets.FirstOrDefault(t => IsInterceptTarget(t.Id));
        if (target is null || target.RangeNm > Settings.SelectedRangeNm)
        {
            return;
        }

        var targetPoint = ProjectTargetPoint(target, center, radius, ownshipHeadingDeg);
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(255, 210, 90)), 1.4)
        {
            DashStyle = new DashStyle([6, 4], 0)
        };
        dc.DrawLine(pen, center, targetPoint);

        var solution = TacticalInterceptCalculator.Calculate(Picture.Ownship, target);
        if (solution.HasSolution)
        {
            var interceptPoint = ProjectGeographicPoint(
                solution.LatitudeDeg,
                solution.LongitudeDeg,
                center,
                radius,
                ownshipHeadingDeg,
                clampToRange: false);
            if (IsDrawableOverlayPoint(interceptPoint.X, interceptPoint.Y) &&
                IntersectsViewport([center, interceptPoint]))
            {
                var pointPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 210, 90)), 1.5);
                dc.DrawEllipse(null, pointPen, interceptPoint, 7, 7);
                dc.DrawLine(pointPen, new Point(interceptPoint.X - 10, interceptPoint.Y), new Point(interceptPoint.X + 10, interceptPoint.Y));
                dc.DrawLine(pointPen, new Point(interceptPoint.X, interceptPoint.Y - 10), new Point(interceptPoint.X, interceptPoint.Y + 10));
                dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 210, 90)), 1), targetPoint, interceptPoint);
            }
        }

        DrawInterceptReadout(dc, target, solution, center);
    }

    // The same as drawTankerTracks on the tablet.
    private void DrawTankerTracks(DrawingContext dc, Point center, double radius, double ownshipHeadingDeg)
    {
        if (Picture is null || Settings is null || TankerTracks is not { Count: > 0 } tracks) return;
        Point Project(AarMapPoint at) => ProjectGeographicPoint(at.LatitudeDeg, at.LongitudeDeg, center, radius, ownshipHeadingDeg, clampToRange: false);
        foreach (var track in tracks)
        {
            var points = track.Points.Select(Project).ToArray();
            if (points.Length == 0 || !points.All(point => IsDrawableOverlayPoint(point.X, point.Y))) continue;
            var outline = new StreamGeometry();
            using (var context = outline.Open())
            {
                context.BeginFigure(points[0], isFilled: false, isClosed: true);
                context.PolyLineTo(points[1..], isStroked: true, isSmoothJoin: true);
            }
            outline.Freeze();
            dc.DrawGeometry(null, TrackPen, outline);
            dc.DrawEllipse(TrackPen.Brush, null, points[0], 3.5, 3.5);
            var (from, to) = (Project(track.ArrowFrom), Project(track.ArrowTo));
            var way = to - from;
            if (way.Length > 0.01)
            {
                way.Normalize();
                var across = new Vector(-way.Y, way.X);
                dc.DrawLine(TrackPen, from + way * 6, from - way * 4 + across * 6);
                dc.DrawLine(TrackPen, from + way * 6, from - way * 4 - across * 6);
            }
            var label = Project(track.LabelAt);
            // 12 pixels of Consolas are 6.6 wide.
            var labelWidth = Math.Max(track.Title.Length, track.Detail.Length) * 6.6 + 8;
            dc.DrawRectangle(TrackLabelBack, null, new Rect(label.X - labelWidth / 2, label.Y - 17, labelWidth, 34));
            DrawCenteredText(dc, track.Title, label.X, label.Y - 8, TrackColor, 12, FontWeights.Bold);
            DrawCenteredText(dc, track.Detail, label.X, label.Y + 8, TrackColor, 12, FontWeights.Bold);
        }
    }

    private void DrawStationMarks(DrawingContext dc, Point center, double radius, double ownshipHeadingDeg)
    {
        if (Settings is null || StationMarks is not { Count: > 0 } marks) return;
        foreach (var mark in marks)
        {
            var at = ProjectGeographicPoint(mark.At.LatitudeDeg, mark.At.LongitudeDeg, center, radius, ownshipHeadingDeg, clampToRange: false);
            if (!((at - center).Length <= radius)) continue;
            var direction = (mark.DirectionDeg - (Settings.OrientationMode == ScopeOrientationMode.HeadingUp ? ownshipHeadingDeg : 0)) * Math.PI / 180;
            at += new Vector(Math.Sin(direction), -Math.Cos(direction)) * 24;
            dc.DrawRectangle(TrackLabelBack, TrackPen, new Rect(at.X - 8, at.Y - 8, 16, 16));
            DrawCenteredText(dc, mark.Letter, at.X, at.Y, TrackColor, 12, FontWeights.Bold);
        }
    }

    private static readonly Color TrackColor = Color.FromRgb(125, 190, 255);
    private static readonly Brush TrackLabelBack = CreateFrozenBrush(Color.FromArgb(210, 5, 16, 20));
    private static readonly Pen TrackPen = CreateFrozenPen(TrackColor, 1.6);

    private Point ProjectTargetPoint(ComputedTarget target, Point center, double radius, double ownshipHeadingDeg)
    {
        var projected = ScopeProjection.ProjectToScope(
            center.X,
            center.Y,
            radius,
            target.RangeNm,
            target.BearingDegTrue,
            Settings!.SelectedRangeNm,
            ownshipHeadingDeg,
            Settings.OrientationMode == ScopeOrientationMode.HeadingUp);
        return new Point(projected.x, projected.y);
    }

    private Point ProjectGeographicPoint(
        double latitudeDeg,
        double longitudeDeg,
        Point center,
        double radius,
        double ownshipHeadingDeg,
        bool clampToRange)
    {
        var point = ScopeProjection.ProjectGeographicToScope(
            center.X,
            center.Y,
            radius,
            Picture!.Ownship.LatitudeDeg,
            Picture.Ownship.LongitudeDeg,
            latitudeDeg,
            longitudeDeg,
            Settings!.SelectedRangeNm,
            ownshipHeadingDeg,
            Settings.OrientationMode == ScopeOrientationMode.HeadingUp,
            clampToRange);
        return new Point(point.x, point.y);
    }

    private void DrawInterceptTargetHighlight(DrawingContext dc, Point point, double targetSymbolScale)
    {
        var scale = Math.Clamp(targetSymbolScale, 0.6, 1.8);
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(255, 210, 90)), 1.4);
        dc.DrawRectangle(null, pen, new Rect(point.X - 11 * scale, point.Y - 11 * scale, 22 * scale, 22 * scale));
    }

    private void DrawInterceptReadout(DrawingContext dc, ComputedTarget target, InterceptSolution solution, Point scopeCenter)
    {
        var text = solution.HasSolution
            ? $"INT {target.DisplayName} HDG {FormatDirection(solution.HeadingDeg)} TTI {FormatInterceptTime(solution.TimeSeconds)}"
            : $"INT {target.DisplayName} NO INT";
        DrawBottomReadout(dc, text, scopeCenter.X, RenderSize.Height - 24.0, solution.HasSolution ? Color.FromRgb(255, 225, 120) : Color.FromRgb(255, 125, 125));
    }

    private void DrawBottomReadout(DrawingContext dc, string text, double centerX, double y, Color foreground)
    {
        var formatted = _texts.Get(text, foreground, 14, FontWeights.Bold);
        var point = new Point(centerX - formatted.Width / 2.0, y - formatted.Height);
        if (RenderSize.Width > 0)
        {
            point.X = Math.Clamp(point.X, 2, Math.Max(2, RenderSize.Width - formatted.Width - 18));
        }

        dc.DrawRoundedRectangle(
            ReadoutBrush,
            ReadoutPen,
            new Rect(point.X - 8, point.Y - 3, formatted.Width + 16, formatted.Height + 6),
            2,
            2);
        formatted.Draw(dc, point.X, point.Y);
    }

    private static string FormatInterceptTime(double seconds)
    {
        var totalSeconds = Math.Max(0, (int)Math.Round(seconds));
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    private static void DrawTargetHeading(
        DrawingContext dc,
        Point p,
        ComputedTarget target,
        Pen pen,
        double ownHeadingDeg,
        bool headingUp,
        double symbolScale)
    {
        if (!target.HeadingDeg.HasValue)
        {
            return;
        }

        var displayHeading = headingUp
            ? GeoMath.NormalizeDegrees(target.HeadingDeg.Value - ownHeadingDeg)
            : GeoMath.NormalizeDegrees(target.HeadingDeg.Value);
        var rad = displayHeading * System.Math.PI / 180.0;
        var length = 12.0 * symbolScale;
        var end = new Point(
            p.X + length * System.Math.Sin(rad),
            p.Y - length * System.Math.Cos(rad));
        dc.DrawLine(pen, p, end);
    }

    private void DrawTargetLabel(
        DrawingContext dc,
        ComputedTarget target,
        Point symbolPoint,
        LabelMode mode,
        ICollection<Rect> occupiedRects)
    {
        var lines = BuildTargetLabelLines(target, mode);
        if (lines.Count == 0)
        {
            return;
        }

        var placement = FindLabelPlacement(symbolPoint, lines, occupiedRects);
        var finalPlacement = ApplyLabelOffset(target.Id, placement);
        DrawLabelBox(dc, finalPlacement.Lines, finalPlacement, TargetLabelBackgroundOpacity);
        DrawLeaderLine(dc, symbolPoint, finalPlacement.Bounds);
        occupiedRects.Add(finalPlacement.Bounds);
        var currentOffset = new Vector(
            finalPlacement.Bounds.X - placement.Bounds.X,
            finalPlacement.Bounds.Y - placement.Bounds.Y);
        _hitLabels.Add(new HitLabel(target.Id, symbolPoint, placement.Bounds.TopLeft, finalPlacement.Bounds, currentOffset));
    }

    private static void DrawDiamond(DrawingContext dc, Point p, Pen pen, double symbolScale)
    {
        var size = 6 * symbolScale;
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(p.X, p.Y - size), false, true);
        ctx.LineTo(new Point(p.X + size, p.Y), true, false);
        ctx.LineTo(new Point(p.X, p.Y + size), true, false);
        ctx.LineTo(new Point(p.X - size, p.Y), true, false);
        dc.DrawGeometry(null, pen, g);
    }

    private readonly Dictionary<(TargetCategory Category, bool IsStale, double Scale), Pen> _symbolPens = [];

    private Pen GetSymbolPen(TargetCategory category, bool isStale, double scale)
    {
        if (_symbolPens.TryGetValue((category, isStale, scale), out var pen)) return pen;
        // Dragging the size slider leaves a pen for each step.
        if (_symbolPens.Count > 100) _symbolPens.Clear();
        var brush = new SolidColorBrush(GetColor(category)) { Opacity = isStale ? 0.4 : 1.0 };
        pen = new Pen(brush, 1.5 * scale);
        pen.Freeze();
        return _symbolPens[(category, isStale, scale)] = pen;
    }

    private static Color GetColor(TargetCategory category) =>
        category switch
        {
            TargetCategory.Friend => Color.FromRgb(120, 220, 255),
            TargetCategory.Enemy => Color.FromRgb(255, 95, 95),
            TargetCategory.Package => Color.FromRgb(80, 240, 170),
            TargetCategory.Support => Color.FromRgb(240, 200, 100),
            TargetCategory.Stale => Color.FromRgb(180, 180, 180),
            _ => Color.FromRgb(240, 245, 244)
        };

    private void DrawCenteredText(DrawingContext dc, string text, double x, double y, Color color, double size, FontWeight weight)
    {
        var ready = _texts.Get(text, color, size, weight);
        ready.Draw(dc, x - ready.Width / 2.0, y - ready.Height / 2.0);
    }

    private void DrawText(DrawingContext dc, string text, double x, double y, Color color, double size, FontWeight weight) =>
        _texts.Get(text, color, size, weight).Draw(dc, x, y);

    private double DisplayDirectionVariationDeg =>
        Settings?.DirectionReferenceMode == DirectionReferenceMode.Magnetic &&
        Picture?.Ownship.MagneticVariationDeg.HasValue == true
            ? Picture.Ownship.MagneticVariationDeg.Value
            : 0;

    private string DirectionSuffix =>
        Settings?.DirectionReferenceMode == DirectionReferenceMode.Magnetic &&
        Picture?.Ownship.MagneticVariationDeg.HasValue == true
            ? "M"
            : "T";

    private string FormatDirection(double trueDirectionDeg)
    {
        var rounded = (int)Math.Round(GeoMath.NormalizeDegrees(trueDirectionDeg - DisplayDirectionVariationDeg)) % 360;
        return $"{rounded:000}{DirectionSuffix}";
    }

    private IReadOnlyList<LabelLine> BuildTargetLabelLines(ComputedTarget target, LabelMode mode)
    {
        var altitude = AviationFormat.RelativeAltitudeHundreds(target.RelativeAltitudeFt);
        var min = FormattableString.Invariant($"{target.DisplayName} {target.RangeNm:0.0} {altitude}");
        var primary = new LabelLine(target.IsStale ? $"{min} STALE" : min, Colors.PaleTurquoise, 14, FontWeights.Normal);

        if (target.IsStale || mode == LabelMode.Minimal)
        {
            return [primary];
        }

        var aspect = target.HeadingDeg.HasValue
            ? AviationFormat.TargetAspect(target.HeadingDeg.Value, target.BearingDegTrue)
            : "---";
        var heading = target.HeadingDeg.HasValue ? FormatDirection(target.HeadingDeg.Value) : "---";
        var closure = TrafficRepository.FormatClosureLabel(target.ClosureKt);
        var full = $"{aspect,-5} {heading} {closure}";
        var secondary = new LabelLine(full, Colors.LightGray, 12, FontWeights.Normal);
        return [primary, secondary];
    }

    private LabelPlacement FindLabelPlacement(
        Point symbolPoint,
        IReadOnlyList<LabelLine> lines,
        ICollection<Rect> occupiedRects)
    {
        var layout = MeasureLabel(lines);
        var viewport = new Rect(0, 0, RenderSize.Width, RenderSize.Height);
        var candidateOffsets = new[]
        {
            new Vector(LabelMargin, -14),
            new Vector(LabelMargin, 10),
            new Vector(-(layout.Size.Width + LabelMargin), -14),
            new Vector(-(layout.Size.Width + LabelMargin), 10),
            new Vector(LabelMargin, -(layout.Size.Height + 6)),
            new Vector(-(layout.Size.Width / 2.0), -(layout.Size.Height + 12)),
            new Vector(-(layout.Size.Width / 2.0), 12),
            new Vector(-(layout.Size.Width + LabelMargin), -(layout.Size.Height + 6))
        };

        for (var pass = 0; pass < 24; pass++)
        {
            var extraShift = pass * (layout.Size.Height + LabelSeparation);
            foreach (var baseOffset in candidateOffsets)
            {
                var offset = baseOffset;
                if (pass > 0)
                {
                    var direction = baseOffset.Y <= 0 ? -1.0 : 1.0;
                    offset.Y += direction * extraShift;
                }

                var candidate = new Rect(symbolPoint + offset, layout.Size);
                candidate = ClampToViewport(candidate, viewport);
                if (OverlapsAny(candidate, occupiedRects))
                {
                    continue;
                }

                return new LabelPlacement(candidate, layout.Lines);
            }
        }

        var fallback = ClampToViewport(new Rect(symbolPoint + new Vector(LabelMargin, -14), layout.Size), viewport);
        for (var i = 0; i < 64 && OverlapsAny(fallback, occupiedRects); i++)
        {
            fallback = ClampToViewport(
                new Rect(fallback.X, fallback.Bottom + LabelSeparation, fallback.Width, fallback.Height),
                viewport);
        }

        return new LabelPlacement(fallback, layout.Lines);
    }

    private LabelPlacement ApplyLabelOffset(string targetId, LabelPlacement placement)
    {
        var viewport = new Rect(0, 0, RenderSize.Width, RenderSize.Height);
        var offset = GetLabelOffset(targetId);
        var adjusted = new Rect(placement.Bounds.TopLeft + offset, placement.Bounds.Size);
        adjusted = ClampToViewport(adjusted, viewport);
        return placement with { Bounds = adjusted };
    }

    private MeasuredLabel MeasureLabel(IReadOnlyList<LabelLine> lines)
    {
        var measured = new List<MeasuredLabelLine>(lines.Count);
        var width = 0.0;
        var textHeight = 0.0;

        foreach (var line in lines)
        {
            var formatted = _texts.Get(line.Text, line.Color, line.Size, line.Weight);
            measured.Add(new MeasuredLabelLine(line, formatted));
            width = Math.Max(width, formatted.Width);
            textHeight += formatted.Height;
        }

        if (measured.Count > 1)
        {
            textHeight += LabelLineGap * (measured.Count - 1);
        }

        var totalSize = new Size(
            width + (LabelPaddingX * 2),
            textHeight + (LabelPaddingY * 2));

        return new MeasuredLabel(totalSize, measured);
    }

    private (double Opacity, Brush Background, Pen Border)? _labelBox;

    private void DrawLabelBox(
        DrawingContext dc,
        IReadOnlyList<MeasuredLabelLine> lines,
        LabelPlacement placement,
        double backgroundOpacity)
    {
        var opacity = Math.Clamp(backgroundOpacity, 0.0, 1.0);
        if (opacity > 0.01)
        {
            if (_labelBox is not { } box || box.Opacity != opacity)
            {
                _labelBox = box = (opacity, CreateFrozenBrush(WithScaledAlpha(168, 3, 10, 16, opacity)),
                    CreateFrozenPen(WithScaledAlpha(96, 110, 180, 170, opacity), 1));
            }

            dc.DrawRoundedRectangle(box.Background, box.Border, placement.Bounds, 3, 3);
        }

        var y = placement.Bounds.Y + LabelPaddingY;
        foreach (var line in lines)
        {
            line.Formatted.Draw(dc, placement.Bounds.X + LabelPaddingX, y);
            y += line.Formatted.Height + LabelLineGap;
        }
    }

    private static readonly Pen LeaderPen = CreateFrozenPen(Color.FromArgb(110, 120, 210, 200), 0.8);

    private static void DrawLeaderLine(DrawingContext dc, Point symbolPoint, Rect labelRect)
    {
        var anchor = new Point(
            Math.Clamp(symbolPoint.X, labelRect.Left, labelRect.Right),
            Math.Clamp(symbolPoint.Y, labelRect.Top, labelRect.Bottom));

        if ((anchor - symbolPoint).Length < 2)
        {
            return;
        }

        dc.DrawLine(LeaderPen, symbolPoint, anchor);
    }

    private static Rect ClampToViewport(Rect rect, Rect viewport)
    {
        var x = Math.Clamp(rect.X, viewport.Left, Math.Max(viewport.Left, viewport.Right - rect.Width));
        var y = Math.Clamp(rect.Y, viewport.Top, Math.Max(viewport.Top, viewport.Bottom - rect.Height));
        return new Rect(x, y, rect.Width, rect.Height);
    }

    private static bool OverlapsAny(Rect candidate, ICollection<Rect> occupiedRects)
    {
        foreach (var rect in occupiedRects)
        {
            if (candidate.IntersectsWith(rect))
            {
                return true;
            }
        }

        return false;
    }

    private double GetPixelsPerDip()
    {
        try
        {
            return VisualTreeHelper.GetDpi(this).PixelsPerDip;
        }
        catch
        {
            return 1.0;
        }
    }

    // Over the map, the scope has no background of its own, and a click between its symbols would miss it.
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) =>
        BullseyeSelectionArmed
            ? new PointHitTestResult(this, hitTestParameters.HitPoint)
            : base.HitTestCore(hitTestParameters);

    private void PickBullseye(Point pos)
    {
        if (Picture is null || Settings is null) return;
        var own = Picture.Ownship;
        var (latitudeDeg, longitudeDeg) = ScopeProjection.UnprojectFromScope(
            pos.X,
            pos.Y,
            RenderSize.Width / 2.0,
            RenderSize.Height / 2.0,
            GetCompassRadius(),
            own.LatitudeDeg,
            own.LongitudeDeg,
            Settings.SelectedRangeNm,
            GetDisplayedHeadingDeg(Picture),
            Settings.OrientationMode == ScopeOrientationMode.HeadingUp);
        // A bullseye outside the range is not drawn, so the click would seem to do nothing.
        if (GeoMath.DistanceNm(own.LatitudeDeg, own.LongitudeDeg, latitudeDeg, longitudeDeg) > Settings.SelectedRangeNm) return;
        BullseyePicked?.Invoke(this, new ScopeBullseyePickedEventArgs(latitudeDeg, longitudeDeg));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        var pos = e.GetPosition(this);
        if (BullseyeSelectionArmed && e.ChangedButton == MouseButton.Left)
        {
            PickBullseye(pos);
            e.Handled = true;
            return;
        }

        var labelHit = _hitLabels.LastOrDefault(t => t.Bounds.Contains(pos));
        if (labelHit is not null)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                if (InterceptSelectionArmed)
                {
                    TargetClicked?.Invoke(this, new ScopeTargetClickEventArgs(labelHit.TargetId, e.ChangedButton));
                    e.Handled = true;
                    return;
                }

                CaptureMouse();
                _dragState = new DragState(labelHit.TargetId, pos, labelHit.BaseTopLeft, labelHit.CurrentOffset);
                e.Handled = true;
                return;
            }

            if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
            {
                TargetClicked?.Invoke(this, new ScopeTargetClickEventArgs(labelHit.TargetId, e.ChangedButton));
                e.Handled = true;
                return;
            }
        }

        var hit = _hitTargets
            .Select(t => (t.id, distance: (t.point - pos).Length))
            .OrderBy(t => t.distance)
            .FirstOrDefault();

        var targetHitRadius = 14 * Math.Clamp(Settings?.TargetSymbolScale ?? 1.0, 0.6, 1.8);
        if (!string.IsNullOrWhiteSpace(hit.id) && hit.distance <= targetHitRadius)
        {
            TargetClicked?.Invoke(this, new ScopeTargetClickEventArgs(hit.id, e.ChangedButton));
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragState is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragState is null || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        var offset = GetLabelOffset(_dragState.TargetId);
        LabelMoved?.Invoke(this, new ScopeLabelMovedEventArgs(_dragState.TargetId, offset.X, offset.Y));
        _dragState = null;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private bool IsLabelHidden(string targetId) =>
        ManualTargetMetadata is not null &&
        ManualTargetMetadata.TryGetValue(targetId, out var metadata) &&
        metadata.LabelHidden;

    private Vector GetLabelOffset(string targetId)
    {
        if (_dragState is not null && string.Equals(_dragState.TargetId, targetId, StringComparison.OrdinalIgnoreCase))
        {
            var mousePosition = Mouse.GetPosition(this);
            return _dragState.StartOffset + (mousePosition - _dragState.StartPosition);
        }

        if (ManualTargetMetadata is not null &&
            ManualTargetMetadata.TryGetValue(targetId, out var metadata))
        {
            return new Vector(metadata.LabelOffsetX, metadata.LabelOffsetY);
        }

        return new Vector();
    }

    private sealed record LayerKey(
        object Targets,
        object? Airspaces,
        object? AtcSectors,
        double LatitudeDeg,
        double LongitudeDeg,
        double Radius,
        Size Size,
        int SelectedRangeNm,
        double AirspaceOpacity,
        bool ShowAirspaces,
        bool ShowOnlyActive,
        bool ShowUpcoming,
        bool ShowAtcSectors,
        bool ShowTrails,
        MapColor ActiveColor,
        MapColor UpcomingColor,
        MapColor AtcColor);

    private sealed record AreaLabel(Point Place, IReadOnlyList<string> Titles, string Block, Color Color, bool GivesWay);
    private sealed record LabelLine(string Text, Color Color, double Size, FontWeight Weight);
    private sealed record MeasuredLabelLine(LabelLine Line, ScopeText Formatted);
    private sealed record MeasuredLabel(Size Size, IReadOnlyList<MeasuredLabelLine> Lines);
    private sealed record LabelPlacement(Rect Bounds, IReadOnlyList<MeasuredLabelLine> Lines);
    private sealed record HitLabel(string TargetId, Point SymbolPoint, Point BaseTopLeft, Rect Bounds, Vector CurrentOffset);
    private sealed record DragState(string TargetId, Point StartPosition, Point BaseTopLeft, Vector StartOffset);
}
