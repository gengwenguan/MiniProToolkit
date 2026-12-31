using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed partial class FanModeControlTests
{
    private static readonly FanCalibration Calibration = new([new(40, 2000), new(100, 5000)]);
    private static FanCurveSettings Quiet => FanSpeedSteps.Create(Calibration, 2000,
        [(60, 2500), (72, 3000), (84, 3800)]);
    private static FanCurveSettings Balanced => FanSpeedSteps.Create(Calibration, 2250,
        [(50, 2750), (64, 3350), (83, 4200)]);
    private static FanCurveSettings Fast => FanSpeedSteps.Create(Calibration, 2400,
        [(45, 3000), (60, 3850), (75, 4700)]);

    [Fact]
    public void EachModeRecallsItsOwnThresholdsAndTargetAcrossRestart()
    {
        using var rig = new Rig();
        var modes = new[] { (PowerMode.Silence, Quiet, 2500), (PowerMode.Balance, Balanced, 3350),
            (PowerMode.Performance, Fast, 3850) };
        foreach (var (mode, steps, rpm) in modes)
        {
            Assert.False(rig.Control.Select(mode).Active);
            var saved = rig.Control.SaveAndEnable(mode, steps);
            Assert.Null(saved.ActionError);
            Assert.Equal(rpm, saved.Result!.Decision.TargetRpm);
        }
        rig.Reopen();
        int writes = rig.Duties.Count;
        Assert.False(rig.Control.Sample().Active);
        Assert.Equal(writes, rig.Duties.Count);
        foreach (var (mode, steps, rpm) in modes)
        {
            var recalled = rig.Control.Select(mode);
            Assert.Null(recalled.ActionError);
            Assert.True(recalled.Active);
            Assert.Equal(mode, rig.Session.ActiveMode);
            Assert.Equal(steps.Points.ToArray(), recalled.Profile!.Settings.Points.ToArray());
            Assert.Equal(rpm, recalled.Result!.Decision.TargetRpm); // Same 67 °C input for all three.
            Assert.Equal(mode, rig.Duties[^1].Mode);
        }
    }

    [Fact]
    public void RestoreAutomaticDisablesOnlyThisModesRecallAndKeepsItsNumbers()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Silence, Quiet);
        rig.Save(PowerMode.Performance, Fast);
        Assert.Null(rig.Control.RestoreAutomatic().ActionError);
        rig.Reopen();
        Assert.True(rig.Control.Select(PowerMode.Silence).Active);
        var automatic = rig.Control.Select(PowerMode.Performance);
        Assert.False(automatic.Active);
        Assert.False(automatic.Profile!.ApplyOnSelection);
        Assert.Equal(Fast.Points.ToArray(), automatic.Profile.Settings.Points.ToArray());
        Assert.Null(rig.Leases.Read());
        Assert.True(rig.Control.SaveAndEnable(PowerMode.Performance, automatic.Profile.Settings).Active);
    }

    [Fact]
    public void Legacy021FileSeedsEditorsWithoutGrantingTakeover()
    {
        using var rig = new Rig();
        const string legacy = """
            {"version":2,"points":[{"temperatureC":3,"dutyPercent":40,"targetRpm":2000},
            {"temperatureC":60,"dutyPercent":50,"targetRpm":2500},{"temperatureC":72,"dutyPercent":60,"targetRpm":3000},
            {"temperatureC":84,"dutyPercent":76,"targetRpm":3800}],"minimumDutyPercent":40,"maximumDutyPercent":100,
            "emergencyDutyPercent":100,"hysteresisC":2,"maximumDutyChangePerTick":10,"emergencyTemperatureC":90,
            "useTemperatureSteps":true}
            """;
        var path = Path.Combine(rig.Directory.FullName, "fan-steps.json");
        File.WriteAllText(path, legacy);
        rig.Reopen();
        foreach (var mode in new[] { PowerMode.Silence, PowerMode.Balance, PowerMode.Performance })
        {
            var view = rig.Control.Select(mode);
            Assert.False(view.Active);
            Assert.Equal(Quiet.Points.ToArray(), view.Profile!.Settings.Points.ToArray());
        }
        Assert.Empty(rig.Duties);
        Assert.Empty(rig.Directory.GetFiles("fan-steps-*.json"));
        rig.Save(PowerMode.Balance, Balanced);
        rig.Reopen();
        Assert.True(rig.Control.Select(PowerMode.Balance).Active);
        Assert.False(rig.Control.Select(PowerMode.Silence).Active);
        Assert.Equal(legacy, File.ReadAllText(path));
    }

    [Fact]
    public void ExternalModeChangeRejectsAStaleEditorAndReleasesOldControl()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Silence, Quiet);
        rig.Mode = PowerMode.Performance;
        int writes = rig.Duties.Count;
        var rejected = rig.Control.SaveAndEnable(PowerMode.Silence, Fast);
        Assert.NotNull(rejected.ActionError);
        Assert.False(rejected.Active);
        Assert.Equal(FanCurveAction.RestoreAutomatic, rejected.Result!.Decision.Action);
        Assert.False(rig.Control.Sample().Active);
        Assert.Equal(writes, rig.Duties.Count);
        Assert.Null(rig.Leases.Read());
        Assert.Equal(Quiet.Points.ToArray(), rig.Control.Select(PowerMode.Silence).Profile!.Settings.Points.ToArray());
        Assert.False(File.Exists(Path.Combine(rig.Directory.FullName, "fan-steps-performance.json")));
    }

    [Theory]
    [InlineData("readback")]
    [InlineData("guardian")]
    [InlineData("high-temperature")]
    [InlineData("rpm")]
    public void SavedModeNeedsAConfirmedModeAndSafeReadingsBeforeItsFirstWrite(string failure)
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Performance, Fast);
        rig.Control.Select(PowerMode.Balance);
        int writes = rig.Duties.Count;
        rig.IgnoreModeWrite = failure == "readback";
        rig.Guardian = failure != "guardian";
        rig.Temperature = failure == "high-temperature" ? 90 : 67;
        rig.Rpm = failure == "rpm" ? null : 3300;
        var refused = rig.Control.Select(PowerMode.Performance);
        Assert.NotNull(refused.ActionError);
        Assert.False(refused.Active);
        Assert.Null(rig.Leases.Read());
        Assert.False(rig.Control.Sample().Active);
        Assert.Equal(writes, rig.Duties.Count);
    }

    [Fact]
    public void CorruptProfileFallsBackOnlyForTheAffectedMode()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Silence, Quiet);
        rig.Save(PowerMode.Performance, Fast);
        var path = Path.Combine(rig.Directory.FullName, "fan-steps-silence.json");
        File.WriteAllText(path, "{broken");
        rig.Reopen();
        var invalid = rig.Control.Select(PowerMode.Silence);
        Assert.False(invalid.Active);
        Assert.NotNull(invalid.Profile!.Warning);
        Assert.Equal("{broken", File.ReadAllText(path));
        Assert.Equal(3850, rig.Control.Select(PowerMode.Performance).Result!.Decision.TargetRpm);
    }

    [Fact]
    public void FailedSaveReturnsControlAndKeepsOtherProfilesIntact()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Balance, Balanced);
        rig.Control.Select(PowerMode.Performance);
        rig.Directory.CreateSubdirectory("fan-steps-performance.json");
        var failure = Record.Exception(() => rig.Control.SaveAndEnable(PowerMode.Performance, Fast));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.False(rig.Session.Active);
        Assert.Null(rig.Leases.Read());
        Assert.Empty(rig.Directory.GetFiles("*.tmp"));
        Assert.True(rig.Control.Select(PowerMode.Balance).Active);
    }

    [Fact]
    public void RepeatedModeClickKeepsEmergencyCoolingAndDoesNotReacquireALostLease()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Silence, Quiet);
        int switches = rig.ModeWrites;
        rig.Temperature = 90;
        var hot = rig.Control.Select(PowerMode.Silence);
        Assert.True(hot.Active);
        Assert.Equal(FanTemperatureLevel.Emergency, hot.Result!.Decision.Level);
        Assert.Equal(100, rig.Duties[^1].Duty);
        rig.Leases.Clear();
        int writes = rig.Duties.Count;
        var stopped = rig.Control.Select(PowerMode.Silence);
        Assert.False(stopped.Active);
        Assert.NotNull(stopped.ActionError);
        Assert.Null(rig.Leases.Read());
        Assert.Equal(writes, rig.Duties.Count);
        Assert.Equal(switches, rig.ModeWrites);
    }

    [Fact]
    public void FixedSliderAppliesLatestValueAtControlCadenceAndReturnsToCurrentTemperatureBand()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Balance, Balanced);
        var file = Path.Combine(rig.Directory.FullName, "fan-steps-balance.json");
        var original = File.ReadAllBytes(file);
        var manual = rig.Control.EnableFixed(rig.Mode, 2500);
        Assert.Null(manual.ActionError);
        Assert.Equal(2500, manual.FixedTargetRpm);
        Assert.Equal(50, manual.AppliedDuty);
        int count = rig.Duties.Count;
        rig.Temperature = 86; // Saved band would now request 4200 RPM.
        Assert.Equal(2500, rig.Control.Sample(2900).FixedTargetRpm);
        Assert.Equal(2500, rig.Control.Sample(4100).FixedTargetRpm);
        Assert.Equal(count, rig.Duties.Count);
        rig.Advance();
        manual = rig.Control.Sample(3200);
        Assert.Equal(3200, manual.Result!.Decision.TargetRpm);
        Assert.Equal(64, manual.AppliedDuty); // Calibrated feed-forward; 3300 actual is in the deadband.
        Assert.Equal(count + 1, rig.Duties.Count);
        var history = new FanTrendHistory();
        history.Add(manual);
        Assert.Equal(3200, Assert.Single(history.Points(HistoryChartSeries.TargetRpm)).Value);
        Assert.Equal(3300, Assert.Single(history.Points(HistoryChartSeries.ActualRpm)).Value);
        var resumed = rig.Control.DisableFixed();
        Assert.True(resumed.Active);
        Assert.Null(resumed.FixedTargetRpm);
        Assert.Equal(4200, resumed.Result!.Decision.TargetRpm);
        Assert.Equal(4200, rig.Control.Sample(5000).Result!.Decision.TargetRpm);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public void FixedFromFirmwareUsesLocalCalibrationAndNeverPersistsTakeover()
    {
        using var rig = new Rig();
        rig.Temperature = 42;
        var manual = rig.Control.EnableFixed(rig.Mode, 1412);
        Assert.Equal(1412, manual.FixedTargetRpm);
        Assert.Equal(28, manual.AppliedDuty);
        rig.Rpm = 5000; rig.Advance();
        Assert.Equal(5000, rig.Control.Sample(5100).FixedTargetRpm);
        Assert.Equal(100, rig.Duties[^1].Duty);
        Assert.False(rig.Control.DisableFixed().Active);
        Assert.Null(rig.Leases.Read());
        int count = rig.Duties.Count;
        Assert.False(rig.Control.Sample(4500).Active);
        Assert.Equal(count, rig.Duties.Count);
        Assert.Empty(rig.Directory.GetFiles("fan-steps-*.json"));
        rig.Control.EnableFixed(rig.Mode, 3000);
        rig.Reopen();
        Assert.False(rig.Control.Sample(4000).Active);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void FixedEmergencyLatchRequiresExplicitHandback()
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        rig.Control.EnableFixed(rig.Mode, 2800);
        rig.Temperature = 90;
        var hot = rig.Control.Sample(2000); // Even before another second has elapsed.
        Assert.True(hot.EmergencyLatched);
        Assert.True(hot.Result!.Decision.EmergencyLatched);
        Assert.Null(hot.Result.Decision.TargetRpm);
        Assert.Equal(100, hot.AppliedDuty);
        rig.Temperature = 62; rig.Advance();
        var cooled = rig.Control.Sample(2000);
        Assert.True(cooled.EmergencyLatched);
        Assert.Equal(100, cooled.AppliedDuty);

        // Neither turning off fixed RPM nor switching modes may release the 90 C latch.
        var refusedOff = rig.Control.DisableFixed();
        Assert.NotNull(refusedOff.ActionError);
        Assert.True(refusedOff.EmergencyLatched);
        Assert.Equal(100, refusedOff.AppliedDuty);
        Assert.NotNull(refusedOff.FixedTargetRpm);

        var refusedMode = rig.Control.Select(PowerMode.Performance);
        Assert.NotNull(refusedMode.ActionError);
        Assert.True(refusedMode.EmergencyLatched);
        Assert.Equal(100, refusedMode.AppliedDuty);

        // Explicit handback clears the latch and returns control to firmware automatic.
        var released = rig.Control.HandBack();
        Assert.Null(released.ActionError);
        Assert.False(released.EmergencyLatched);
        Assert.False(released.Active);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void RestoreAutomaticSucceedsEvenWhenPostRestoreReadThrows()
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        rig.ThrowOnRead = true;
        var result = rig.Control.RestoreAutomatic();
        Assert.False(result.Active);
        Assert.Null(rig.Leases.Read());
        Assert.NotNull(result.Sample.Error);
        Assert.Contains("已请求主机自动调速", result.ActionError);
    }

    [Theory]
    [InlineData("guardian")]
    [InlineData("lease")]
    [InlineData("mode")]
    public void FixedLosesControlOnFaultAndSubsequentSliderOrOffEventsCannotReacquire(string cause)
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        rig.Control.EnableFixed(rig.Mode, 3500);
        if (cause == "guardian") rig.Guardian = false;
        if (cause == "lease") rig.Leases.Clear();
        if (cause == "mode") rig.Mode = PowerMode.Silence;
        int count = rig.Duties.Count;
        Assert.False(rig.Control.Sample(4200).Active);
        Assert.Null(rig.Leases.Read());
        rig.Guardian = true;
        Assert.False(rig.Control.DisableFixed().Active);
        Assert.False(rig.Control.Sample(4100).Active);
        Assert.Equal(count, rig.Duties.Count);
    }

    [Fact]
    public void FixedSliderChangesDoNotResetStallDetectionAndNextExplicitModeSelectionUsesItsOwnProfile()
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Performance, Fast);
        rig.Control.Select(PowerMode.Balance);
        rig.Control.EnableFixed(rig.Mode, 3000);
        rig.Rpm = 50;
        foreach (int rpm in new[] { 2900, 3300, 3600 })
        {
            rig.Advance();
            rig.Control.Sample(rpm);
        }
        Assert.False(rig.Session.Active);
        Assert.Null(rig.Leases.Read());
        rig.Rpm = 3300;
        Assert.True(rig.Control.EnableFixed(rig.Mode, 3000).Active);
        var switched = rig.Control.Select(PowerMode.Performance);
        Assert.Null(switched.FixedTargetRpm);
        Assert.Equal(3850, switched.Result!.Decision.TargetRpm);
    }

    [Fact]
    public void FixedRequiresMatchingModeServiceAndSafeReadbackBeforeTakingTheLease()
    {
        using var rig = new Rig();
        Assert.NotNull(rig.Control.EnableFixed(PowerMode.Silence, 3000).ActionError);
        rig.Guardian = false;
        Assert.NotNull(rig.Control.EnableFixed(rig.Mode, 3000).ActionError);
        rig.Guardian = true; rig.Temperature = 90;
        Assert.NotNull(rig.Control.EnableFixed(rig.Mode, 3000).ActionError);
        rig.Temperature = 60; rig.Rpm = 12000;
        Assert.NotNull(rig.Control.EnableFixed(rig.Mode, 3000).ActionError);
        Assert.Empty(rig.Duties);
        Assert.Null(rig.Leases.Read());
    }

    [Fact]
    public void FixedHandbackRetriesAfterAnIoFailureWithoutStartingAnotherController()
    {
        using var rig = new Rig();
        rig.Control.EnableFixed(rig.Mode, 3000);
        rig.FailRestore = true;
        var failed = rig.Control.DisableFixed();
        Assert.NotNull(failed.ActionError);
        Assert.True(failed.Recovery);
        Assert.Null(failed.FixedTargetRpm);
        Assert.True(rig.Session.RecoveryPending);
        rig.FailRestore = false;
        var retry = rig.Control.Sample(4200);
        Assert.False(retry.Active);
        Assert.False(retry.Recovery);
        Assert.Null(rig.Leases.Read());
        Assert.Single(rig.Duties);
    }

    [Fact]
    public void StoreUsesDifferentiatedModeDefaultsWhenNoLegacyFileExists()
    {
        using var rig = new Rig();
        var silence = rig.Profiles.For(PowerMode.Silence)!.Settings;
        var balance = rig.Profiles.For(PowerMode.Balance)!.Settings;
        var performance = rig.Profiles.For(PowerMode.Performance)!.Settings;
        Assert.Equal(FanSpeedSteps.DefaultForMode(Calibration, PowerMode.Silence).Points.ToArray(), silence.Points.ToArray());
        Assert.Equal(FanSpeedSteps.DefaultForMode(Calibration, PowerMode.Balance).Points.ToArray(), balance.Points.ToArray());
        Assert.Equal(FanSpeedSteps.DefaultForMode(Calibration, PowerMode.Performance).Points.ToArray(), performance.Points.ToArray());
        Assert.NotEqual(silence.Points.ToArray(), performance.Points.ToArray());
    }

    [Fact]
    public void TryApplyCurrentModeOnStartupAppliesOnlyWhenOptedInAndSafe()
    {
        using var rig = new Rig();
        // Profile has ApplyOnSelection=false: stays passive with zero writes.
        var passive = rig.Control.TryApplyCurrentModeOnStartup();
        Assert.False(passive.Active);
        Assert.Null(passive.ActionError);
        Assert.Empty(rig.Duties);
        Assert.Equal(0, rig.ModeWrites);

        // Save Balance with ApplyOnSelection=true, then reopen cleanly.
        rig.Save(PowerMode.Balance, Balanced);
        rig.Reopen();
        int writesBefore = rig.Duties.Count;
        int modeWritesBefore = rig.ModeWrites;

        // Unsafe conditions refuse cleanly without writing.
        rig.Guardian = false;
        var noGuardian = rig.Control.TryApplyCurrentModeOnStartup();
        Assert.False(noGuardian.Active);
        Assert.NotNull(noGuardian.ActionError);
        Assert.Equal(writesBefore, rig.Duties.Count);

        rig.Guardian = true;
        rig.Temperature = 90;
        var tooHot = rig.Control.TryApplyCurrentModeOnStartup();
        Assert.False(tooHot.Active);
        Assert.NotNull(tooHot.ActionError);
        Assert.Equal(writesBefore, rig.Duties.Count);

        rig.Temperature = 67;
        rig.Rpm = 0;
        var zeroRpm = rig.Control.TryApplyCurrentModeOnStartup();
        Assert.False(zeroRpm.Active);
        Assert.NotNull(zeroRpm.ActionError);
        Assert.Equal(writesBefore, rig.Duties.Count);

        // Safe conditions enable current mode without calling setMode.
        rig.Rpm = 3300;
        var started = rig.Control.TryApplyCurrentModeOnStartup();
        Assert.True(started.Active);
        Assert.Null(started.ActionError);
        Assert.Equal(modeWritesBefore, rig.ModeWrites);
        Assert.Equal(3350, started.Result!.Decision.TargetRpm);
        Assert.True(rig.Duties.Count > writesBefore);
    }

    private sealed class ControlClock : TimeProvider
    {
        public long Ticks;
        private DateTimeOffset _lastUtc;
        // Simulate distinct sensor acquisitions even on hosts with coarse wall-clock resolution.
        public override DateTimeOffset GetUtcNow()
        {
            var now = base.GetUtcNow();
            _lastUtc = now > _lastUtc ? now : _lastUtc.AddTicks(1);
            return _lastUtc;
        }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private sealed class Rig : IFanControlTarget, IFanLowDutyTarget, IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory();
        private readonly FanCurveLeaseGate _gate = new();
        private readonly ControlClock _clock = new();
        public bool FailRestore;
        public bool ThrowOnRead;
        public bool FailLowDutyWrite;
        public bool FailCoolingWrite;
        public DateTimeOffset? ReadAt;
        public DateTimeOffset SampleTime => _clock.GetUtcNow();
        public List<int> LowDuties { get; } = [];
        public void Advance() => _clock.Ticks += TimeSpan.TicksPerSecond;
        public GuardianLeaseStore Leases { get; }
        public FanStepSession Session { get; private set; } = null!;
        public FanModeControl Control { get; private set; } = null!;
        public FanModeStepStore Profiles { get; private set; } = null!;
        public PowerMode Mode = PowerMode.Balance;
        public int ModeWrites;
        public int Restores;
        public bool IgnoreModeWrite;
        public bool Guardian = true;
        public double Temperature = 67;
        public int? Rpm = 3300;
        public List<(PowerMode Mode, int Duty)> Duties { get; } = [];

        public Rig()
        {
            Leases = new(Path.Combine(Directory.FullName, "lease.json"));
            Reopen();
        }
        public void Reopen()
        {
            Session?.Restore();
            Session = new(this, Calibration, Leases, _gate, Environment.ProcessId, DateTimeOffset.UtcNow, _clock);
            Profiles = new(Calibration, Directory.FullName);
            Control = new(Session, Profiles,
                () => ThrowOnRead ? throw new IOException("simulated read failure") :
                    new(ReadAt ?? SampleTime, Temperature, Rpm, null, Mode, null, null, FanControlMode.Unknown, null, null),
                mode => { ModeWrites++; if (!IgnoreModeWrite) Mode = mode; }, () => Guardian);
        }
        public void Save(PowerMode mode, FanCurveSettings settings)
        {
            Assert.Null(Control.Select(mode).ActionError);
            Assert.Null(Control.SaveAndEnable(mode, settings).ActionError);
        }
        public void SetCurveDuty(int duty)
        {
            Assert.True(_gate.MayWrite);
            Assert.InRange(duty, 40, 100);
            Duties.Add((Mode, duty));
            if (FailCoolingWrite) throw new IOException("simulated cooling write failure");
        }
        public void SetLowDuty(int duty, HardwareSnapshot sample)
        {
            Assert.True(_gate.MayWrite);
            FanStopPolicy.ValidateLowWrite(duty, sample, _clock.GetUtcNow());
            LowDuties.Add(duty);
            if (FailLowDutyWrite) throw new IOException("simulated write failure after dispatch");
        }
        public void RestoreAutomatic()
        {
            Restores++;
            _gate.Close();
            if (FailRestore) throw new IOException("simulated failure");
            Leases.ClearOwned(Environment.ProcessId);
        }
        public void Dispose() => Directory.Delete(true);
    }
}
