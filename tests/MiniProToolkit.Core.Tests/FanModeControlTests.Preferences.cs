using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed partial class FanModeControlTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CrossModeSaveWritesOnlyTheChosenProfileEvenWithoutSensors(bool recall)
    {
        using var rig = new Rig();
        rig.Save(PowerMode.Balance, Balanced);
        var before = (rig.ModeWrites, rig.Restores, rig.Duties.Count, rig.Leases.Read());
        rig.ThrowOnRead = true;
        rig.Guardian = false;
        rig.Profiles.SaveOnly(PowerMode.Silence, Quiet, recall);
        Assert.Equal(before, (rig.ModeWrites, rig.Restores, rig.Duties.Count, rig.Leases.Read()));
        Assert.Equal(PowerMode.Balance, rig.Mode);
        rig.ThrowOnRead = false;
        rig.Guardian = true;
        Assert.Equal(3350, rig.Control.Sample().Result!.Decision.TargetRpm);
        rig.Reopen();
        var selected = rig.Control.Select(PowerMode.Silence);
        Assert.Equal(recall, selected.Active);
        Assert.Equal(recall, selected.Profile!.ApplyOnSelection);
        Assert.Equal(Quiet.Points.ToArray(), selected.Profile.Settings.Points.ToArray());
        Assert.Equal(recall ? 2500 : (int?)null, selected.Result?.Decision.TargetRpm);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FixedReturnsToTheLiveCurveEvenWhenCurrentModeIsEdited(bool saveWhileFixed)
    {
        using var rig = new Rig();
        var sessionOnly = rig.Control.SaveAndEnable(rig.Mode, Balanced, applyOnSelection: false);
        Assert.True(sessionOnly.Active);
        Assert.False(sessionOnly.Profile!.ApplyOnSelection);
        if (!saveWhileFixed) rig.Profiles.SaveOnly(rig.Mode, Fast, true);
        Assert.Equal(3350, rig.Control.Sample().Result!.Decision.TargetRpm);
        Assert.True(rig.Control.EnableFixed(rig.Mode, 3200).ResumesSteps);
        if (saveWhileFixed) rig.Profiles.SaveOnly(rig.Mode, Fast, true);
        Assert.Equal(3350, rig.Control.DisableFixed().Result!.Decision.TargetRpm);
        rig.Control.Select(PowerMode.Performance);
        Assert.Equal(3850, rig.Control.Select(PowerMode.Balance).Result!.Decision.TargetRpm);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandbackEndsOnlyThisSessionEvenWithBrokenReadback(bool fixedSpeed)
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        var path = Path.Combine(rig.Directory.FullName, "fan-steps-balance.json");
        var saved = File.ReadAllBytes(path);
        if (fixedSpeed) rig.Control.EnableFixed(rig.Mode, 3250);
        int switches = rig.ModeWrites, writes = rig.Duties.Count;
        rig.ThrowOnRead = true;
        rig.Guardian = false;
        var returned = rig.Control.HandBack();
        Assert.Null(returned.ActionError);
        Assert.NotNull(returned.Sample.Error);
        Assert.False(returned.Active);
        Assert.Null(rig.Leases.Read());
        Assert.Equal(switches, rig.ModeWrites);
        rig.ThrowOnRead = false;
        rig.Guardian = true;
        Assert.False(rig.Control.Sample(4050).Active);
        Assert.Equal(writes, rig.Duties.Count);
        Assert.False(rig.Control.EnableFixed(rig.Mode, 3000).ResumesSteps);
        Assert.False(rig.Control.DisableFixed().Active);
        Assert.Equal(saved, File.ReadAllBytes(path));
        Assert.Equal(3350, rig.Control.Select(rig.Mode).Result!.Decision.TargetRpm);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("restarting")]
    [InlineData("no-guardian")]
    [InlineData("no-feedback")]
    public void HandbackFromZeroCompletesOnlyToFirmware(string state)
    {
        using var rig = new Rig();
        rig.Temperature = 42;
        rig.Save(rig.Mode, Balanced);
        rig.Control.EnableFixed(rig.Mode, 0);
        rig.Rpm = 0;
        if (state == "restarting") Assert.True(rig.Control.DisableFixed().SpinningUp);
        rig.Guardian = state != "no-guardian";
        rig.ThrowOnRead = state == "no-feedback";
        var returned = rig.Control.HandBack();
        Assert.Null(returned.ActionError);
        if (rig.Guardian && !rig.ThrowOnRead)
        {
            Assert.True(returned.ReturningToMode);
            Assert.False(returned.ResumesSteps);
            Assert.Equal(100, returned.AppliedDuty);
            rig.Rpm = 640;
            rig.Advance();
            Assert.False(rig.Control.Sample(0).Active);
        }
        else Assert.False(returned.Active);
        Assert.Null(rig.Leases.Read());
        Assert.True(rig.Profiles.For(rig.Mode)!.ApplyOnSelection);
        Assert.Equal(new[] { 0 }, rig.LowDuties);
    }

    [Fact]
    public void FailedHandbackRetriesWithoutApplyingStoredSteps()
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        rig.FailRestore = true;
        var failed = rig.Control.HandBack();
        Assert.NotNull(failed.ActionError);
        Assert.True(failed.Recovery);
        Assert.NotNull(rig.Leases.Read());
        int writes = rig.Duties.Count;
        rig.FailRestore = false;
        Assert.False(rig.Control.Sample(3500).Active);
        Assert.Equal(writes, rig.Duties.Count);
        Assert.Null(rig.Leases.Read());
        Assert.True(rig.Profiles.For(rig.Mode)!.ApplyOnSelection);
    }

    [Fact]
    public void FailedOrInvalidSaveOnlyLeavesLiveControlAndStoredValuesIntact()
    {
        using var rig = new Rig();
        rig.Save(rig.Mode, Balanced);
        var before = rig.Profiles.For(PowerMode.Silence);
        rig.Directory.CreateSubdirectory("fan-steps-silence.json");
        var failed = Record.Exception(() => rig.Profiles.SaveOnly(PowerMode.Silence, Quiet, true));
        Assert.True(failed is IOException or UnauthorizedAccessException);
        Assert.Same(before, rig.Profiles.For(PowerMode.Silence));
        Assert.Throws<InvalidDataException>(() => rig.Profiles.SaveOnly(rig.Mode, Fast with { UseTemperatureSteps = false }, false));
        Assert.True(rig.Profiles.For(rig.Mode)!.ApplyOnSelection);
        Assert.Equal(3350, rig.Control.Sample().Result!.Decision.TargetRpm);
        Assert.Empty(rig.Directory.GetFiles("*.tmp"));
    }
}
