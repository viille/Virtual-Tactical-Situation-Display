namespace TacticalDisplay.App.Data;

/// <summary>Unknown means that fuel may have moved but could not be measured, so no amount may be reported.</summary>
public enum AarFuelApplyStatus { Success, Partial, Failed, Unknown }

public sealed record AarFuelReading(double CurrentFuelKg, double CapacityKg, DateTimeOffset SampledAtUtc);

public sealed record AarFuelApplyResult(double RequestedKg, double AppliedKg, AarFuelApplyStatus Status, string? Error = null);

public interface IAarFuelAdapter
{
    event EventHandler<AarFuelReading>? FuelSampled;
    bool IsAvailable { get; }
    bool CanReadFuel { get; }
    bool CanWriteFuel { get; }
    AarFuelReading? ReadFuel();
    Task<AarFuelApplyResult> ApplyFuelDeltaKgAsync(double deltaKg, CancellationToken cancellationToken);
}
