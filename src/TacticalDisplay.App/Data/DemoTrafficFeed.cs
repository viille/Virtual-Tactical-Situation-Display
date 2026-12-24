using System.Diagnostics;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

public sealed class DemoTrafficFeed : ITrafficDataFeed
{
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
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
        _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        _loopTask = Task.Run(() => LoopAsync(_loopCts.Token), CancellationToken.None);
        IsConnected = true;
        ConnectionChanged?.Invoke(this, true);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var loopCts = _loopCts;
        var loopTask = _loopTask;
        loopCts?.Cancel();
        _timer?.Dispose();
        _loopCts = null;
        _timer = null;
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
            catch (ObjectDisposedException)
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

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        if (_timer is null)
        {
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        while (await _timer.WaitForNextTickAsync(cancellationToken))
        {
            SnapshotReceived?.Invoke(this, DemoScenario.GetTraffic(Stopwatch.GetElapsedTime(startedAt), DateTimeOffset.UtcNow));
        }
    }
}
