using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using TacticalDisplay.App.TacticalLink;
using TacticalDisplay.App.ViewModels;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AarPanelTests
{
    private static AarOperationState Operation(AarOperationPhase phase, bool isDry = false, double planned = 1000, double transferred = 0, string slot = "Active") =>
        new("op", "request", "Fixed", "ReceiverRequest", planned, "tanker", "receiver", slot, phase, 1, planned, transferred, planned - transferred, null,
            isDry ? AarTransferMode.DryHookup : AarTransferMode.Fuel, false);

    [Fact]
    public void LargeButtonLeadsTheTankerThroughARefueling()
    {
        Assert.Equal("CLEAR_ASTERN", Step(AarOperationPhase.Accepted));
        Assert.Equal("CLEAR_CONTACT", Step(AarOperationPhase.Astern));
        Assert.Null(Step(AarOperationPhase.ClearedContact));
        Assert.Equal("START_TRANSFER", Step(AarOperationPhase.Contact));
        Assert.Equal("STOP_TRANSFER", Step(AarOperationPhase.Refueling));
        Assert.Equal("DISCONNECT", AarPanelText.GetTankerStep(Operation(AarOperationPhase.Contact, transferred: 1000)).Command);

        static string? Step(AarOperationPhase phase) => AarPanelText.GetTankerStep(Operation(phase)).Command;
    }

    [Fact]
    public void DryHookupNeverOffersFuel()
    {
        foreach (var phase in Enum.GetValues<AarOperationPhase>())
            Assert.NotEqual("START_TRANSFER", AarPanelText.GetTankerStep(Operation(phase, isDry: true, planned: 0)).Command);
        Assert.Equal("DISCONNECT", AarPanelText.GetTankerStep(Operation(AarOperationPhase.Contact, isDry: true, planned: 0)).Command);
        Assert.Equal(new AarSignal(AarLight.Green, false, "CONTACT", "Practice, no fuel"), Signal(Operation(AarOperationPhase.Contact, isDry: true), true));
    }

    [Theory]
    [InlineData("Accepted", "None", false)]
    [InlineData("Astern", "Red", false)]
    [InlineData("ClearedContact", "Amber", false)]
    [InlineData("Contact", "Green", true)]
    [InlineData("Refueling", "Green", false)]
    [InlineData("Breakaway", "Red", true)]
    public void ReceiverLightsFollowThePhase(string phase, string light, bool isFlashing)
    {
        var signal = Signal(Operation(Enum.Parse<AarOperationPhase>(phase)), false);
        Assert.Equal((light, isFlashing), (signal.Light.ToString(), signal.IsFlashing));
    }

    [Fact]
    public void WaitingBehindAnotherReceiverIsShown() =>
        Assert.Equal("NEXT IN LINE", Signal(Operation(AarOperationPhase.Accepted, slot: "CommittedNext"), false).Title);

    private static AarSignal Signal(AarOperationState operation, bool isTanker) => AarPanelText.GetSignal(operation, isTanker, false, "VIPER1");

    [Fact]
    public void CallsFollowTheVFiAFPhraseology()
    {
        foreach (var isTanker in new[] { true, false })
            Assert.Equal("VIPER1, BREAK AWAY, BREAK AWAY", Signal(Operation(AarOperationPhase.Breakaway), isTanker).Call);
        Assert.Equal(["VIPER1, GO ECHELON LEFT",
            "VIPER1, CLEARED ASTERN",
            "VIPER1, YOU ARE CLEARED TO CONTACT. REPORT STABLE",
            "CONTACT, PASSING FUEL ON MY MARK, 3-2-1-MARK",
            "REPORT FUEL FLOW",
            "VIPER1, GO ECHELON RIGHT"], Calls(true));
        Assert.Equal(["GO ECHELON LEFT, VIPER1",
            "VIPER1, ASTERN, READY",
            "VIPER1, CONTACT POSITION AND STABLE",
            "",
            "POSITIVE FUEL FLOW, VIPER1",
            "GO ECHELON RIGHT, VIPER1"], Calls(false));

        static string[] Calls(bool isTanker) => new[] { AarOperationPhase.Accepted, AarOperationPhase.Astern, AarOperationPhase.ClearedContact,
            AarOperationPhase.Contact, AarOperationPhase.Refueling, AarOperationPhase.Complete }.Select(phase => Signal(Operation(phase), isTanker).Call ?? "").ToArray();
    }

    [Fact]
    public void DistanceAndClosureUseTheSameTimeForBothAircraft()
    {
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        // The tanker is 0.1 NM ahead, but its last position is one second old, which is 0.1 NM at 360 kt.
        var own = new OwnshipState("own", 60, 25, 20000, 0, 370, now, GroundTrackDeg: 0);
        var tanker = new TacticalTelemetry(1, now.AddSeconds(-1), 60, 25, 20000, 0, 0, 360);
        var result = AarPanelText.Measure(own, tanker, now)!.Value;
        Assert.Equal(0.1, result.DistanceNm, 2);
        Assert.Equal(10, result.ClosureKt, 1);
        Assert.Equal("0.10 NM", AarPanelText.FormatDistance(result.DistanceNm));
        Assert.Equal("CLOSING 10 KT", AarPanelText.FormatClosure(result.ClosureKt));
        Assert.Null(AarPanelText.Measure(own, tanker, now.AddSeconds(10)));
    }

    [Fact]
    public void RateIsMeasuredFromTheLastTenSeconds()
    {
        var meter = new AarRateMeter();
        var start = DateTimeOffset.UnixEpoch;
        Assert.Equal(0, meter.Update("a", 100, start));
        for (var second = 1; second <= 30; second++) meter.Update("a", 100 + second * 20, start.AddSeconds(second));
        Assert.Equal(20, meter.Update("a", 720, start.AddSeconds(31)), 3);
        for (var second = 32; second <= 42; second++) meter.Update("a", 720, start.AddSeconds(second));
        Assert.Equal(0, meter.Update("a", 720, start.AddSeconds(43)));
        Assert.Equal(0, meter.Update("b", 5000, start.AddSeconds(44)));
    }

    /// <summary>A wrong name in the XAML leaves a button dead without an error.</summary>
    [Fact]
    public void EveryBindingOfThePanelExists()
    {
        var xaml = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourcePath())!, "..", "TacticalDisplay.App", "Controls", "AarPanel.xaml"));
        var known = new[] { typeof(AarViewModel), typeof(AarPeerOption), typeof(AarPendingRequestDisplay), typeof(AarStationTile) }.SelectMany(type => type.GetProperties()).Select(property => property.Name).ToHashSet();
        var names = Regex.Matches(xaml, @"\{Binding (\w+)(?!\w|, ElementName)").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.True(names.Length > 40);
        Assert.All(names, name => Assert.Contains(name, known));
    }

    private static string SourcePath([CallerFilePath] string path = "") => path;
}
