using System.Globalization;
using RobotCommand.Core;
using Xunit;

namespace RobotCommand.Tests;

public sealed class BatteryHealthAssessmentTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-22T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly UnitBatteryConfiguration Configuration = new(4, 3.5, 3.3);

    [Fact]
    public void Assess_DoesNotTreatHighPercentageAsHealthyWhenCellVoltageIsLow()
    {
        var battery = CreateBattery(remaining: 100, cells: [3.2, 3.7, 3.7, 3.7]);

        var result = BatteryHealthAssessment.Assess(battery, Configuration, Now);

        Assert.Equal(BatteryHealthState.Critical, result.State);
        Assert.Equal(3.2, result.MinimumCellVoltageVolts);
    }

    [Fact]
    public void Assess_UnconfiguredBatteryIsUnverifiedAndStaleBatteryNeverAppearsHealthy()
    {
        var fresh = CreateBattery(remaining: 100, cells: [3.8, 3.8, 3.8, 3.8]);
        var stale = fresh with { ObservedAt = Now - TimeSpan.FromSeconds(7) };

        Assert.Equal(BatteryHealthState.Unverified, BatteryHealthAssessment.Assess(fresh, null, Now).State);
        Assert.Equal(BatteryHealthState.Stale, BatteryHealthAssessment.Assess(stale, Configuration, Now).State);
    }

    [Fact]
    public void Assess_UsesConfiguredPackVoltageWhenCellVoltagesAreUnavailable()
    {
        var battery = CreateBattery(remaining: 72, cells: []) with { PackVoltageVolts = 13.2 };

        var result = BatteryHealthAssessment.Assess(battery, Configuration, Now);

        Assert.Equal(BatteryHealthState.Critical, result.State);
        Assert.Equal(3.3, result.EffectiveVoltagePerCell);
    }

    [Fact]
    public void Assess_TreatsReportedZeroCellVoltageAsCriticalInsteadOfUnknown()
    {
        var battery = CreateBattery(remaining: 100, cells: [0, 3.8, 3.8, 3.8]);

        var result = BatteryHealthAssessment.Assess(battery, Configuration, Now);

        Assert.Equal(BatteryHealthState.Critical, result.State);
        Assert.Equal(0, result.MinimumCellVoltageVolts);
    }

    [Fact]
    public void Assess_AutopilotFaultAndLowStatesRemainAuthoritative()
    {
        var faulted = CreateBattery(remaining: 100, cells: [3.9, 3.9, 3.9, 3.9]) with { Faults = 1 };
        var low = CreateBattery(remaining: 100, cells: [3.9, 3.9, 3.9, 3.9]) with { ChargeState = 2 };

        Assert.Equal(BatteryHealthState.Faulted, BatteryHealthAssessment.Assess(faulted, Configuration, Now).State);
        Assert.Equal(BatteryHealthState.Low, BatteryHealthAssessment.Assess(low, Configuration, Now).State);
    }

    [Fact]
    public void Worst_SelectsMostSevereBatteryAcrossIds()
    {
        var healthy = BatteryHealthAssessment.Assess(CreateBattery(1, 100, [3.9, 3.9, 3.9, 3.9]), Configuration, Now);
        var critical = BatteryHealthAssessment.Assess(CreateBattery(2, 100, [3.2, 3.8, 3.8, 3.8]), Configuration, Now);

        Assert.Equal(BatteryHealthState.Critical, BatteryHealthAssessment.Worst([healthy, critical]));
        Assert.Equal((byte)1, healthy.Telemetry.Id);
        Assert.Equal((byte)2, critical.Telemetry.Id);
    }

    private static BatteryTelemetrySnapshot CreateBattery(
        double remaining,
        IReadOnlyList<double> cells) => CreateBattery(0, remaining, cells);

    private static BatteryTelemetrySnapshot CreateBattery(
        byte id,
        double remaining,
        IReadOnlyList<double> cells) => new(
            id,
            remaining,
            cells.Sum(),
            cells,
            null,
            null,
            null,
            null,
            Now);
}
