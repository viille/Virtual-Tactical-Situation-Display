namespace TacticalDisplay.App.Data;

/// <param name="HasCommBus">Only a library with the CommBus functions of MSFS 2024 reaches the AAR Bridge.</param>
public sealed record SimConnectLibrary(string Version, bool HasCommBus);

public interface IAarBridgeTransport
{
    bool IsConnected { get; }
    /// <summary>The loaded SimConnect.dll, or null before the first connection.</summary>
    SimConnectLibrary? Library => null;
    /// <summary>Why there is no connection, when it is not just a simulator that is not running.</summary>
    string? ConnectionFault => null;
    Task<AarBridgeResponse> SendAsync(AarBridgeRequest request, CancellationToken cancellationToken);
}
