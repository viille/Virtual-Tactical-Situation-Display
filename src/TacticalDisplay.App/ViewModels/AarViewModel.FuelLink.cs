using System.Text.Json;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.Data;
using TacticalDisplay.App.Services;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.ViewModels;

/// <summary>The check before a flight that fuel can move: the simulator, the tanks, and the server.</summary>
public sealed partial class AarViewModel
{
    private const string ServerStep = "TacticalLink server";
    /// <summary>The fuel is reported every two seconds.</summary>
    internal static TimeSpan ServerAnswerTime { get; set; } = TimeSpan.FromSeconds(8);
    private IReadOnlyList<FuelLinkStep> _fuelLinkSteps = [];
    private bool _isCheckingFuelLink;

    private void CreateFuelLinkCommand() => CheckFuelLinkCommand = new RelayCommand(() => _ = RunAsync(CheckFuelLinkAsync), () => !_isCheckingFuelLink);

    public RelayCommand CheckFuelLinkCommand { get; private set; } = null!;
    public string CheckFuelLinkText => _isCheckingFuelLink ? "CHECKING..." : "CHECK FUEL LINK";
    public IReadOnlyList<FuelLinkStep> FuelLinkSteps { get => _fuelLinkSteps; private set => SetField(ref _fuelLinkSteps, value); }

    internal async Task CheckFuelLinkAsync()
    {
        if (_isCheckingFuelLink) return;
        SetChecking(true);
        try
        {
            FuelLinkSteps = [];
            IReadOnlyList<FuelLinkStep> steps = _fuelAdapter() is IFuelLinkSource source
                ? await source.CheckFuelLinkAsync(_token)
                : FuelLinkStep.NotSupported;
            FuelLinkSteps = steps;
            FuelLinkSteps = [.. steps, await CheckServerAsync(hasFuel: steps.All(step => step.IsOk == true))];
            foreach (var step in FuelLinkSteps) DataSourceDebugLog.Important("AAR", $"Fuel link check | {step.Line}");
        }
        finally { SetChecking(false); }
    }

    /// <summary>The fuel goes to the server all the time, so its next answer tells whether it takes the fuel of this aircraft.</summary>
    private async Task<FuelLinkStep> CheckServerAsync(bool hasFuel)
    {
        if (!_isConnected()) return new(ServerStep, false, "Not connected. Connect to TacticalLink.");
        if (!_isTankerCapable() && !_isReceiverCapable()) return new(ServerStep, false, "This aircraft is not in the refueling list, so it can neither give nor take fuel.");
        if (!hasFuel) return FuelLinkStep.NotChecked(ServerStep);
        string? fault = null;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAnswer(object? sender, TacticalLinkModuleEvent answer)
        {
            bool Has(string name, JsonValueKind kind, out JsonElement value) => answer.Payload.TryGetProperty(name, out value) && value.ValueKind == kind;
            if (answer.Kind == "FUEL_STATUS_ACCEPTED")
            {
                if (Has("adapterReady", JsonValueKind.True, out _)) accepted.TrySetResult();
                else fault = "The server has the fuel, but this aircraft reports that it is not ready. Check again in ten seconds.";
            }
            else if (answer.Kind == "MODULE_ERROR" && answer.OperationId is null && Has("message", JsonValueKind.String, out var message)) fault = "The server refused: " + message.GetString();
        }

        _client.EventReceived += OnAnswer;
        try
        {
            await accepted.Task.WaitAsync(ServerAnswerTime, _token);
            return new(ServerStep, true, "It takes the fuel of this aircraft.");
        }
        catch (TimeoutException) { return new(ServerStep, false, fault ?? "It does not answer to the fuel of this aircraft."); }
        finally { _client.EventReceived -= OnAnswer; }
    }

    private void SetChecking(bool isChecking)
    {
        _isCheckingFuelLink = isChecking;
        Raise(nameof(CheckFuelLinkText));
        CheckFuelLinkCommand.RaiseCanExecuteChanged();
    }
}
