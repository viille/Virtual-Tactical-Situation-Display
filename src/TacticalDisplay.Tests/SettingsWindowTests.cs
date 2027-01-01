using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using TacticalDisplay.App;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Controls;
using TacticalDisplay.App.Data;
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

    private static void PickBullseyeOnMap(MainViewModel viewModel)
    {
        // Over the map, the scope is empty between its symbols, and a click there must still reach it.
        var scope = new TacticalScopeControl { Settings = new TacticalDisplaySettings { ShowMapLayer = true } };
        scope.Measure(new Size(400, 400));
        scope.Arrange(new Rect(0, 0, 400, 400));
        Assert.Null(VisualTreeHelper.HitTest(scope, new Point(50, 200)));
        scope.BullseyeSelectionArmed = true;
        Assert.Same(scope, VisualTreeHelper.HitTest(scope, new Point(50, 200))?.VisualHit);

        viewModel.PickBullseyeCommand.Execute(null);
        Assert.True(viewModel.BullseyeSelectionArmed);
        viewModel.ToggleBullseyeCommand.Execute(null);
        Assert.False(viewModel.BullseyeSelectionArmed);

        viewModel.PickBullseyeCommand.Execute(null);
        viewModel.SetBullseye(60.25, -24.5);
        Assert.False(viewModel.BullseyeSelectionArmed);
        Assert.True(viewModel.Settings.ShowBullseye);
        Assert.Equal((60.25, -24.5), (viewModel.Settings.BullseyeLatitudeDeg, viewModel.Settings.BullseyeLongitudeDeg));
    }

    private static void LayOutEverything()
    {
        var errors = new ErrorListener();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

        // The view model reaches this thread through the application.
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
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

        // Every function can be turned off and on. All are on at first, but several receivers have not been flown yet.
        foreach (var name in (string[])["AdizWarnings", "AreaAlerts", "BingoFuel", "PushNumbers", "AirRefueling", "RefuelingSounds", "TankerGuidance", "TankerTracks", "SeveralReceivers", "FlightReports"])
        {
            var function = typeof(MainViewModel).GetProperty(name)!;
            var saved = viewModel.Settings.GetType().GetProperty(name)!;
            Assert.True((bool)function.GetValue(viewModel)! == (name != "SeveralReceivers"), name);
            function.SetValue(viewModel, false);
            Assert.False((bool)saved.GetValue(viewModel.Settings)!, name);
            LayOut(content);
            function.SetValue(viewModel, true);
            Assert.True((bool)saved.GetValue(viewModel.Settings)!, name);
        }

        UpdateBridgeInDemo(viewModel, () => LayOut(content));
        PickBullseyeOnMap(viewModel);

        var guide = new FirstStartWindow(viewModel, CloudBootstrapper.Provider.GetRequiredService<CloudSettingsViewModel>(), isFirstStart: true);
        var steps = (FirstStartViewModel)guide.DataContext;
        var pages = Detach(guide);
        LayOut(pages);
        Assert.False(steps.CanGoOn);
        steps.Simulator = steps.Simulators.Single(simulator => simulator.Mode == "XPlane 12");
        for (var step = 1; step <= 5; step++)
        {
            LayOut(pages);
            var next = Dispatcher.CurrentDispatcher.Invoke(steps.GoOnAsync);
            Wait(next);
            Assert.Equal(step < 5, next.Result);
            if (step != 2) continue;
            Assert.True(steps.IsButtonsStep);
            steps.ButtonChoice = steps.ButtonChoices[1];
            Assert.True(viewModel.Buttons.ShowsEssential);
        }

        Assert.Equal(GuideCheckState.Waiting, steps.Checks[0].State);

        Assert.True(steps.IsDiagnosticsStep);
        steps.Dispose();
        LayOut(new Border { Child = new TacticalDisplay.App.Controls.BingoPanel { DataContext = viewModel.Bingo } });
        LayOut(Detach(new FlightReportWindow(viewModel)));
        ShowReplay(viewModel);
        LayOut(Detach(new TargetNameDialog([], "HAWK11", null, ManualAffiliation.Package)));
        Stop(viewModel);
        // The whole text, because an equality check shows only its start.
        Assert.True(errors.Text.Length == 0, errors.Text);
    }

    private static void UpdateBridgeInDemo(MainViewModel viewModel, Action layOut)
    {
        var root = System.IO.Directory.CreateTempSubdirectory("vtsd-bridge-").FullName;
        try
        {
            var community = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "Community2024")).FullName;
            MsfsAarBridgeInstallerTests.CreatePackage(community, MsfsAarBridgeInstaller.PackageName, "1.0.0");
            var source = viewModel.SelectedDataSource;
            viewModel.SelectedDataSource = "Demo";
            Assert.False(viewModel.ShowAarBridgeSettings);

            viewModel.Settings.Msfs2024CommunityFolder = community;
            viewModel.RefreshMsfsAarBridgeStatus();
            Assert.True(viewModel.HasMsfsAarBridgeNotice);
            Assert.True(viewModel.ShowAarBridgeSettings);
            layOut();
            viewModel.OpenTacticalLinkMenu();
            viewModel.OpenTacticalLinkMenu();
            Assert.True(viewModel.ShowTacticalLinkMenu);
            viewModel.CloseUtilityPanel();

            viewModel.InstallMsfsAarBridgeCommand.Execute(null);
            Wait(Task.Run(async () => { while (viewModel.HasMsfsAarBridgeNotice) await Task.Delay(20); }));
            Assert.Equal(MsfsAarBridgeInstaller.ReadBundledVersion(typeof(MainViewModel).Assembly), new MsfsAarBridgeInstaller().InspectInstalled(community)?.Version);
            Assert.True(viewModel.ShowAarBridgeSettings);

            // At the start, VTSD updates an older bridge by itself but never installs a missing one.
            var installer = new MsfsAarBridgeInstaller();
            Assert.True(installer.Uninstall(community));
            Wait(Dispatcher.CurrentDispatcher.Invoke(() => viewModel.UpdateInstalledAarBridgeAsync()));
            Assert.Equal(AarBridgeInstallationState.NotInstalled, installer.InspectInstallation(community).State);
            MsfsAarBridgeInstallerTests.CreatePackage(community, MsfsAarBridgeInstaller.PackageName, "1.0.0");
            Wait(Dispatcher.CurrentDispatcher.Invoke(() => viewModel.UpdateInstalledAarBridgeAsync()));
            Assert.Equal(MsfsAarBridgeInstaller.ReadBundledVersion(typeof(MainViewModel).Assembly), installer.InspectInstalled(community)?.Version);
            viewModel.SelectedDataSource = source;
        }
        finally
        {
            viewModel.Settings.Msfs2024CommunityFolder = string.Empty;
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    private static void ShowReplay(MainViewModel viewModel)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vtsd-replay-{Guid.NewGuid():N}.txt.acmi");
        System.IO.File.WriteAllText(path, FlightReplayTests.Record());
        try
        {
            var source = viewModel.Settings.DataSourceMode;
            var marks = viewModel.ManualTargetMetadata;
            // One of the two recorded aircraft is 60 NM away.
            viewModel.Settings.SelectedRangeNm = 80;
            Wait(Dispatcher.CurrentDispatcher.Invoke(() => viewModel.Replay.OpenAsync(path)));
            Assert.Equal(string.Empty, viewModel.Replay.Message);
            Assert.True(viewModel.IsReplay);
            Assert.False(viewModel.IsDemo);
            Assert.False(viewModel.SimConnected);
            Assert.Equal("REPLAY - NOT LIVE", viewModel.DemoBannerText);
            Assert.Equal(source, viewModel.Settings.DataSourceMode);
            LayOut(new Border { Child = new TacticalDisplay.App.Controls.ReplayBar { DataContext = viewModel.Replay } });
            Wait(Task.Run(async () => { while (viewModel.Picture?.Targets.Count != 2) await Task.Delay(20); }));
            Assert.Contains(viewModel.Picture!.Targets, target => target.Category == TargetCategory.Enemy);
            Wait(Dispatcher.CurrentDispatcher.Invoke(() => viewModel.Replay.ExitAsync()));
            Assert.False(viewModel.IsReplay);
            Assert.Same(marks, viewModel.ManualTargetMetadata);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>The demo traffic waits for this thread, so it must keep running until everything has stopped.</summary>
    private static void Stop(MainViewModel viewModel) => Wait(Dispatcher.CurrentDispatcher.Invoke(() => viewModel.DisposeAsync().AsTask()));

    private static void Wait(Task task)
    {
        var time = Stopwatch.StartNew();
        while (!task.IsCompleted && time.Elapsed < TimeSpan.FromSeconds(20))
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Thread.Sleep(10);
        }

        Assert.True(task.IsCompletedSuccessfully, $"The view model did not finish: {task.Status} {task.Exception}");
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
