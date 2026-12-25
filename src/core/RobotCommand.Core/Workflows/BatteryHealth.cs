namespace RobotCommand.Core;

public enum BatteryHealthState
{
    Unknown,
    Unverified,
    Healthy,
    Low,
    Critical,
    Faulted,
    Stale
}

/// <summary>Raw, per-battery values received from a vehicle. Unknown MAVLink values stay null.</summary>
public sealed record BatteryTelemetrySnapshot(
    byte Id,
    double? RemainingPercent,
    double? PackVoltageVolts,
    IReadOnlyList<double> CellVoltagesVolts,
    double? CurrentAmps,
    double? ConsumedMilliampHours,
    byte? ChargeState,
    uint? Faults,
    DateTimeOffset ObservedAt,
    string Source = "BATTERY_STATUS");

/// <summary>App-side, per-unit voltage policy; it never changes autopilot parameters.</summary>
public sealed record UnitBatteryConfiguration(
    int CellCount,
    double LowVoltagePerCell,
    double CriticalVoltagePerCell)
{
    public bool IsValid => CellCount is >= 1 and <= 16 &&
                           double.IsFinite(LowVoltagePerCell) && LowVoltagePerCell is > 0 and <= 5 &&
                           double.IsFinite(CriticalVoltagePerCell) && CriticalVoltagePerCell is > 0 and <= 5 &&
                           CriticalVoltagePerCell < LowVoltagePerCell;
}

public sealed record BatteryHealthSnapshot(
    BatteryTelemetrySnapshot Telemetry,
    BatteryHealthState State,
    double? MinimumCellVoltageVolts,
    double? EffectiveVoltagePerCell,
    string Detail);

public static class BatteryHealthAssessment
{
    public static readonly TimeSpan FreshnessLimit = TimeSpan.FromSeconds(6);

    public static BatteryHealthSnapshot Assess(
        BatteryTelemetrySnapshot telemetry,
        UnitBatteryConfiguration? configuration,
        DateTimeOffset now)
    {
        var minCell = telemetry.CellVoltagesVolts.Count > 0
            ? telemetry.CellVoltagesVolts.Where(double.IsFinite).DefaultIfEmpty().Min()
            : (double?)null;
        var effectivePerCell = minCell ??
            (configuration is { IsValid: true } && telemetry.PackVoltageVolts is > 0
                ? telemetry.PackVoltageVolts / configuration.CellCount
                : null);

        if (now - telemetry.ObservedAt > FreshnessLimit || telemetry.ObservedAt > now + TimeSpan.FromSeconds(1))
            return new(telemetry, BatteryHealthState.Stale, minCell, effectivePerCell, "Battery telemetry is stale.");

        if (telemetry.Faults is > 0 || telemetry.ChargeState is >= 5 and <= 6)
            return new(telemetry, BatteryHealthState.Faulted, minCell, effectivePerCell, "The autopilot reports a battery fault.");

        var reportedState = telemetry.ChargeState switch
        {
            2 => BatteryHealthState.Low,
            3 or 4 => BatteryHealthState.Critical,
            _ => BatteryHealthState.Unknown
        };

        if (configuration is { IsValid: true } && effectivePerCell is { } voltagePerCell)
        {
            if (voltagePerCell <= configuration.CriticalVoltagePerCell)
                return new(telemetry, BatteryHealthState.Critical, minCell, voltagePerCell, "Cell voltage is at or below the configured critical threshold.");
            if (voltagePerCell <= configuration.LowVoltagePerCell)
                return new(telemetry, BatteryHealthState.Low, minCell, voltagePerCell, "Cell voltage is at or below the configured low threshold.");
        }

        if (reportedState is BatteryHealthState.Low or BatteryHealthState.Critical)
            return new(telemetry, reportedState, minCell, effectivePerCell, "The autopilot reports low battery state.");

        if (configuration is not { IsValid: true } || effectivePerCell is null)
            return new(telemetry, BatteryHealthState.Unverified, minCell, effectivePerCell, "Voltage thresholds are not configured or voltage is unavailable.");

        return new(telemetry, BatteryHealthState.Healthy, minCell, effectivePerCell, "Fresh battery telemetry is above configured thresholds.");
    }

    public static BatteryHealthState Worst(IEnumerable<BatteryHealthSnapshot> batteries)
    {
        var states = batteries.Select(item => item.State).ToArray();
        if (states.Length == 0) return BatteryHealthState.Unknown;
        if (states.Contains(BatteryHealthState.Faulted)) return BatteryHealthState.Faulted;
        if (states.Contains(BatteryHealthState.Critical)) return BatteryHealthState.Critical;
        if (states.Contains(BatteryHealthState.Low)) return BatteryHealthState.Low;
        if (states.Contains(BatteryHealthState.Stale)) return BatteryHealthState.Stale;
        if (states.Contains(BatteryHealthState.Unverified)) return BatteryHealthState.Unverified;
        return states.Contains(BatteryHealthState.Healthy) ? BatteryHealthState.Healthy : BatteryHealthState.Unknown;
    }
}
