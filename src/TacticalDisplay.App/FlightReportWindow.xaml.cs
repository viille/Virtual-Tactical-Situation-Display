using System.Windows;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App;

public partial class FlightReportWindow : Window
{
    public FlightReportWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
