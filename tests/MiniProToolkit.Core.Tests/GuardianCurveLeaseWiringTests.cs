using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

/// <summary>
/// Guards for the curve and low-duty write paths against a lease that expired or was cleared by
/// Guardian while a pass was still running, plus source-level wiring guards on the real
/// <c>FanWindow.xaml.cs</c> and <c>GuardianLeasedFanTarget.cs</c> files.
/// </summary>
public sealed class GuardianCurveLeaseWiringTests
{
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromSeconds(8);

    [Fact]
    public void OpenGateWithAClearedLeaseWritesNothingAndRecreatesNothing()
    {
        var (directory, path) = CreateLeaseDirectory();
        var store = new GuardianLeaseStore(path);
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var now = DateTimeOffset.UtcNow;
        try
        {
            store.WriteActive(1234, "fan-curve", now.AddSeconds(-1), start);
            var taken = store.Read();
            Assert.NotNull(taken);
            Assert.True(store.ClearOwned(taken!));

            var gate = new FanCurveLeaseGate();
            gate.SetPass(true);
            var hardwareWrites = 0;
            var ran = gate.TryWrite(() =>
            {
                if (!store.TryRenewOwnedFresh(1234, start, "fan-curve", () => now, LeaseTimeout))
                    return;
                hardwareWrites++;
            });

            Assert.True(ran);
            Assert.Equal(0, hardwareWrites);
            Assert.Null(store.Read());
            Assert.False(File.Exists(path));
        }
        finally
        {
            store.Clear();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void OpenGateWithAStaleLeaseWritesNothing()
    {
        var (directory, path) = CreateLeaseDirectory();
        var store = new GuardianLeaseStore(path);
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var now = DateTimeOffset.UtcNow;
        try
        {
            store.WriteActive(1234, "fan-curve", now.AddSeconds(-4), start);
            var late = now.AddSeconds(10);

            var gate = new FanCurveLeaseGate();
            gate.SetPass(true);
            var hardwareWrites = 0;
            gate.TryWrite(() =>
            {
                if (!store.TryRenewOwnedFresh(1234, start, "fan-curve", () => late, LeaseTimeout))
                    return;
                hardwareWrites++;
            });

            Assert.Equal(0, hardwareWrites);
            Assert.Equal(now.AddSeconds(-4), store.Read()?.HeartbeatUtc);
        }
        finally
        {
            store.Clear();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CurveTargetRenewsTheLeaseImmediatelyBeforeTheHardwareWrite()
    {
        var source = ReadAppSource("GuardianLeasedFanTarget.cs");
        var writeDuty = SourceBetween(source, "private void WriteDuty(int dutyPercent,", "public void RestoreAutomatic");

        var renew = writeDuty.IndexOf("TryRenewOwnedFresh", StringComparison.Ordinal);
        var hardwareWrite = writeDuty.IndexOf("_hardware.SetCurveDuty", StringComparison.Ordinal);
        Assert.True(renew >= 0, "the curve target must renew the lease atomically before writing");
        Assert.True(hardwareWrite > renew, "the lease renewal must precede the hardware setter");
        Assert.True(writeDuty.IndexOf("_hardware.SetLowDuty", StringComparison.Ordinal) > renew,
            "the same pre-write renewal must precede a low-duty or stop write");
        Assert.Contains("() => DateTimeOffset.UtcNow", writeDuty, StringComparison.Ordinal);
        Assert.Contains("GuardianCurveWriteLeasePolicy.ControlLeaseTimeout", writeDuty, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteActive", source, StringComparison.Ordinal);
    }

    [Fact]
    public void CurveTargetKeepsThePassGateInFrontOfWritesAndClearsOwnedRecord()
    {
        var source = ReadAppSource("GuardianLeasedFanTarget.cs");
        var setCurveDuty = SourceBetween(source, "public void SetCurveDuty(int dutyPercent)", "private void WriteDuty");
        Assert.Contains("_leaseGate.TryWrite(() => WriteDuty(dutyPercent))", setCurveDuty, StringComparison.Ordinal);
        Assert.Contains("_leaseGate.TryWrite(() => WriteDuty(duty, sample))", setCurveDuty, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteActive", setCurveDuty, StringComparison.Ordinal);
        Assert.Contains("throw new InvalidOperationException", setCurveDuty, StringComparison.Ordinal);

        var restore = source[source.IndexOf("public void RestoreAutomatic()", StringComparison.Ordinal)..];
        Assert.Contains("_leaseGate.Close()", restore, StringComparison.Ordinal);
        Assert.Contains("_leaseStore.ClearOwned(owned)", restore, StringComparison.Ordinal);
    }

    [Fact]
    public void FanWindowUsesTryAcquireOnlyAndNeverUnconditionallyPublishesLease()
    {
        var fanWindow = ReadAppSource("FanWindow.xaml.cs");
        Assert.DoesNotContain("WriteActive", fanWindow, StringComparison.Ordinal);
        Assert.Contains("new GuardianLeasedFanTarget(_hardware, _leases, writeGate)", fanWindow, StringComparison.Ordinal);
    }

    [Fact]
    public void FanWindowSubscribesAndUnsubscribesPowerModeEventsAndPairsShutdownUnregister()
    {
        var fanWindow = ReadAppSource("FanWindow.xaml.cs");
        Assert.Contains("SystemEvents.PowerModeChanged += OnPowerModeChanged;", fanWindow, StringComparison.Ordinal);
        Assert.Contains("SystemEvents.PowerModeChanged -= OnPowerModeChanged;", fanWindow, StringComparison.Ordinal);
        Assert.Contains("_stopWait.Unregister(waitDone)", fanWindow, StringComparison.Ordinal);
        Assert.Contains("waitDone.WaitOne(", fanWindow, StringComparison.Ordinal);
    }

    [Fact]
    public void FanWindowExitRestoresAndClearsOwnedLeaseAndCliRestoreIsHighPriority()
    {
        var fanWindow = ReadAppSource("FanWindow.xaml.cs");
        var exit = SourceBetween(fanWindow, "private async Task FinishExitAsync()", "async Task<ToolkitCommandIpcResponse>");
        Assert.Contains("_session?.Restore()", exit, StringComparison.Ordinal);
        Assert.Contains("leaving.ProcessStartUtc == GuardianProcessIdentity.CurrentStartUtc", exit, StringComparison.Ordinal);
        Assert.Contains("_leases.ClearOwned(leaving)", exit, StringComparison.Ordinal);

        var ipc = fanWindow[fanWindow.IndexOf("HandleAppCommandAsync", StringComparison.Ordinal)..];
        Assert.Contains("RestoreAutomatic(), handback: true", ipc, StringComparison.Ordinal);
    }

    [Fact]
    public void ShutdownSignalStillDirectlyTriggersRealExitRegardlessOfCloseToTray()
    {
        var fanWindow = ReadAppSource("FanWindow.xaml.cs");
        var stopSignal = SourceBetween(fanWindow, "Local\\MiniProToolkit.Shutdown", "StateChanged +=");
        Assert.Contains("FinishExitAsync()", stopSignal, StringComparison.Ordinal);
        Assert.DoesNotContain("HideToTray", stopSignal, StringComparison.Ordinal);
        Assert.Contains("if (_preferences.CloseToTray && !_quitRequested)", fanWindow, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedLeaseTimeoutStaysAtTheGuardianValue()
    {
        Assert.Equal(TimeSpan.FromSeconds(8), GuardianCurveWriteLeasePolicy.ControlLeaseTimeout);
    }

    private static string SourceBetween(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing source marker: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker {endMarker} after {startMarker}");
        return source[start..end];
    }

    private static string ReadAppSource(string fileName)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var project = Path.Combine(directory.FullName, "tests", "MiniProToolkit.Core.Tests", "MiniProToolkit.Core.Tests.csproj");
            var candidate = Path.Combine(directory.FullName, "src", "MiniProToolkit.App", fileName);
            if (File.Exists(project) && File.Exists(candidate))
                return File.ReadAllText(candidate);
        }
        throw new FileNotFoundException($"Could not locate the App source {fileName} above the test directory.");
    }

    private static (string Directory, string Path) CreateLeaseDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MiniProToolkitTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        return (directory, Path.Combine(directory, "lease.json"));
    }
}
