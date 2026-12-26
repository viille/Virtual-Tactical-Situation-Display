using System.Windows;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App;

public partial class FlightReportWindow : Window
{
    private readonly MainViewModel _viewModel;

    public FlightReportWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
    }

    private void OnReplayClick(object sender, RoutedEventArgs e) => _ = _viewModel.OpenSelectedRecordingAsync();
}
