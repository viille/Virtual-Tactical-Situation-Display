using System.Net.Http;
using TacticalDisplay.App.Cloud;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed record GuideButtonChoice(string Name, string Text, bool OnlyEssential);

/// <summary>The first-start guide: simulator, sign-in, buttons, connection test, and the question about diagnostics.</summary>
public sealed class FirstStartViewModel : ViewModelBase, IDisposable
{
    private static readonly Uri LinkHealthUri = new("https://link.vtsd.app/healthz");
    private readonly MainViewModel _main;
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _signIn;
    /// <summary>The last page asks about diagnostics, unless that is answered already.</summary>
    private readonly int _steps;
    private int _step = 1;
    private GuideSimulator? _simulator;
    private string? _runningMode;
    private bool _isBusy;
    private string _problem = string.Empty;
    private bool? _linkAnswers;
    private IReadOnlyList<GuideCheck> _checks = [];

    public FirstStartViewModel(MainViewModel main, CloudSettingsViewModel cloud, bool isFirstStart)
    {
        _main = main;
        Cloud = cloud;
        _steps = main.Settings.DiagnosticTelemetryConsentAsked ? 4 : 5;
        Cloud.PropertyChanged += OnCloudChanged;
        // On a new installation Demo is only the default, not a choice.
        if (!isFirstStart || DataSourceModes.UsesSimulatorConnection(main.Settings.DataSourceMode)) _simulator = Find(main.Settings.DataSourceMode);
        Refresh();
    }

    public CloudSettingsViewModel Cloud { get; }

    public IReadOnlyList<GuideButtonChoice> ButtonChoices { get; } =
    [
        new("All buttons", "Everything is one click away.", false),
        new("Only the essential buttons", "A simpler display, good for the first flights: range, map, reserved airspace, open ATC, kneepad, and TacticalLink.", true)
    ];

    /// <summary>Null when the user has made an own choice in the settings. It then stays as it is.</summary>
    public GuideButtonChoice? ButtonChoice
    {
        get => _main.Buttons.ShowsAll ? ButtonChoices[0] : _main.Buttons.ShowsEssential ? ButtonChoices[1] : null;
        set
        {
            if (value is null || value == ButtonChoice) return;
            _main.Buttons.Choose(value.OnlyEssential);
            Raise();
        }
    }
    public IReadOnlyList<GuideSimulator> Simulators => FirstStartGuide.Simulators;

    public GuideSimulator? Simulator
    {
        get => _simulator;
        set
        {
            SetField(ref _simulator, value);
            Raise(nameof(CanGoOn));
        }
    }

    public string RunningText => _runningMode is null ? string.Empty : $"{Find(_runningMode)?.Name} is running on this computer.";
    public bool IsSimulatorStep => _step == 1;
    public bool IsSignInStep => _step == 2;
    public bool IsButtonsStep => _step == 3;
    public bool IsTestStep => _step == 4;
    public bool IsDiagnosticsStep => _step == 5;
    public bool ShowNext => !IsDiagnosticsStep;
    public string StepText => $"Step {_step} of {_steps}";
    public string Title => _step switch
    {
        1 => "Which simulator do you use?",
        2 => "Do you fly with others?",
        3 => "Which buttons do you want to see?",
        4 => "Connection test",
        _ => "Help to improve VTSD?"
    };
    public bool CanGoBack => _step > 1 && !_isBusy;
    public bool CanGoOn => !_isBusy && _simulator is not null;
    public string NextText => _step == _steps ? "START USING VTSD" : _step == 2 && !Cloud.IsSignedIn ? "SKIP" : "NEXT";
    public bool CanStartSignIn => Cloud.CanSignIn && !Cloud.IsBusy;

    public string Problem
    {
        get => _problem;
        private set => SetField(ref _problem, value);
    }

    public IReadOnlyList<GuideCheck> Checks
    {
        get => _checks;
        private set
        {
            if (_checks.SequenceEqual(value)) return;
            SetField(ref _checks, value);
        }
    }

    public string Summary => FirstStartGuide.Summarize(_main.Settings.DataSourceMode, _main.SimConnected, _main.Picture is not null);

    /// <returns>False when the guide is finished.</returns>
    public async Task<bool> GoOnAsync()
    {
        if (_step == _steps) return false;
        if (_step == 1)
        {
            SetBusy(true);
            try { await _main.UseSimulatorAsync(_simulator!.Mode); }
            finally { SetBusy(false); }
        }
        else
        {
            _signIn?.Cancel();
        }

        SetStep(_step + 1);
        return true;
    }

    public void AnswerDiagnostics(bool allowed) => _main.SetDiagnosticTelemetryConsent(allowed);

    public void GoBack()
    {
        _signIn?.Cancel();
        SetStep(_step - 1);
    }

    /// <summary>Called once a second, because the simulator can start at any time.</summary>
    public void Refresh()
    {
        if (_step == 1)
        {
            var running = FirstStartGuide.FindRunningSimulator(MainViewModel.IsProcessRunning);
            if (running != _runningMode)
            {
                _runningMode = running;
                Raise(nameof(RunningText));
            }

            if (Simulator is null && running is not null) Simulator = Find(running);
        }

        Checks = FirstStartGuide.Check(_main.Settings.DataSourceMode, _main.SimConnected, _main.Picture is not null, _main.ConnectionGuidanceText,
            _main.TrafficText, Cloud.AuthState.Status, _linkAnswers);
        Raise(nameof(Summary));
    }

    public async Task SignInAsync(Action<Uri> openBrowser)
    {
        if (!CanStartSignIn) return;
        Problem = string.Empty;
        using var signIn = _signIn = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        await Cloud.SignInAsync(openBrowser, signIn.Token);
        if (!Cloud.IsSignedIn && !signIn.IsCancellationRequested) Problem = Cloud.StatusText;
        _signIn = null;
        Refresh();
    }

    public void CancelSignIn() => _signIn?.Cancel();

    public void Dispose()
    {
        _closed.Cancel();
        _closed.Dispose();
        Cloud.PropertyChanged -= OnCloudChanged;
        Cloud.Dispose();
    }

    private void SetStep(int step)
    {
        _step = step;
        Problem = string.Empty;
        foreach (var name in (string[])[nameof(IsSimulatorStep), nameof(IsSignInStep), nameof(IsButtonsStep), nameof(IsTestStep), nameof(IsDiagnosticsStep), nameof(ShowNext), nameof(StepText), nameof(Title), nameof(CanGoBack), nameof(NextText)]) Raise(name);
        if (step == 4 && Cloud.IsSignedIn) _ = AskLinkServerAsync();
        Refresh();
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        Raise(nameof(CanGoBack));
        Raise(nameof(CanGoOn));
    }

    /// <summary>Only asks whether the server answers. Connecting would show the user to others.</summary>
    private async Task AskLinkServerAsync()
    {
        _linkAnswers = null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await client.GetAsync(LinkHealthUri, _closed.Token);
            _linkAnswers = (int)response.StatusCode < 500;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            if (_closed.IsCancellationRequested) return;
            _linkAnswers = false;
        }

        Refresh();
    }

    private void OnCloudChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        Raise(nameof(NextText));
        Raise(nameof(CanStartSignIn));
    }

    private static GuideSimulator? Find(string mode) => FirstStartGuide.Simulators.FirstOrDefault(simulator => simulator.Mode == DataSourceModes.Normalize(mode));
}
