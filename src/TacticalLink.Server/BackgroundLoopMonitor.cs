using System.Collections.Concurrent;

namespace TacticalLink.Server;

/// <summary>Keeps periodic server work alive after a failed pass and reports loops that no longer complete.</summary>
public sealed class BackgroundLoopMonitor(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan MinimumStaleAfter = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, LoopState> _loops = new(StringComparer.Ordinal);

    public async Task RunAsync(string name, TimeSpan interval, Func<Task> pass, CancellationToken cancellationToken = default)
    {
        var state = new LoopState(interval * 3 > MinimumStaleAfter ? interval * 3 : MinimumStaleAfter)
        {
            LastCompletedAt = _clock.GetUtcNow()
        };
        _loops[name] = state;
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await pass().ConfigureAwait(false);
                state.LastCompletedAt = _clock.GetUtcNow();
                state.ConsecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                state.ConsecutiveFailures++;
                // A loop can run ten times a second; do not let a lasting fault flood the log.
                if (state.ConsecutiveFailures == 1 || _clock.GetUtcNow() - state.LastLoggedAt >= TimeSpan.FromMinutes(1))
                {
                    state.LastLoggedAt = _clock.GetUtcNow();
                    Console.Error.WriteLine($"Background loop '{name}' failed; retrying | consecutiveFailures={state.ConsecutiveFailures} error={ex}");
                }
            }
        }
    }

    /// <summary>Names of loops whose last successful pass is too old, because they fail or hang.</summary>
    public IReadOnlyList<string> GetStalledLoops()
    {
        var now = _clock.GetUtcNow();
        return _loops.Where(pair => now - pair.Value.LastCompletedAt > pair.Value.StaleAfter)
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class LoopState(TimeSpan staleAfter)
    {
        private long _lastCompletedTicks;
        public TimeSpan StaleAfter { get; } = staleAfter;
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset LastLoggedAt { get; set; }
        public DateTimeOffset LastCompletedAt
        {
            get => new(Interlocked.Read(ref _lastCompletedTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _lastCompletedTicks, value.UtcTicks);
        }
    }
}
