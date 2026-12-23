using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class HeadingSmootherTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(3)]
    [InlineData(-20)]
    public void TurnMovesEvenlyBetweenSamples(double degreesPerSecond)
    {
        var smoother = new HeadingSmoother();
        double? previous = null;
        var steps = new List<double>();
        for (var frame = 0; frame < 24 * 5; frame++)
        {
            var seconds = frame / 24.0;
            // Ten samples a second, some of them late, through north.
            var sample = System.Math.Floor(seconds * 10);
            var sampled = sample / 10 + (sample % 2 == 0 ? 0 : 0.02);
            if (sampled > seconds) sampled = (sample - 1) / 10;
            var heading = smoother.GetHeading(GeoMath.NormalizeDegrees(350 + sampled * degreesPerSecond), Start.AddSeconds(sampled), 1, Start.AddSeconds(seconds));
            if (previous is { } last && seconds > 1) steps.Add(GeoMath.SignedRelativeBearingDeg(last, heading));
            previous = heading;
        }

        var expected = degreesPerSecond / 24;
        Assert.All(steps, step => Assert.InRange(step / expected, 0.8, 1.2));
    }

    [Fact]
    public void StopsAtTheNewestSampleAndStartsOverAfterAGapOrANewSession()
    {
        var smoother = new HeadingSmoother();
        smoother.GetHeading(10, Start, 1, Start);
        smoother.GetHeading(20, Start.AddSeconds(0.1), 1, Start.AddSeconds(0.1));
        Assert.Equal(20, smoother.GetHeading(20, Start.AddSeconds(0.1), 1, Start.AddSeconds(5)));
        Assert.Equal(200, smoother.GetHeading(200, Start.AddSeconds(5), 1, Start.AddSeconds(5)));
        Assert.Equal(90, smoother.GetHeading(90, Start.AddSeconds(5.1), 2, Start.AddSeconds(5.1)));
    }
}
