namespace MiniProToolkit.Core;

public enum PowerMode
{
    Balance = 0,
    Performance = 1,
    Silence = 2,
    Unknown = 255
}

public enum FanControlMode
{
    FirmwareAutomatic,
    ManualDuty,
    FixedRpm,
    Curve,
    Unknown
}

public enum FanRpmFeedbackState
{
    Disabled,
    WaitingForRpm,
    Stable,
    Adjusting,
    TargetUnreachable,
    Fault
}

public sealed record HardwareSnapshot(
    DateTimeOffset Timestamp,
    double? CpuTemperatureC,
    int? Fan1Rpm,
    int? Fan2Rpm,
    PowerMode PowerMode,
    int? CpuUsagePercent,
    int? MemoryUsagePercent,
    FanControlMode FanControlMode,
    int? TargetDuty,
    string? Error)
{
    // CPU package power reported by Windows Energy Meter, in watts (null when unavailable).
    public double? CpuPackagePowerWatts { get; init; }

    // Read-only CPU clock derived from Windows "% Processor Performance" counter (null means unknown).
    public double? CpuFrequencyMhz { get; init; }

    public int? RequestedTargetRpm { get; init; }
    public int? TargetRpm { get; init; }
    public int? RpmError { get; init; }
    public FanRpmFeedbackState RpmFeedbackState { get; init; } = FanRpmFeedbackState.Disabled;
    public string? FanFault { get; init; }

    public static HardwareSnapshot ErrorSnapshot(string error) => new(
        DateTimeOffset.Now,
        null,
        null,
        null,
        PowerMode.Unknown,
        null,
        null,
        FanControlMode.Unknown,
        null,
        error);
}
