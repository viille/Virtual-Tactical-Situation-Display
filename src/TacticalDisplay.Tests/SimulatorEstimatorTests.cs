using TacticalDisplay.App.Data;
using TacticalDisplay.App.TacticalLink;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class SimulatorEstimatorTests
{
    [Fact]
    public void GroundTrackUsesPositionsAndIgnoresAJump()
    {
        var estimator = new GroundTrackEstimator();
        var start = DateTimeOffset.UtcNow;
        (double? SpeedKt, double? TrackDeg) result = default;
        // One minute of latitude is one nautical mile: 480 kt north.
        for (var tick = 0; tick <= 30; tick++)
            result = estimator.Add(60 + tick * 0.1 * 480 / 3600 / 60, 25, start.AddSeconds(tick * 0.1));
        Assert.InRange(result.SpeedKt!.Value, 475, 485);
        Assert.InRange((result.TrackDeg!.Value + 180) % 360, 179, 181);

        Assert.Null(estimator.Add(10, 25, start.AddSeconds(3.1)).GroundSpeedKt);
        estimator.Add(10, 25, start.AddSeconds(4));
        var parked = estimator.Add(10, 25, start.AddSeconds(5));
        Assert.Equal(0, parked.GroundSpeedKt!.Value, 3);
        Assert.Null(parked.TrackDeg);
    }

    [Fact]
    public void ServerClockOffsetComesFromTheFastestRoundTrip()
    {
        var clock = new ManualClock();
        var estimator = new ServerClockEstimator(clock);
        foreach (var (outMs, backMs) in new[] { (400, 20), (30, 30), (20, 700) })
        {
            estimator.PingSending();
            clock.Advance(outMs);
            var serverTime = clock.GetUtcNow().AddMilliseconds(300);
            clock.Advance(backMs);
            estimator.PongReceived(serverTime);
        }

        Assert.Equal(300, estimator.Offset.TotalMilliseconds, 3);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => new(_ticks, TimeSpan.Zero);
        public void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }
}
