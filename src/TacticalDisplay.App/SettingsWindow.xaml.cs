using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App;

/// <summary>The settings in their own window beside the scope. Changes apply at once and are saved when it closes.</summary>
public partial class SettingsWindow : Window
{
    private static int _lastTab;
    private readonly MainViewModel _viewModel;
    private readonly GlobalHotkeyService _hotkeyService;

    public SettingsWindow(MainViewModel viewModel, GlobalHotkeyService hotkeyService)
    {
        InitializeComponent();
        _hotkeyService = hotkeyService;
        DataContext = _viewModel = viewModel;
        Tabs.SelectedIndex = Math.Clamp(_lastTab, 0, Tabs.Items.Count - 1);
        StartHotkeys();
        var settings = viewModel.Settings;
        Width = Math.Max(settings.SettingsWindowWidth, MinWidth);
        Height = Math.Max(settings.SettingsWindowHeight, MinHeight);
        if (settings is { SettingsWindowLeft: { } left, SettingsWindowTop: { } top })
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top) = (left, top);
        }
    }

    public event EventHandler? OpenCloudRequested;
    public event EventHandler? FlightReportsRequested;
    public event EventHandler? ReplayFileRequested;
    public event EventHandler? FirstStartGuideRequested;
    public event EventHandler? InstallFinalVersionRequested;
    public event EventHandler? DebugReportRequested;
    /// <summary>Checks for a newer version, offers it, and tells the result in words.</summary>
    public Func<Action<string>, Task>? CheckForUpdates { get; set; }

    private void OnFirstStartGuideClick(object sender, RoutedEventArgs e) => FirstStartGuideRequested?.Invoke(this, EventArgs.Empty);
    private void OnOpenCloudClick(object sender, RoutedEventArgs e) => OpenCloudRequested?.Invoke(this, EventArgs.Empty);
    private void OnReplayClicked(object sender, RoutedEventArgs e) => ReplayFileRequested?.Invoke(this, EventArgs.Empty);
    private void OnFlightReportsClicked(object sender, RoutedEventArgs e) => FlightReportsRequested?.Invoke(this, EventArgs.Empty);

    private void OnInstallFinalVersionClicked(object sender, RoutedEventArgs e) => InstallFinalVersionRequested?.Invoke(this, EventArgs.Empty);
    private async void OnCheckForUpdatesClicked(object sender, RoutedEventArgs e)
    {
        if (CheckForUpdates is not { } check) return;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateCheckStatusText.Visibility = Visibility.Visible;
        await check(text => UpdateCheckStatusText.Text = text);
        CheckForUpdatesButton.IsEnabled = true;
    }

    private void OnSendDebugReportClicked(object sender, RoutedEventArgs e) => DebugReportRequested?.Invoke(this, EventArgs.Empty);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // The screen where the window was may be gone.
        if (WindowStartupLocation != WindowStartupLocation.Manual || Owner is null || MonitorFromWindow(new WindowInteropHelper(this).Handle, 0) != IntPtr.Zero) return;
        var owner = Owner.WindowState == WindowState.Normal ? new Rect(Owner.Left, Owner.Top, Owner.ActualWidth, Owner.ActualHeight) : SystemParameters.WorkArea;
        Left = owner.Left + Math.Max(0, (owner.Width - Width) / 2);
        Top = owner.Top + Math.Max(0, (owner.Height - Height) / 2);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        // Some text boxes hand over their text only when they lose the focus.
        (FocusManager.GetFocusedElement(this) as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _lastTab = Tabs.SelectedIndex;
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty)
        {
            var settings = _viewModel.Settings;
            (settings.SettingsWindowLeft, settings.SettingsWindowTop) = (bounds.Left, bounds.Top);
            (settings.SettingsWindowWidth, settings.SettingsWindowHeight) = (bounds.Width, bounds.Height);
        }

        _viewModel.OnSettingsClosed();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
}
