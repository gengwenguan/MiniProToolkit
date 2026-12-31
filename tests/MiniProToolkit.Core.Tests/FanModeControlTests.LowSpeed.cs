using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed partial class FanModeControlTests
{
    private static void Park(Rig rig, bool enableSteps = false)
    {
        rig.Temperature = 42;
        if (enableSteps) rig.Save(rig.Mode, Balanced);
        Assert.Null(rig.Control.EnableFixed(rig.Mode, 2700).ActionError);
        var stopped = rig.Control.Sample(0);
        Assert.Equal(0, stopped.FixedTargetRpm);
        Assert.Equal(0, stopped.AppliedDuty);
        Assert.Equal(new[] { 0 }, rig.LowDuties);
    }

    [Fact]
    public void LowSpeedZeroPersistsBeyondTheOldDeadlineAndKeepsIndependentReadbacks()
    {
        using var rig = new Rig();
        Park(rig);
        var history = new FanTrendHistory();
        var coasting = rig.Control.Sample(0);
        Assert.Equal(3300, coasting.Sample.Fan1Rpm);
        Assert.Equal(0, coasting.Result!.Decision.TargetRpm);
        rig.Rpm = 0;
        rig.Temperature = 58; // A held zero remains allowed above the entry boundary.
        for (int i = 0; i < 120; i++)
        {
            rig.Advance();
            var held = rig.Control.Sample(0);
            Assert.True(held.Active);
            Assert.False(held.SpinningUp);
            history.Add(held);
        }
        Assert.Equal(0d, history.Points(HistoryChartSeries.ActualRpm).Last().Value);
        Assert.Equal(0d, history.Points(HistoryChartSeries.TargetRpm).Last().Value);
        Assert.Equal(0d, history.Points(HistoryChartSeries.Duty).Last().Value);
        Assert.Single(rig.LowDuties);
        Assert.NotNull(rig.Leases.Read());
        rig.Reopen();
        Assert.False(rig.Control.Sample(0).Active);
        Assert.Null(rig.Leases.Read());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(500, 10)]
    [InlineData(1100, 22)]
    [InlineData(1990, 40)]
    public void LowSpeedPositiveTargetsUseCalibratedFeedForwardAndNeverIssueZero(int target, int expectedDuty)
    {
        using var rig = new Rig();
        rig.Temperature = 40;
        var state = rig.Control.EnableFixed(rig.Mode, target);
        Assert.Equal(target, state.FixedTargetRpm);
        Assert.Equal(expectedDuty, state.AppliedDuty);
        rig.Rpm = 3500;
        rig.Advance();
        var lowered = rig.Control.Sample(target);
        Assert.Equal(target, lowered.Result!.Decision.TargetRpm);
        Assert.InRange(lowered.AppliedDuty!.Value, 1, expectedDuty);
        Assert.DoesNotContain(0, rig.LowDuties);
    }

    [Fact]
    public void LowSpeedLeavingZeroUsesTheLatestPositiveTargetOnlyAfterFreshSpinupFeedback()
    {
        using var rig = new Rig();
        Park(rig);
        rig.Rpm = 0;
        var restart = rig.Control.Sample(1200);
        Assert.True(restart.SpinningUp);
        Assert.Equal(100, restart.AppliedDuty);
        int writes = rig.Duties.Count;
        rig.Rpm = 700;
        rig.ReadAt = DateTimeOffset.UtcNow.AddMilliseconds(-300);
        Assert.True(rig.Control.Sample(900).SpinningUp); // Read prior to kick, although RPM is nonzero.
        rig.ReadAt = null;
        var running = rig.Control.Sample(800);
        Assert.False(running.SpinningUp);
        Assert.Equal(800, running.Result!.Decision.TargetRpm);
        Assert.Equal(16, running.AppliedDuty);
        Assert.Equal(writes, rig.Duties.Count);
        Assert.Equal(new[] { 0, 16 }, rig.LowDuties);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LowSpeedOffVerifiesRestartThenRestoresTheModesPreference(bool custom)
    {
        using var rig = new Rig();
        Park(rig, custom);
        var path = Path.Combine(rig.Directory.FullName, "fan-steps-balance.json");
        var saved = custom ? File.ReadAllBytes(path) : null;
        rig.Rpm = 0;
        var restarting = rig.Control.DisableFixed();
        Assert.True(restarting.ReturningToMode);
        Assert.True(restarting.SpinningUp);
        int writes = rig.Duties.Count;
        Assert.True(rig.Control.DisableFixed().SpinningUp);
        Assert.Equal(writes, rig.Duties.Count);
        rig.Rpm = 1600; rig.Temperature = 66;
        var restored = rig.Control.Sample(0); // A pending slider event cannot cancel handback.
        Assert.Null(restored.FixedTargetRpm);
        Assert.Equal(custom, restored.Active);
        Assert.Equal(custom ? 3350 : (int?)null, restored.Result!.Decision.TargetRpm);
        if (custom) Assert.Equal(saved!, File.ReadAllBytes(path));
        else { Assert.False(File.Exists(path)); Assert.Null(rig.Leases.Read()); }
    }

    [Fact]
    public void LowSpeedThermalRestartUsesTheOriginalPolicyAndDoesNotRearmAfterCooling()
    {
        using var rig = new Rig();
        Park(rig, enableSteps: true);
        rig.Temperature = 60; rig.Rpm = 0;
        var hot = rig.Control.Sample(0);
        Assert.True(hot.ReturningToMode);
        Assert.Equal(100, hot.AppliedDuty);
        rig.Temperature = 91; rig.Rpm = 1900;
        var resumed = rig.Control.Sample(1);
        Assert.Null(resumed.FixedTargetRpm);
        Assert.Equal(FanTemperatureLevel.Emergency, resumed.Result!.Decision.Level);
        Assert.Equal(100, resumed.AppliedDuty);
        rig.Temperature = 43;
        Assert.Equal(2250, rig.Control.Sample(0).Result!.Decision.TargetRpm);
        Assert.Single(rig.LowDuties);
    }

    [Fact]
    public void LowSpeedWarmRequestsLeaveThePreviousTargetAndPositiveLowRpmAlsoExitsOnHeat()
    {
        using var rig = new Rig();
        rig.Control.EnableFixed(rig.Mode, 3000);
        rig.Temperature = 55;
        Assert.NotNull(rig.Control.Sample(0).ActionError);
        Assert.NotNull(rig.Control.Sample(1000).ActionError);
        Assert.Equal(3000, rig.Session.FixedTargetRpm);
        Assert.Empty(rig.LowDuties);
        rig.Temperature = 54; rig.Advance();
        var low = rig.Control.Sample(1000);
        Assert.Null(low.ActionError);
        Assert.Equal(1000, low.FixedTargetRpm);
        rig.Temperature = 60;
        Assert.True(rig.Control.Sample(1000).ReturningToMode);
        Assert.Equal(100, rig.Duties[^1].Duty);
        Assert.False(rig.Control.Sample().Active);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void LowSpeedModeSwitchUsesTheNewModesSettingsAfterRotationIsConfirmed()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Performance, Fast);
        rig.Control.Select(PowerMode.Balance);
        Park(rig);
        rig.Rpm = 0;
        var next = rig.Control.Select(PowerMode.Performance);
        Assert.Null(next.ActionError);
        Assert.True(next.ReturningToMode);
        Assert.Equal(100, next.AppliedDuty);
        rig.Temperature = 67; rig.Rpm = 2200;
        Assert.Equal(3850, rig.Control.Sample().Result!.Decision.TargetRpm);
        Assert.Null(rig.Session.FixedTargetRpm);
    }

    [Fact]
    public void LowSpeedIdleOrLostOwnershipCannotExecuteAQueuedZero()
    {
        using var rig = new Rig();
        rig.Temperature = 40;
        Assert.False(rig.Control.Sample(0).Active);
        Assert.NotNull(rig.Control.EnableFixed(PowerMode.Silence, 0).ActionError);
        rig.Control.EnableFixed(rig.Mode, 3000);
        rig.Leases.Clear();
        Assert.False(rig.Control.Sample(0).Active);
        Assert.Empty(rig.LowDuties);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void LowSpeedUsesTheMeasuredKnotAndInterpolatesFromStandstill()
    {
        var writes = new List<int>();
        var loop = new FixedRpmControlSession(FanCalibration.Default, writes.Add, () => { }, fullRange: true);
        Assert.Equal(20, loop.Start(1200).DutyPercent);
        Assert.Equal(10, loop.Start(600).DutyPercent);
        Assert.Equal(1, loop.Start(1).DutyPercent);
        Assert.Equal(new[] { 20, 10, 1 }, writes);
    }

    [Fact]
    public void LowSpeedPositiveRequestFromFirmwareStandstillStartsWithVerifiedSpinup()
    {
        using var rig = new Rig();
        rig.Temperature = 39; rig.Rpm = 0;
        Assert.True(rig.Control.EnableFixed(rig.Mode, 1100).SpinningUp);
        Assert.Empty(rig.LowDuties);
        Assert.Equal(100, rig.Control.Sample(1100).AppliedDuty);
        rig.Rpm = 650;
        Assert.Equal(22, rig.Control.Sample(1100).AppliedDuty);
        Assert.False(rig.Session.SpinningUp);
        rig.Rpm = 0;
        for (int i = 0; i < 3; i++) { rig.Advance(); rig.Control.Sample(1100); }
        Assert.False(rig.Session.Active); // For a positive target, genuine stall still hands back.
        Assert.DoesNotContain(0, rig.LowDuties);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("guardian")]
    [InlineData("lease")]
    [InlineData("missing-rpm")]
    [InlineData("stale")]
    [InlineData("throw")]
    public void LowSpeedFaultsHandBackWithoutRearming(string cause)
    {
        using var rig = new Rig();
        Park(rig);
        int writes = rig.Duties.Count;
        if (cause == "mode") rig.Mode = PowerMode.Performance;
        if (cause == "guardian") rig.Guardian = false;
        if (cause == "lease") rig.Leases.Clear();
        if (cause == "missing-rpm") rig.Rpm = null;
        if (cause == "stale") rig.ReadAt = DateTimeOffset.UtcNow.AddSeconds(-3);
        if (cause == "throw") rig.ThrowOnRead = true;
        var ended = rig.Control.Sample(0);
        Assert.False(ended.Active);
        Assert.Null(rig.Leases.Read());
        Assert.Equal(writes, rig.Duties.Count);
        rig.ThrowOnRead = false; rig.Rpm = 1500; rig.ReadAt = null; rig.Guardian = true;
        Assert.False(rig.Control.Sample(0).Active);
        Assert.Single(rig.LowDuties);
    }

    [Fact]
    public void LowSpeedRepeatedDisableDoesNotExtendTheSpinupDeadline()
    {
        using var rig = new Rig();
        Park(rig, enableSteps: true);
        rig.Rpm = 0;
        rig.Control.DisableFixed();
        for (int i = 0; i < 4; i++) { rig.Advance(); Assert.True(rig.Control.DisableFixed().SpinningUp); }
        rig.Advance();
        var ended = rig.Control.Sample(0);
        Assert.False(ended.Active);
        Assert.Equal(FanCurveAction.RestoreAutomatic, ended.Result!.Decision.Action);
        Assert.Null(rig.Leases.Read());
        Assert.Single(rig.LowDuties);
    }

    [Fact]
    public void LowSpeedAmbiguousStopWriteAndRecoveryFailureKeepOnlyRecoveryAlive()
    {
        using var rig = new Rig();
        rig.Temperature = 40;
        rig.FailLowDutyWrite = rig.FailRestore = true;
        var failed = rig.Control.EnableFixed(rig.Mode, 0);
        Assert.NotNull(failed.ActionError);
        Assert.True(failed.Recovery);
        Assert.False(failed.Active);
        rig.FailRestore = false; rig.ThrowOnRead = true;
        Assert.False(rig.Control.Sample(0).Recovery);
        Assert.Single(rig.LowDuties);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void LowSpeedFailedSpinupWriteHandsBackImmediately()
    {
        using var rig = new Rig();
        Park(rig);
        rig.Rpm = 0; rig.FailCoolingWrite = true;
        var ended = rig.Control.DisableFixed();
        Assert.NotNull(ended.ActionError);
        Assert.False(ended.Active);
        Assert.Null(rig.Leases.Read());
        Assert.Single(rig.LowDuties);
    }
}
