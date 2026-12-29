using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App;

/// <summary>The collections of VTSD Cloud, as a tab of the settings. The choices are saved when the tab or the settings are left.</summary>
public partial class CloudSettingsView : UserControl
{
    private readonly CancellationTokenSource _closed = new();
    private bool _isOpen;

    public CloudSettingsView()
    {
        InitializeComponent();
        // A tab is loaded each time it is selected, and unloaded when another one is.
        Loaded += async (_, _) =>
        {
            if (_isOpen || _closed.IsCancellationRequested) return;
            _isOpen = true;
            await ViewModel.InitializeAsync(_closed.Token);
        };
        Unloaded += async (_, _) => await LeaveAsync();
    }

    private CloudSettingsViewModel ViewModel => (CloudSettingsViewModel)DataContext;
    private Window Owner => Window.GetWindow(this);

    public event EventHandler? SignInRequested;
    /// <summary>Other shared maps and kneepads may be shown now.</summary>
    public event EventHandler? ContentChanged;

    public Task CloseAsync()
    {
        _closed.Cancel();
        return LeaveAsync();
    }

    private async Task LeaveAsync()
    {
        if (!_isOpen) return;
        _isOpen = false;
        if (await SaveAsync()) ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<bool> SaveAsync()
    {
        try
        {
            await ViewModel.SaveSettingsAsync();
            return true;
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("Cloud", $"Cloud settings could not be saved | {ex}");
            MessageBox.Show($"Cloud settings could not be saved.\n\n{ex.Message}", "VTSD Cloud", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void OnSignIn(object sender, RoutedEventArgs e) => SignInRequested?.Invoke(this, EventArgs.Empty);

    private async void OnSync(object sender, RoutedEventArgs e)
    {
        // The new list gets its choices from the saved ones.
        if (ViewModel.IsBusy || !await SaveAsync()) return;
        await ViewModel.SyncAsync(_closed.Token);
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void OnRedeem(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsSignedIn)
        {
            SignInRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var dialog = new InputDialog("Redeem share code", "Share code:") { Owner = Owner };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Value) || !await SaveAsync()) return;
        var collection = await ViewModel.RedeemAsync(dialog.Value, _closed.Token);
        if (collection is null) return;
        if (!ViewModel.AutoSyncEnabled && !_closed.IsCancellationRequested && MessageBox.Show($"Sync '{collection.Name}' for offline use now?", "VTSD Cloud",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await ViewModel.SyncCollectionAsync(collection, _closed.Token);
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDashboard(object sender, RoutedEventArgs e) => OpenBrowser(DashboardUri);

    private void OnManageCollection(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedCollection is { } collection)
            OpenBrowser(new Uri(DashboardUri, $"collections/{Uri.EscapeDataString(collection.Slug)}"));
    }

    private async void OnOpenKneepad(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedCollection is not { ShowKneepadPages: true } collection) return;
        var pages = CloudBootstrapper.Provider.GetRequiredService<CloudContentStore>().GetPages(collection.Slug);
        new KneepadLibraryWindow(collection.Name, pages) { Owner = Owner }.Show();
        await ViewModel.TrackKneepadOpenedAsync(CancellationToken.None);
    }

    private static Uri DashboardUri => CloudBootstrapper.Provider.GetRequiredService<CloudOptions>().DashboardUri;
    private static void OpenBrowser(Uri uri) => Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
}
