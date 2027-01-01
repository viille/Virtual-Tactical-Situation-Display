using System.IO;
using System.Windows;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App;

/// <summary>Asks once about each new crash whether a report may be sent.</summary>
public partial class CrashReportDialog : Window
{
    private const string AsusOverlayModule = "GTIII-OSD64.dll";
    private readonly CrashNotice _notice;
    private readonly DebugReportUploadService _uploadService;
    private readonly CancellationTokenSource _cancellation = new();

    public CrashReportDialog(CrashNotice notice, DebugReportUploadService uploadService)
    {
        InitializeComponent();
        _notice = notice;
        _uploadService = uploadService;
        CrashList.ItemsSource = notice.Groups;
        ReportBox.Text = notice.Report;
        if (notice.Groups.Any(group => group.Signature.StartsWith(AsusOverlayModule, StringComparison.OrdinalIgnoreCase))) OverlayHint.Visibility = Visibility.Visible;
        if (notice.DumpPath is not { } dump) return;
        IncludeDumpCheck.Content = $"Also send the crash dump ({new FileInfo(dump).Length / 1048576.0:0.#} MB)";
        DumpPanel.Visibility = Visibility.Visible;
    }

    protected override void OnClosed(EventArgs e)
    {
        _cancellation.Cancel();
        // Closing VTSD is not an answer, so the next start asks again.
        if (Owner is not MainWindow { IsClosing: true }) CrashHistory.MarkHandled(_notice);
        base.OnClosed(e);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();

    private async void OnSendClicked(object sender, RoutedEventArgs e)
    {
        SendButton.IsEnabled = IncludeDumpCheck.IsEnabled = false;
        StatusText.Text = "Sending...";
        try
        {
            using var report = await _uploadService.PrepareAsync(
                new DebugReportOptions(false, false, false, _notice.Description, IncludeDumpCheck.IsChecked == true, _notice.Report), _cancellation.Token);
            if (report.SizeBytes > DebugReportUploadService.MaxUploadBytes) throw new InvalidOperationException("The crash dump is too large to send. Leave it out.");
            await _uploadService.UploadAsync(report, _cancellation.Token);
            StatusText.Text = "The report was sent. Thank you.";
            CloseButton.Content = "CLOSE";
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("CrashNotice", $"Crash report was not sent | {ex.GetType().Name}: {ex.Message}");
            StatusText.Text = $"The report was not sent: {ex.Message}";
            SendButton.IsEnabled = IncludeDumpCheck.IsEnabled = true;
        }
    }
}
