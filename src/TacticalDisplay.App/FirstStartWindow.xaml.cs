using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App;

/// <summary>Helps a new user to choose the simulator, sign in, and see that the connections work.</summary>
public partial class FirstStartWindow : Window
{
    private readonly FirstStartViewModel _guide;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public FirstStartWindow(MainViewModel viewModel, CloudSettingsViewModel cloud, bool isFirstStart)
    {
        InitializeComponent();
        DataContext = _guide = new FirstStartViewModel(viewModel, cloud, isFirstStart);
        _timer.Tick += (_, _) => _guide.Refresh();
        Loaded += (_, _) =>
        {
            _timer.Start();
            _ = _guide.Cloud.InitializeAsync(CancellationToken.None);
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _guide.Dispose();
        };
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => _guide.GoBack();

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await _guide.GoOnAsync()) Close();
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("App", $"First-start guide failed | {ex}");
            MessageBox.Show(this, $"The simulator could not be changed.\n\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDiagnosticsYesClick(object sender, RoutedEventArgs e) => Finish(true);
    private void OnDiagnosticsNoClick(object sender, RoutedEventArgs e) => Finish(false);

    private void Finish(bool allowDiagnostics)
    {
        _guide.AnswerDiagnostics(allowDiagnostics);
        Close();
    }

    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        await _guide.SignInAsync(uri => Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true }));
        // The browser is in front after the sign-in.
        if (IsVisible) Activate();
    }

    private void OnCancelSignInClick(object sender, RoutedEventArgs e) => _guide.CancelSignIn();
}
