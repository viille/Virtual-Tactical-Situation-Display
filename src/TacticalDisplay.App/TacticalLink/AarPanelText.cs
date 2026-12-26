using System.Globalization;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.TacticalLink;

public enum AarLight { None, Red, Amber, Green }

/// <summary>The signal lights of the refueling panel with their text.</summary>
internal readonly record struct AarSignal(AarLight Light, bool IsFlashing, string Title, string Detail, string? Call = null);

/// <summary>The large button of the refueling panel. Without a command there is nothing to press now.</summary>
internal readonly record struct AarStep(string Text, string? Command);

/// <summary>What the refueling panel shows in each phase.</summary>
internal static class AarPanelText
{
    /// <summary>The titles and the radio calls follow the AAR phraseology of vFiAF.</summary>
    /// <param name="receiver">The callsign of the receiver, which is in every call.</param>
    public static AarSignal GetSignal(AarOperationState operation, bool isTanker, bool hasFuelFlowed, string receiver)
    {
        var isDry = operation.TransferMode == AarTransferMode.DryHookup;
        return operation.Phase switch
        {
            _ when operation.Slot == "CommittedNext" => new(AarLight.None, false, "NEXT IN LINE", "Another aircraft is refueling"),
            AarOperationPhase.Accepted => isTanker
                ? new(AarLight.None, false, "JOINING", "Receiver to the left side", $"{receiver}, GO ECHELON LEFT")
                : new(AarLight.None, false, "GO ECHELON LEFT", "Join on the left side of the tanker", $"GO ECHELON LEFT, {receiver}"),
            AarOperationPhase.Astern => isTanker
                ? new(AarLight.Red, false, "ASTERN", "Wait for ASTERN, READY", $"{receiver}, CLEARED ASTERN")
                : new(AarLight.Red, false, "CLEARED ASTERN", "Wait behind the tanker, no contact yet", $"{receiver}, ASTERN, READY"),
            AarOperationPhase.ClearedContact => isTanker
                ? new(AarLight.Amber, false, "CLEARED CONTACT", "Waiting for contact", $"{receiver}, YOU ARE CLEARED TO CONTACT. REPORT STABLE")
                : new(AarLight.Amber, false, "CLEARED CONTACT", "Move in slowly", $"{receiver}, CONTACT POSITION AND STABLE"),
            AarOperationPhase.Contact when isDry => new(AarLight.Green, false, "CONTACT", "Practice, no fuel"),
            AarOperationPhase.Contact when hasFuelFlowed => new(AarLight.Green, true, "CONTACT", "The fuel has stopped"),
            AarOperationPhase.Contact => new(AarLight.Green, true, "CONTACT", "No fuel yet", isTanker ? "CONTACT, PASSING FUEL ON MY MARK, 3-2-1-MARK" : null),
            AarOperationPhase.Refueling => new(AarLight.Green, false, "FUEL FLOW", isTanker ? "Fuel is passing" : "Hold your position", isTanker ? "REPORT FUEL FLOW" : $"POSITIVE FUEL FLOW, {receiver}"),
            AarOperationPhase.Suspended when operation.PausedFrom is not null => new(AarLight.Amber, true, "FUEL DATA PAUSED", "Hold your position. It continues by itself."),
            AarOperationPhase.Suspended => new(AarLight.Red, true, "STOPPED", "Connection or data lost. Move clear. It continues when both crews are back."),
            AarOperationPhase.Disconnecting => new(AarLight.Red, false, "DISCONNECTING", "The last fuel is being counted", isTanker ? null : $"DISCONNECTING, {receiver}"),
            AarOperationPhase.Complete => isTanker
                ? new(AarLight.None, false, "DISCONNECTED", "Receiver to the right side", $"{receiver}, GO ECHELON RIGHT")
                : new(AarLight.None, false, "GO ECHELON RIGHT", "Leave on the right side of the tanker", $"GO ECHELON RIGHT, {receiver}"),
            AarOperationPhase.Breakaway => new(AarLight.Red, true, "BREAK AWAY", isTanker ? "Keep your heading" : "Move back and down", $"{receiver}, BREAK AWAY, BREAK AWAY"),
            _ => new(AarLight.None, false, "STAND BY", string.Empty)
        };
    }

    public static AarStep GetTankerStep(AarOperationState operation) => operation.Phase switch
    {
        AarOperationPhase.Accepted => new("CLEAR ASTERN", "CLEAR_ASTERN"),
        AarOperationPhase.Astern => new("CLEAR CONTACT", "CLEAR_CONTACT"),
        AarOperationPhase.ClearedContact => new("WAIT FOR CONTACT", null),
        AarOperationPhase.Contact when operation.TransferMode == AarTransferMode.DryHookup || IsPlanReached(operation) => new("DISCONNECT", "DISCONNECT"),
        AarOperationPhase.Contact => new("PASS FUEL", "START_TRANSFER"),
        AarOperationPhase.Refueling => new("STOP FUEL", "STOP_TRANSFER"),
        AarOperationPhase.Suspended when operation.PausedFrom is AarOperationPhase.Refueling => new("STOP FUEL", "STOP_TRANSFER"),
        AarOperationPhase.Suspended when operation.PausedFrom is not null => new("PLEASE WAIT", null),
        AarOperationPhase.Suspended => new("CONTINUE REFUELING", "RECONCILE"),
        _ => new("PLEASE WAIT", null)
    };

    public static string GetShortStation(string station) => station.ToUpperInvariant();
    public static string GetStation(string station) => station == "Boom" ? "BOOM" : $"{GetShortStation(station)} HOSE";

    /// <summary>The two wing hoses can be used at the same time, everything else alone.</summary>
    public static string GetBlockedText(IEnumerable<string?> inUse) => inUse.FirstOrDefault(station => station is not null) switch
    {
        "Boom" => "BOOM IN USE",
        "Center" => "CENTER IN USE",
        _ => "HOSES IN USE"
    };

    /// <summary>The receiver cannot go on, or stays in contact for nothing, until the tanker acts.</summary>
    public static bool IsWaitingForTanker(AarOperationState operation) => operation.Phase == AarOperationPhase.Contact ||
        operation is { Phase: AarOperationPhase.Suspended, PausedFrom: null };

    public static string GetReceiverStatus(string status) => status switch
    {
        "REQUEST_ACCEPTED" => "JOINING",
        "CLEARED_ASTERN" => "ASTERN",
        "CLEARED_CONTACT" => "CLEARED CONTACT",
        "REFUELING" => "FUEL FLOW",
        "SUSPENDED" => "STOPPED",
        "DISCONNECT" => "DISCONNECTING",
        _ => status.Replace('_', ' ')
    };

    /// <summary>How many wait, and for how much fuel. Full tanks have no known amount.</summary>
    public static string GetQueueTitle(IReadOnlyList<AarQueueEntryState> queue, Func<double, string> format)
    {
        if (queue.Count == 0) return "QUEUE";
        var fuel = queue.Where(entry => entry.TransferMode == AarTransferMode.Fuel).ToArray();
        var known = fuel.Sum(entry => entry.RequestedKg ?? 0);
        var parts = new[] { known > 0 ? format(known) : null, fuel.Any(entry => entry.RequestedKg is null) ? "FULL" : null }.OfType<string>().ToArray();
        return $"QUEUE {queue.Count.ToString(CultureInfo.InvariantCulture)}" + (parts.Length == 0 ? string.Empty : " · " + string.Join(" + ", parts));
    }

    private static bool IsPlanReached(AarOperationState operation) => operation.PlannedKg > 0 && operation.PlannedKg - operation.TransferredKg <= 0.01;

    /// <summary>Distance and closure to the other crew. Both positions are moved to the same time, since at refueling speed a second is over 150 m.</summary>
    public static (double DistanceNm, double ClosureKt)? Measure(OwnshipState own, TacticalTelemetry other, DateTimeOffset now)
    {
        if (now - own.Timestamp > TimeSpan.FromSeconds(5) || now - other.SampleTimestampUtc > TimeSpan.FromSeconds(5)) return null;
        var ownTrack = own.GroundTrackDeg ?? own.HeadingDeg;
        var otherTrack = other.GroundTrackDeg ?? other.HeadingDeg ?? ownTrack;
        var ownSpeed = own.SpeedKt ?? 0;
        var otherSpeed = other.SpeedKt ?? ownSpeed;
        var from = GeoMath.DestinationPoint(own.LatitudeDeg, own.LongitudeDeg, ownTrack, ownSpeed * (now - own.Timestamp).TotalHours);
        var to = GeoMath.DestinationPoint(other.LatitudeDeg, other.LongitudeDeg, otherTrack, otherSpeed * (now - other.SampleTimestampUtc).TotalHours);
        var level = GeoMath.DistanceNm(from.latitudeDeg, from.longitudeDeg, to.latitudeDeg, to.longitudeDeg);
        var bearing = GeoMath.InitialBearingDeg(from.latitudeDeg, from.longitudeDeg, to.latitudeDeg, to.longitudeDeg);
        return (System.Math.Sqrt(level * level + System.Math.Pow((own.AltitudeFt - other.AltitudeFt) / 6076.12, 2)),
            GeoMath.RadialClosureKt(ownTrack, ownSpeed, otherTrack, otherSpeed, bearing));
    }

    public static string FormatDistance(double? nm) => nm switch
    {
        null => "--- NM",
        < 1 => nm.Value.ToString("0.00", CultureInfo.InvariantCulture) + " NM",
        < 10 => nm.Value.ToString("0.0", CultureInfo.InvariantCulture) + " NM",
        _ => nm.Value.ToString("0", CultureInfo.InvariantCulture) + " NM"
    };

    public static string FormatClosure(double? kt) => kt is not { } value ? string.Empty
        : System.Math.Abs(value) < 1.5 ? "STEADY"
        : (value > 0 ? "CLOSING " : "OPENING ") + System.Math.Abs(value).ToString("0", CultureInfo.InvariantCulture) + " KT";
}

/// <summary>The measured fuel flow: each side counts the fuel in portions, so the last ten seconds are averaged.</summary>
internal sealed class AarRateMeter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private readonly Queue<(double Kg, DateTimeOffset At)> _samples = new();
    private string? _operationId;

    public double Update(string operationId, double totalKg, DateTimeOffset now)
    {
        if (_operationId != operationId)
        {
            _operationId = operationId;
            _samples.Clear();
        }

        _samples.Enqueue((totalKg, now));
        while (now - _samples.Peek().At > Window) _samples.Dequeue();
        var (firstKg, firstAt) = _samples.Peek();
        var seconds = (now - firstAt).TotalSeconds;
        return seconds < 1 ? 0 : System.Math.Max(0, (totalKg - firstKg) / seconds);
    }
}
