using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;
using static TacticalDisplay.Core.Services.AdizWarningLevel;

namespace TacticalDisplay.Tests;

public sealed class AlertSoundTests
{
    public static IEnumerable<object[]> Sounds => Enum.GetValues<AlertSound>().Select(sound => new object[] { sound });

    private readonly AlertSoundPolicy _policy = new();

    private AdizWarningLevel? At(double second, AdizWarningLevel? level) => _policy.Update(level, DateTimeOffset.UnixEpoch.AddSeconds(second));
    private void AcknowledgeAt(double second) => _policy.Acknowledge(DateTimeOffset.UnixEpoch.AddSeconds(second));

    private double[] PlaysBetween(int first, int last, AdizWarningLevel level) =>
        Enumerable.Range(first, last - first).Select(second => (double)second).Where(second => At(second, level) is not null).ToArray();

    [Fact]
    public void ApproachSoundsOnceAndTheOthersRepeat()
    {
        Assert.Equal([0], PlaysBetween(0, 60, ApproachingAdiz));
        Assert.Equal([60, 75, 90], PlaysBetween(60, 100, InsideAdiz));
        Assert.Equal([100, 115], PlaysBetween(100, 120, ApproachingBorder));
        Assert.Equal([120, 130, 140], PlaysBetween(120, 150, AcrossBorder));
    }

    [Fact]
    public void AcknowledgedAlertIsSilentUntilItGetsWorse()
    {
        Assert.NotNull(At(0, InsideAdiz));
        AcknowledgeAt(1);
        Assert.Empty(PlaysBetween(2, 300, InsideAdiz));
        Assert.Equal(ApproachingBorder, At(300, ApproachingBorder));
    }

    [Fact]
    public void AckIsNeededForEachNewAlert()
    {
        Assert.False(_policy.NeedsAcknowledgement);
        At(0, ApproachingAdiz);
        Assert.True(_policy.NeedsAcknowledgement);
        AcknowledgeAt(1);
        Assert.False(_policy.NeedsAcknowledgement);
        At(2, InsideAdiz);
        Assert.True(_policy.NeedsAcknowledgement);
        AcknowledgeAt(3);
        At(4, null);
        Assert.False(_policy.NeedsAcknowledgement);
        At(5, AcrossBorder);
        AcknowledgeAt(6);
        At(30, AcrossBorder);
        Assert.False(_policy.NeedsAcknowledgement);
        At(70, AcrossBorder);
        Assert.True(_policy.NeedsAcknowledgement);
    }

    [Theory]
    [InlineData("", " ", true, false)]
    [InlineData("Ctrl+M", "", true, true)]
    [InlineData("", "A", true, true)]
    [InlineData("Ctrl+M", "A", false, false)]
    public void HotkeyIsUsableWithAKeyOrAButton(string keyboard, string gamepad, bool isEnabled, bool expected) =>
        Assert.Equal(expected, new HotkeyBinding { Keyboard = keyboard, Gamepad = gamepad, IsEnabled = isEnabled }.IsUsable());

    [Fact]
    public void AcknowledgedAlertSoundsAgainAfterLeaving()
    {
        At(0, InsideAdiz);
        AcknowledgeAt(1);
        Assert.Null(At(10, null));
        Assert.Equal(InsideAdiz, At(20, InsideAdiz));

        At(30, ApproachingBorder);
        AcknowledgeAt(31);
        Assert.Null(At(60, InsideAdiz));
        Assert.Equal(ApproachingBorder, At(70, ApproachingBorder));
    }

    [Fact]
    public void AcrossTheBorderTheAcknowledgementLastsAMinute()
    {
        At(0, AcrossBorder);
        AcknowledgeAt(5);
        Assert.Equal([65, 75], PlaysBetween(6, 80, AcrossBorder));
    }

    [Fact]
    public void WeavingAlongTheLimitDoesNotRepeatTheApproach()
    {
        Assert.NotNull(At(0, ApproachingAdiz));
        Assert.Null(At(5, null));
        Assert.Null(At(10, ApproachingAdiz));
        Assert.Null(At(15, null));
        Assert.NotNull(At(40, ApproachingAdiz));
    }

    [Fact]
    public void AcknowledgingNothingDoesNotSilenceTheNextAlert()
    {
        AcknowledgeAt(0);
        Assert.NotNull(At(1, ApproachingAdiz));
    }

    [Theory]
    [InlineData("Left", true)]
    [InlineData("Right", true)]
    [InlineData("Boom", true)]
    [InlineData("Center", true)]
    [InlineData("Unknown", false)]
    public void TheHoseIsSaidBeforeTheCall(string station, bool isSaid)
    {
        static int Length(AlertCall call, AlertSoundMode mode) => AlertSoundPlayer.CreateSound(call, mode, 1).Sound.Length;
        Assert.Equal(isSaid, Length(new(AlertSound.Contact, station), AlertSoundMode.ToneAndVoice) > Length(AlertSound.Contact, AlertSoundMode.ToneAndVoice));
        Assert.Equal(Length(AlertSound.Contact, AlertSoundMode.ToneOnly), Length(new(AlertSound.Contact, station), AlertSoundMode.ToneOnly));
    }

    [Theory]
    [MemberData(nameof(Sounds))]
    public void EveryAlertHasItsClips(AlertSound alert)
    {
        var (tone, _) = AlertSoundPlayer.CreateSound(alert, AlertSoundMode.ToneOnly, 1);
        var (full, format) = AlertSoundPlayer.CreateSound(alert, AlertSoundMode.ToneAndVoice, 1);
        var (quiet, _) = AlertSoundPlayer.CreateSound(alert, AlertSoundMode.ToneAndVoice, 0.5);

        Assert.Equal((1, 16), (format.Channels, format.BitsPerSample));
        Assert.InRange(tone.Length / (double)format.AverageBytesPerSecond, 0.2, 1.2);
        // Shorter than the shortest repeat interval.
        Assert.InRange(full.Length / (double)format.AverageBytesPerSecond, 1.2, 7);
        Assert.InRange(Peak(quiet), Peak(full) / 4 - 2, Peak(full) / 4 + 2);

        static int Peak(byte[] sound) => Enumerable.Range(0, sound.Length / 2).Max(i => Math.Abs((int)BitConverter.ToInt16(sound, i * 2)));
    }
}
