using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TacticalDisplay.App.Controls;

/// <summary>A page that fits the view, and can be enlarged with the wheel or the buttons and moved by dragging.</summary>
public sealed class PdfPageView : ScrollViewer
{
    private const double MaximumZoom = 8;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(BitmapSource), typeof(PdfPageView), new PropertyMetadata(null, (view, _) => ((PdfPageView)view).OnSourceChanged()));

    private readonly Image _image = new() { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    // Stays when the page turns, so that a map book can be read enlarged.
    private double _zoom = 1;
    private Point? _dragFrom;

    public PdfPageView()
    {
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        HorizontalScrollBarVisibility = VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        PanningMode = PanningMode.Both;
        // The keys belong to the hotkeys.
        Focusable = false;
        Background = Brushes.Transparent;
        Content = _image;
        SizeChanged += (_, _) => FitImage();
    }

    public BitmapSource? Source
    {
        get => (BitmapSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public void ZoomBy(double factor) => ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);

    public void Fit()
    {
        _zoom = 1;
        FitImage();
    }

    private void OnSourceChanged()
    {
        _image.Source = Source;
        FitImage();
        ScrollToTop();
    }

    private void FitImage()
    {
        if (Source is not { PixelWidth: > 0, PixelHeight: > 0 } source || ActualWidth <= 0 || ActualHeight <= 0) return;
        var scale = Math.Min(ActualWidth / source.PixelWidth, ActualHeight / source.PixelHeight) * _zoom;
        _image.Width = source.PixelWidth * scale;
        _image.Height = source.PixelHeight * scale;
    }

    /// <summary>The place under the pointer stays where it is.</summary>
    private void ZoomAt(Point center, double factor)
    {
        if (Source is null || _image.ActualWidth <= 0 || _image.ActualHeight <= 0) return;
        var before = TranslatePoint(center, _image);
        var (x, y) = (before.X / _image.ActualWidth, before.Y / _image.ActualHeight);
        _zoom = Math.Clamp(_zoom * factor, 1, MaximumZoom);
        FitImage();
        UpdateLayout();
        var after = _image.TranslatePoint(new Point(x * _image.ActualWidth, y * _image.ActualHeight), this);
        ScrollToHorizontalOffset(HorizontalOffset + after.X - center.X);
        ScrollToVerticalOffset(VerticalOffset + after.Y - center.Y);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ZoomAt(e.GetPosition(this), Math.Pow(1.2, e.Delta / 120.0));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_zoom <= 1 || !CaptureMouse()) return;
        _dragFrom = e.GetPosition(this);
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragFrom is not { } from) return;
        var at = e.GetPosition(this);
        ScrollToHorizontalOffset(HorizontalOffset + from.X - at.X);
        ScrollToVerticalOffset(VerticalOffset + from.Y - at.Y);
        _dragFrom = at;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragFrom is not null) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragFrom = null;
        Cursor = null;
    }
}
