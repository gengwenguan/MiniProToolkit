using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed class FanTrendHistoryTests
{
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static FanModeReadout Automatic(double second, int rpm = 1412) => new(
        new HardwareSnapshot(Origin.AddSeconds(second), 35, rpm, null, PowerMode.Silence, 3, null,
            FanControlMode.FirmwareAutomatic, null, null)
        { CpuPackagePowerWatts = 4.1, CpuFrequencyMhz = 2254 }, true, false, false, null, null);

    private static FanModeReadout Controlled(double second, FanCurveDecision decision, int duty) =>
        Automatic(second) with { Active = true, Result = new(true, decision), AppliedDuty = duty };

    [Fact]
    public void FirmwareRpmBelowTheManualFloorIsPlottedWithoutInventingControlValues()
    {
        var history = new FanTrendHistory();
        var state = Automatic(0);
        history.Add(state with { Sample = state.Sample with { TargetDuty = 40, TargetRpm = 2091 } });
        Assert.Equal(35d, Assert.Single(history.Points(HistoryChartSeries.CpuTemperature)).Value);
        Assert.Equal(1412d, Assert.Single(history.Points(HistoryChartSeries.ActualRpm)).Value);
        Assert.Equal(4.1, Assert.Single(history.Points(HistoryChartSeries.CpuPower)).Value);
        Assert.Empty(history.Points(HistoryChartSeries.TargetRpm));
        Assert.Empty(history.Points(HistoryChartSeries.Duty));
    }

    [Fact]
    public void TargetsTrackAppliedStepsAndStopOnHandbackOrEmergencyBypass()
    {
        var history = new FanTrendHistory();
        var step = FanCurveDecision.SetDuty(52, "set") with { TargetRpm = 2600 };
        var held = FanCurveDecision.NoChange("hold") with { TargetRpm = 2600 };
        history.Add(Controlled(0, step, 52));
        history.Add(Controlled(1, held, 52)); // Same duty is still being requested.
        history.Add(Automatic(2) with { Result = new(true, held), AppliedDuty = 52 });
        history.Add(Controlled(3, step, 52));
        history.Add(Controlled(4, FanCurveDecision.SetDuty(100, "emergency") with
            { Level = FanTemperatureLevel.Emergency, TargetRpm = 2600 }, 100));
        history.Add(Controlled(5, held, 52) with { Result = new(false, held, "write failed") });
        Assert.Equal(new double[] { 52, 52, 52, 100 }, history.Points(HistoryChartSeries.Duty).Select(p => p.Value));
        var targets = history.Points(HistoryChartSeries.TargetRpm).ToArray();
        Assert.Equal(new double[] { 2600, 2600, 2600 }, targets.Select(p => p.Value));
        Assert.Equal(new[] { true, false, true }, targets.Select(p => p.StartsLine));
    }

    [Fact]
    public void UsesTwoMinutesOfRealTimeAndCoalescesExtraCommandSamples()
    {
        var history = new FanTrendHistory();
        for (int second = 0; second <= 132; second++)
        {
            history.Add(Automatic(second, 1400));
            history.Add(Automatic(second + 0.2, 1500 + second));
        }
        var points = history.Points(HistoryChartSeries.ActualRpm).ToArray();
        Assert.Equal(121, history.Count);
        Assert.Equal(0, points[0].TimeFraction, 8);
        Assert.Equal(1, points[^1].TimeFraction);
        Assert.Equal(1512d, points[0].Value);
        Assert.Equal(1632d, points[^1].Value);
        history.Add(Automatic(300));
        Assert.Single(history.Points(HistoryChartSeries.ActualRpm));
        history.Add(Automatic(60, 1300)); // After a clock correction the new readings stay visible.
        Assert.Equal(1300d, Assert.Single(history.Points(HistoryChartSeries.ActualRpm)).Value);
    }

    [Fact]
    public void TenMinuteRetentionSwitchesDisplayWindowsWithoutLosingSamples()
    {
        var history = new FanTrendHistory(FanTrendHistory.LongWindow);
        for (int second = 0; second <= 605; second++)
            history.Add(Automatic(second, 1400 + second));

        Assert.Equal(601, history.Count);
        Assert.Equal(FanTrendHistory.ShortWindow, history.DisplayWindow);
        var twoMin = history.Points(HistoryChartSeries.ActualRpm).ToArray();
        Assert.Equal(121, twoMin.Length);
        Assert.Equal(1885d, twoMin[0].Value);
        Assert.Equal(2005d, twoMin[^1].Value);

        history.SetDisplayWindow(FanTrendHistory.LongWindow);
        var tenMin = history.Points(HistoryChartSeries.ActualRpm).ToArray();
        Assert.Equal(601, tenMin.Length);
        Assert.Equal(0, tenMin[0].TimeFraction, 8);
        Assert.Equal(1, tenMin[^1].TimeFraction);
        Assert.Equal(1405d, tenMin[0].Value);
        Assert.Equal(2005d, tenMin[^1].Value);

        var (midFraction, midSample) = history.Inspect(0.5);
        Assert.Equal(0.5, midFraction, 8);
        Assert.Equal(1705, midSample!.Fan1Rpm);

        history.SetDisplayWindow(FanTrendHistory.ShortWindow);
        Assert.Equal(121, history.Points(HistoryChartSeries.ActualRpm).Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => history.SetDisplayWindow(TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void MissingReadingsAndSuspensionLeaveSeparateLineSegments()
    {
        var history = new FanTrendHistory();
        history.Add(Automatic(0));
        var bad = Automatic(1);
        history.Add(bad with { Sample = bad.Sample with { Error = "sensor unavailable", CpuPackagePowerWatts = null } });
        history.Add(Automatic(2));
        history.Add(Automatic(3));
        history.Add(Automatic(10));
        foreach (var series in new[] { HistoryChartSeries.CpuTemperature, HistoryChartSeries.ActualRpm, HistoryChartSeries.CpuPower })
        {
            var points = history.Points(series).ToArray();
            Assert.Equal(new[] { true, true, false, true }, points.Select(p => p.StartsLine));
            Assert.Equal(2d / 120, points[1].TimeFraction - points[0].TimeFraction, 8);
        }
    }

    [Fact]
    public void CursorUsesOneRecordedTimestampForBothTracesAndDoesNotBridgeMissingTime()
    {
        var history = new FanTrendHistory();
        Assert.Null(history.Inspect(.5).Sample);
        history.Add(Automatic(0, 1400));
        var warm = Automatic(60, 2600);
        history.Add(warm with { Sample = warm.Sample with { CpuTemperatureC = 52 } });
        var bad = Automatic(61);
        history.Add(bad with { Sample = bad.Sample with { Error = "sensor unavailable" } });
        history.Add(Automatic(120, 3000));

        var (fraction, atPeak) = history.Inspect(60.4 / 120);
        Assert.Equal(.5, fraction, 8);
        Assert.Equal(52d, atPeak!.CpuTemperatureC);
        Assert.Equal(2600, atPeak.Fan1Rpm);
        var missing = history.Inspect(61d / 120).Sample;
        Assert.NotNull(missing);
        Assert.Null(missing.Fan1Rpm);
        Assert.Null(history.Inspect(.25).Sample);
        Assert.Null(history.Inspect(double.NaN).Sample);
        Assert.Equal(1400, history.Inspect(-.01).Sample!.Fan1Rpm);
        Assert.Equal(3000, history.Inspect(1.01).Sample!.Fan1Rpm);
    }

    [Fact]
    public void BothRpmSeriesShareOnePhysicalScaleAndFlatOrAbsentDataHasAnAxis()
    {
        var history = new FanTrendHistory();
        history.Add(Controlled(0, FanCurveDecision.SetDuty(90, "up") with { TargetRpm = 6100 }, 90));
        var rpm = FanTrendHistory.Axis(HistoryChartSeries.ActualRpm, history.Points(HistoryChartSeries.ActualRpm)
            .Concat(history.Points(HistoryChartSeries.TargetRpm)));
        Assert.Equal(HistoryChartUnit.Rpm, rpm.Unit);
        Assert.True(rpm.Minimum < 1412 && rpm.Maximum > 6100);
        var temperature = FanTrendHistory.Axis(HistoryChartSeries.CpuTemperature, history.Points(HistoryChartSeries.CpuTemperature));
        Assert.True(temperature.Minimum < 35 && temperature.Maximum > 35);
        var full = FanTrendHistory.Axis(HistoryChartSeries.Duty, [new(1, 100, true)]);
        Assert.Equal(100, full.Maximum);
        Assert.True(full.Minimum < full.Maximum);
        Assert.Equal(HistoryChartUnit.Watts, FanTrendHistory.Axis(HistoryChartSeries.CpuPower, []).Unit);
    }

    [Fact]
    public void OptionalCountersUpdateOnlyDisplayFieldsAndExpireInsteadOfFreezing()
    {
        var raw = Automatic(0).Sample with { CpuUsagePercent = null, CpuFrequencyMhz = null, CpuPackagePowerWatts = null };
        var measurement = new CpuMonitorSample(Origin, 3, 4.1, 2254);
        var displayed = measurement.ForDisplay(raw, Origin.AddSeconds(1));
        Assert.Equal(raw with { CpuUsagePercent = 3, CpuPackagePowerWatts = 4.1, CpuFrequencyMhz = 2254 }, displayed);
        Assert.Equal(raw, measurement.ForDisplay(raw, Origin.AddSeconds(4)));
        Assert.Equal(raw, measurement.ForDisplay(raw, Origin.AddSeconds(-1)));
        var oldEcSample = raw with { Timestamp = Origin.AddMinutes(-1) };
        Assert.Equal(oldEcSample, measurement.ForDisplay(oldEcSample, Origin));
        Assert.Equal(raw, new CpuMonitorSample(Origin, 101, double.NaN, 0).ForDisplay(raw, Origin));
        Assert.Equal(0, new CpuMonitorSample(Origin, 0, null, null).ForDisplay(raw, Origin).CpuUsagePercent);
    }

    [Fact]
    public void AMeasuredFortyPercentPointSetsTheManualMinimumForThatMachine()
    {
        Assert.Equal(2091, FanCalibration.Default.RpmForDuty(40));
        Assert.Equal(4083, FanCalibration.Default.RpmForDuty(100));
        (int, int)[] steps = [(55, 2600), (70, 3000), (82, 3800)];
        Assert.Throws<ArgumentException>(() => FanSpeedSteps.Create(FanCalibration.Default, 1412, steps));
        var measured = new FanCalibration([new(40, 1550), new(70, 2900), new(100, 3950)]);
        var custom = FanSpeedSteps.Create(measured, 1550, steps);
        Assert.Equal(1550, custom.Points[0].TargetRpm);
        Assert.Equal(40, custom.Points[0].DutyPercent);
        Assert.Throws<ArgumentException>(() => FanSpeedSteps.Create(measured, 1549, steps));
    }
}
