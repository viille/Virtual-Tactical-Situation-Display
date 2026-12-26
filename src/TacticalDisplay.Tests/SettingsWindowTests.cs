using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TacticalDisplay.App;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

/// <summary>A fault in a layout shows only when Windows builds it.</summary>
public sealed class SettingsWindowTests
{
    [Fact]
    public void EveryTabAndTheTargetWindow_CanBeLaidOutWithoutBindingErrors()
    {
        // Only on the build server: the view model reads and saves the settings of the user who runs it.
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                LayOutEverything();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The windows were not ready in time.");
        Assert.True(failure is null, failure?.ToString());
    }

    private static void LayOutEverything()
    {
        var errors = new ErrorListener();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

        var viewModel = new MainViewModel { SelectedDataSource = "MSFS" };
        using var hotkeys = new GlobalHotkeyService(Dispatcher.CurrentDispatcher, _ => { });
        var window = new SettingsWindow(viewModel, hotkeys);
        var tabs = (TabControl)window.FindName("Tabs");
        var content = Detach(window);
        for (var tab = 0; tab < tabs.Items.Count; tab++)
        {
            tabs.SelectedIndex = tab;
            LayOut(content);
        }

        LayOut(Detach(new TargetNameDialog([], "HAWK11", null, ManualAffiliation.Package)));
        Assert.Equal(string.Empty, errors.Text);
    }

    private static Border Detach(Window window)
    {
        var content = (UIElement)window.Content;
        window.Content = null;
        return new Border { Child = content, DataContext = window.DataContext, Resources = window.Resources };
    }

    private static void LayOut(Border content)
    {
        content.Measure(new Size(620, 420));
        content.Arrange(new Rect(0, 0, 620, 420));
        content.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private sealed class ErrorListener : TraceListener
    {
        public string Text { get; private set; } = string.Empty;
        public override void Write(string? message) => Text += message;
        public override void WriteLine(string? message) => Text += message + Environment.NewLine;
    }
}
