namespace MiniProToolkit.Core;

public interface IFanLowDutyTarget
{
    void SetLowDuty(int duty, HardwareSnapshot sample);
}

public static class FanStopPolicy
{
    public const int RegularMinimumDuty = 40;
    public const int CoolEntryC = 55;
    public const int RestartTemperatureC = 60;
    public static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(5);
    public static readonly string CoolEntryMessage = $"CPU 低于 {CoolEntryC} °C 时可切入低速或停转。";

    public static bool HasFreshFeedback(HardwareSnapshot s, DateTimeOffset now)
    {
        var age = now - s.Timestamp;
        return s is { Error: null, FanFault: null, CpuTemperatureC: > 0 and <= 125, Fan1Rpm: >= 0 and <= 10000 }
            && s.RpmFeedbackState != FanRpmFeedbackState.Fault
            && age >= TimeSpan.FromSeconds(-1) && age <= TimeSpan.FromSeconds(2);
    }

    public static void ValidateLowWrite(int duty, HardwareSnapshot sample, DateTimeOffset now)
    {
        if (duty is < 0 or >= RegularMinimumDuty) throw new ArgumentOutOfRangeException(nameof(duty));
        if (!HasFreshFeedback(sample, now)) throw new InvalidOperationException("低速调节需要有效的温度和转速读数。");
        int limit = duty == 0 ? CoolEntryC : RestartTemperatureC;
        if (sample.CpuTemperatureC >= limit) throw new InvalidOperationException($"低速写入需要 CPU 温度低于 {limit} °C。");
    }

    // Below the first positive calibration point, interpolate from the stop endpoint. This is
    // only feed-forward: measured feedback, not the estimate, determines subsequent corrections.
    internal static FanRpmTargetResult ResolvePositive(FanCalibration calibration, int rpm)
    {
        if (rpm <= 0) throw new ArgumentOutOfRangeException(nameof(rpm));
        var first = calibration.Points.First(p => p.DutyPercent > 0);
        int anchorDuty = Math.Min(RegularMinimumDuty, first.DutyPercent);
        int anchorRpm = calibration.RpmForDuty(anchorDuty);
        int duty = rpm < anchorRpm ? (int)Math.Round((double)rpm * anchorDuty / anchorRpm) : calibration.DutyForRpm(rpm);
        return new(rpm, rpm, Math.Clamp(duty, 1, RegularMinimumDuty), false);
    }
}
