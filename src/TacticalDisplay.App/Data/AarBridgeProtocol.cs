using System.Text.Json.Serialization;

namespace TacticalDisplay.App.Data;

public enum AarBridgeRuntimeState
{
    NotInstalled,
    InstalledNotRunning,
    Connecting,
    ConnectedReadOnly,
    ConnectedWritable,
    ProtocolMismatch,
    Error
}

public sealed record AarBridgeRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("protocolVersion")] int ProtocolVersion,
    [property: JsonPropertyName("clientVersion")] string ClientVersion,
    [property: JsonPropertyName("deltaKg")] double? DeltaKg = null,
    [property: JsonPropertyName("writeMethod")] string? WriteMethod = null);

public sealed record AarBridgeResponse
{
    [JsonPropertyName("requestId")] public string? RequestId { get; init; }
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("protocolVersion")] public int? ProtocolVersion { get; init; }
    [JsonPropertyName("bridgeVersion")] public string? BridgeVersion { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
    [JsonPropertyName("capabilities")] public string[] Capabilities { get; init; } = [];
    [JsonPropertyName("fuelState")] public AarBridgeFuelState? FuelState { get; init; }
    [JsonPropertyName("requestedKg")] public double? RequestedKg { get; init; }
    [JsonPropertyName("appliedKg")] public double? AppliedKg { get; init; }
    [JsonPropertyName("diagnostics")] public AarBridgeDiagnostics? Diagnostics { get; init; }
}

public sealed record AarBridgeDiagnostics
{
    [JsonPropertyName("fuelReadDiagnostic")] public string? FuelReadDiagnostic { get; init; }
    [JsonPropertyName("fuelReadOnlyReason")] public string? FuelReadOnlyReason { get; init; }
    [JsonPropertyName("writeProbe")] public string[] WriteProbe { get; init; } = [];
    [JsonPropertyName("writeMethods")] public string[] WriteMethods { get; init; } = [];
}

public sealed record AarBridgeFuelState
{
    [JsonPropertyName("sampledAtUtc")] public DateTimeOffset SampledAtUtc { get; init; }
    [JsonPropertyName("currentFuelKg")] public double CurrentFuelKg { get; init; }
    [JsonPropertyName("capacityKg")] public double CapacityKg { get; init; }
    [JsonPropertyName("fuelWeightPerGallonLb")] public double FuelWeightPerGallonLb { get; init; }
    [JsonPropertyName("tanks")] public AarBridgeFuelTank[] Tanks { get; init; } = [];
}

public sealed record AarBridgeFuelTank
{
    [JsonPropertyName("tankId")] public string TankId { get; init; } = string.Empty;
    [JsonPropertyName("currentKg")] public double CurrentKg { get; init; }
    [JsonPropertyName("capacityKg")] public double CapacityKg { get; init; }
    [JsonPropertyName("writable")] public bool Writable { get; init; }
}
