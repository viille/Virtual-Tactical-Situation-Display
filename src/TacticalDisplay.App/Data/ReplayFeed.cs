using System.Diagnostics;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Data;

/// <summary>Plays a recorded flight in place of a simulator.</summary>
public sealed class ReplayFeed(FlightReplay replay, Func<double> trailSeconds) : ITrafficDataFeed
{
    private const int TrailSteps = 30;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(100);
    /// <summary>Often enough that the display does not take a pause for a lost connection.</summary>
    private static readonly TimeSpan PausedInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private double _position = replay.FirstSecond;
    private double _speed = 1;
    private bool _isPlaying = true;
    private bool _hasJumped;
    private long _session = 1;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    public event EventHandler<TrafficSnapshot>? SnapshotReceived;
    public event EventHandler<bool>? ConnectionChanged;

    public FlightReplay Replay => replay;
    public bool IsConnected { get; private set; }
    public double Position { get { lock (_gate) return _position; } }
    public double Speed { get { lock (_gate) return _speed; } set { lock (_gate) _speed = value; } }
    public bool IsPlaying { get { lock (_gate) return _isPlaying; } }

    /// <summary>Play at the end starts again from the beginning.</summary>
    public void SetPlaying(bool isPlaying)
    {
        lock (_gate)
        {
            _isPlaying = isPlaying;
            if (isPlaying && _position >= replay.EndSecond) MoveTo(replay.FirstSecond);
        }
    }

    public void Seek(double second)
    {
        lock (_gate) MoveTo(second);
    }

    private void MoveTo(double second)
    {
        _position = Math.Clamp(second, replay.FirstSecond, replay.EndSecond);
        _hasJumped = true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loopCts is not null) return Task.CompletedTask;
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _loopCts.Token;
        _loopTask = Task.Run(() => LoopAsync(token), CancellationToken.None);
        IsConnected = true;
        ConnectionChanged?.Invoke(this, true);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var (cts, task) = (_loopCts, _loopTask);
        (_loopCts, _loopTask) = (null, null);
        cts?.Cancel();
        if (task is not null)
        {
            try { await task; }
            catch (OperationCanceledException) { }
        }

        cts?.Dispose();
        if (!IsConnected) return;
        IsConnected = false;
        ConnectionChanged?.Invoke(this, false);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(FrameInterval);
        var (steppedAt, sentAt) = (Stopwatch.GetTimestamp(), 0L);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var elapsed = Stopwatch.GetElapsedTime(steppedAt);
            steppedAt = Stopwatch.GetTimestamp();
            // After the computer has slept, the flight goes on from where it was.
            var snapshots = Step(elapsed > TimeSpan.FromSeconds(1) ? FrameInterval : elapsed, sentAt == 0 || Stopwatch.GetElapsedTime(sentAt) >= PausedInterval);
            if (snapshots.Count == 0) continue;
            sentAt = Stopwatch.GetTimestamp();
            foreach (var snapshot in snapshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SnapshotReceived?.Invoke(this, snapshot);
            }
        }
    }

    /// <returns>What to show now. After a jump, first the moments before it, for the trails.</returns>
    internal IReadOnlyList<TrafficSnapshot> Step(TimeSpan elapsed, bool isDue)
    {
        double position;
        long session;
        bool jumped;
        lock (_gate)
        {
            jumped = _hasJumped;
            _hasJumped = false;
            if (jumped) _session++;
            else if (_isPlaying)
            {
                _position = Math.Min(replay.EndSecond, _position + elapsed.TotalSeconds * _speed);
                if (_position >= replay.EndSecond) _isPlaying = false;
            }
            else if (!isDue) return [];

            (position, session) = (_position, _session);
        }

        if (!jumped) return [replay.GetSnapshot(position, session)];
        var length = Math.Clamp(trailSeconds(), 4, 600);
        return Enumerable.Range(0, TrailSteps + 1).Select(step => position - length * (TrailSteps - step) / TrailSteps)
            .Where(second => second >= replay.FirstSecond).Select(second => replay.GetSnapshot(second, session)).ToArray();
    }
}
