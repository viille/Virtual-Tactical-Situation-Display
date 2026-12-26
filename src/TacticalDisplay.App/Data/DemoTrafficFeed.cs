using System.Diagnostics;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

public sealed class DemoTrafficFeed : ITrafficDataFeed, IOwnFuelSource
{
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private long _startedAt = Stopwatch.GetTimestamp();
    public event EventHandler<TrafficSnapshot>? SnapshotReceived;
    public event EventHandler<bool>? ConnectionChanged;

    public bool IsConnected { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loopCts is not null)
        {
            return Task.CompletedTask;
        }

        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Taken now: a stop can clear the field before the loop begins.
        var token = _loopCts.Token;
        _loopTask = Task.Run(() => LoopAsync(token), CancellationToken.None);
        IsConnected = true;
        ConnectionChanged?.Invoke(this, true);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var loopCts = _loopCts;
        var loopTask = _loopTask;
        loopCts?.Cancel();
        _loopCts = null;
        _loopTask = null;
        if (loopTask is not null)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        loopCts?.Dispose();

        if (IsConnected)
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(this, false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    public AarFuelReading? ReadOwnFuel() => IsConnected ? new(DemoScenario.GetFuelKg(Stopwatch.GetElapsedTime(_startedAt)), DemoScenario.FuelCapacityKg, DateTimeOffset.UtcNow) : null;

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        _startedAt = Stopwatch.GetTimestamp();
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            SnapshotReceived?.Invoke(this, DemoScenario.GetTraffic(Stopwatch.GetElapsedTime(_startedAt), DateTimeOffset.UtcNow));
        }
    }
}
