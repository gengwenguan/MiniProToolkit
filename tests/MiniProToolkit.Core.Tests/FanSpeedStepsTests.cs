using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed class FanSpeedStepsTests
{
    private static readonly FanCalibration Calibration = new([new(40, 2000), new(100, 5000)]);
    private static FanCurveSettings Settings() => FanSpeedSteps.Create(Calibration, 2000,
        [(55, 2600), (70, 3500), (82, 4400)]);
    private static HardwareSnapshot Sample(double temperature, int rpm = 3500) => new(
        DateTimeOffset.UtcNow, temperature, rpm, null, PowerMode.Balance, null, null,
        FanControlMode.FirmwareAutomatic, null, null);

    [Fact]
    public void SmallTemperatureChangesCrossExactThresholdsAndKeepTheCoolingBand()
    {
        var settings = Settings();
        var engine = new FanCurveEngine(settings, Calibration);
        foreach (var (temperature, rpm) in new (double, int)[] {
            (35, 2000), (54.9, 2000), (55, 2600), (69.8, 2600), (69.9, 2600),
            (70, 3500), (69.9, 3500), (68, 3500), (67.9, 2600), (82.1, 4400), (30, 2000) })
            Assert.Equal(rpm, engine.Evaluate(Sample(temperature, rpm)).TargetRpm);
        Assert.Equal(52, settings.CurveDutyAt(69.9));
        Assert.Equal(70, settings.CurveDutyAt(70));
    }

    [Fact]
    public void EmergencyBypassesTheRampAndStaleReadingsResetTheBand()
    {
        var engine = new FanCurveEngine(Settings(), Calibration);
        Assert.Equal(40, engine.Evaluate(Sample(35, 2000)).DutyPercent);
        var hot = engine.Evaluate(Sample(90, 2000));
        Assert.Equal(FanTemperatureLevel.Emergency, hot.Level);
        Assert.Equal(100, hot.DutyPercent);
        Assert.Equal(FanCurveRpmTrackingState.EmergencyBypass, hot.TrackingState);
        Assert.Equal(4400, engine.Evaluate(Sample(81, 4400)).TargetRpm);
        var stale = Sample(80) with { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Assert.Equal(FanCurveAction.RestoreAutomatic, engine.Evaluate(stale).Action);
        Assert.Equal(3500, engine.Evaluate(Sample(81, 3500)).TargetRpm);
    }

    [Fact]
    public void DefaultStepsSurviveMultiTickSlopeRampToFullSpeed()
    {
        var defaults = FanSpeedSteps.Default(FanCalibration.Default);
        var engine = new FanCurveEngine(defaults, FanCalibration.Default);
        Assert.Equal(40, engine.Evaluate(Sample(40, FanCalibration.Default.RpmForDuty(40))).DutyPercent);
        int[] rampingRpms = [2091, 2450, 2850, 3200, 3550, 3850, 4083];
        FanCurveDecision decision = null!;
        foreach (var rpm in rampingRpms)
        {
            decision = engine.Evaluate(Sample(82, rpm));
            Assert.NotEqual(FanCurveAction.RestoreAutomatic, decision.Action);
            Assert.False(decision.RpmFeedbackFault);
        }
        Assert.Equal(100, engine.CurrentDuty);
        Assert.Equal(4083, decision.TargetRpm);
    }

    [Fact]
    public void DefaultForModeProvidesDistinctCurvesThatSurviveSlopeRamps()
    {
        var silence = FanSpeedSteps.DefaultForMode(FanCalibration.Default, PowerMode.Silence);
        var balance = FanSpeedSteps.DefaultForMode(FanCalibration.Default, PowerMode.Balance);
        var performance = FanSpeedSteps.DefaultForMode(FanCalibration.Default, PowerMode.Performance);

        Assert.Equal(FanSpeedSteps.Default(FanCalibration.Default).Points.ToArray(), balance.Points.ToArray());
        Assert.NotEqual(silence.Points.ToArray(), balance.Points.ToArray());
        Assert.NotEqual(balance.Points.ToArray(), performance.Points.ToArray());
        Assert.True(silence.Points[1].TemperatureC > performance.Points[1].TemperatureC);
        Assert.True(silence.Points[^1].TargetRpm < performance.Points[^1].TargetRpm);

        foreach (var settings in new[] { silence, balance, performance })
        {
            var engine = new FanCurveEngine(settings, FanCalibration.Default);
            Assert.Equal(settings.Points[0].DutyPercent,
                engine.Evaluate(Sample(40, settings.Points[0].TargetRpm!.Value)).DutyPercent);
            var target = settings.Points[^1];
            var decision = engine.Evaluate(Sample(target.TemperatureC, settings.Points[0].TargetRpm!.Value));
            Assert.NotEqual(FanCurveAction.RestoreAutomatic, decision.Action);
            Assert.False(decision.RpmFeedbackFault);
        }
    }

    [Theory]
    [InlineData(55, 2500, 55, 3500)]
    [InlineData(55, 3000, 70, 2600)]
    [InlineData(55, 1900, 70, 3500)]
    [InlineData(55, 2500, 70, 5100)]
    [InlineData(55, 2500, 90, 3500)]
    public void EditorRejectsUnorderedOrUnreachableBands(int t1, int r1, int t2, int r2) =>
        Assert.Throws<ArgumentException>(() => FanSpeedSteps.Create(Calibration, 2000,
            [(t1, r1), (t2, r2), (85, 4500)]));

    [Fact]
    public void StepSettingsRoundTripBesideAnUnchangedLegacyCurve()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var legacy = new FanCurveConfigurationStore(Path.Combine(directory.FullName, "fan-curve.json"));
            const string legacyJson = """
                {"version":2,"points":[{"temperatureC":40,"dutyPercent":40},{"temperatureC":80,"dutyPercent":80}],
                 "minimumDutyPercent":40,"maximumDutyPercent":100,"emergencyDutyPercent":100,
                 "hysteresisC":2,"maximumDutyChangePerTick":10,"emergencyTemperatureC":90}
                """;
            File.WriteAllText(legacy.Path, legacyJson);
            Assert.False(legacy.Load().UseTemperatureSteps);
            Assert.Equal(60, legacy.Load().CurveDutyAt(60));
            var store = new FanCurveConfigurationStore(Path.Combine(directory.FullName, "fan-steps.json"));
            Assert.True(FanSpeedSteps.Read(store, Calibration).UseTemperatureSteps);
            Assert.False(File.Exists(store.Path));
            store.Save(Settings());
            var loaded = FanSpeedSteps.Read(store, Calibration);
            Assert.Equal(Settings().Points.ToArray(), loaded.Points.ToArray());
            Assert.Equal(2600, new FanCurveEngine(loaded, Calibration).Evaluate(Sample(69)).TargetRpm);
            var smallerFan = new FanCalibration([new(40, 1500), new(100, 3000)]);
            Assert.Throws<ArgumentException>(() => FanSpeedSteps.Read(store, smallerFan));
            Assert.Equal(legacyJson, File.ReadAllText(legacy.Path));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void IdleAndRejectedStartupNeverWriteOrReplaceAnExistingLease()
    {
        using var rig = new Rig();
        Assert.Null(rig.Session.Tick(Sample(40), true));
        rig.Session.Restore();
        Assert.Throws<InvalidOperationException>(() => rig.Session.Start(Settings(), Sample(40), false));
        Assert.Throws<InvalidOperationException>(() => rig.Session.Start(Settings(), Sample(90), true));
        Assert.Throws<InvalidOperationException>(() => rig.Session.Start(Settings(), Sample(40, 0), true));
        Assert.False(File.Exists(rig.Store.Path));
        rig.Store.WriteActive(17, "manual-duty", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(-1));
        var other = rig.Store.Read();
        Assert.Throws<InvalidOperationException>(() => rig.Session.Start(Settings(), Sample(40), true));
        Assert.Equal(other, rig.Store.Read());
        Assert.Empty(rig.Duties);
        Assert.Equal(0, rig.Restores);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostLeaseOrServiceStopsWritingAndRetriesFailedHandback(bool removeLease)
    {
        using var rig = new Rig();
        Assert.True(rig.Session.Start(Settings(), Sample(55, 2600), true).Success);
        Assert.Equal(new[] { 52 }, rig.Duties);
        if (removeLease) rig.Store.Clear();
        rig.FailRestore = true;
        Assert.False(rig.Session.Tick(Sample(75), guardianRunning: removeLease)!.Success);
        Assert.False(rig.Session.Active);
        Assert.True(rig.Session.RecoveryPending);
        rig.FailRestore = false;
        Assert.True(rig.Session.Tick(Sample(75), true)!.Success);
        Assert.False(rig.Session.RecoveryPending);
        Assert.Null(rig.Session.Tick(Sample(75), true));
        Assert.Null(rig.Store.Read());
        Assert.Equal(2, rig.Restores);
        Assert.Single(rig.Duties);
    }

    private sealed class Rig : IFanControlTarget, IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        private readonly FanCurveLeaseGate _gate = new();
        public readonly GuardianLeaseStore Store;
        public readonly FanStepSession Session;
        public readonly List<int> Duties = [];
        public int Restores;
        public bool FailRestore;
        public Rig()
        {
            Store = new(Path.Combine(_directory.FullName, "lease.json"));
            Session = new(this, Calibration, Store, _gate, Environment.ProcessId, DateTimeOffset.UtcNow);
        }
        public void SetCurveDuty(int dutyPercent)
        {
            Assert.True(_gate.MayWrite);
            Duties.Add(dutyPercent);
        }
        public void RestoreAutomatic()
        {
            Restores++;
            if (FailRestore) throw new IOException("Firmware unavailable");
            _gate.Close();
            Store.ClearOwned(Environment.ProcessId);
        }
        public void Dispose() => _directory.Delete(true);
    }
}
