namespace MiniProToolkit.Core;

/// <summary>In-memory snapshot record used by the 2-minute live trend view.</summary>
public sealed record HardwareTelemetryRecord(
    DateTimeOffset Timestamp,
    double? CpuTemperatureC,
    int? Fan1Rpm,
    int? Fan2Rpm,
    int? RequestedTargetRpm,
    int? TargetRpm,
    int? TargetDuty,
    int? RpmError,
    FanRpmFeedbackState RpmFeedbackState,
    string? FanFault,
    int? CpuUsagePercent,
    int? MemoryUsagePercent,
    double? CpuPackagePowerWatts,
    PowerMode PowerMode,
    FanControlMode FanControlMode,
    string? Error,
    string? Event)
{
    public int? CurveTargetRpm { get; init; }
    public int? CurveActualRpm { get; init; }
    public int? CurveRpmError { get; init; }
    public string? CurveTrackingState { get; init; }

    public static HardwareTelemetryRecord FromSnapshot(
        HardwareSnapshot snapshot,
        string? eventName = null,
        FanCurveDecision? curveDecision = null) => new(
            snapshot.Timestamp,
            snapshot.CpuTemperatureC,
            snapshot.Fan1Rpm,
            snapshot.Fan2Rpm,
            snapshot.RequestedTargetRpm,
            snapshot.TargetRpm,
            snapshot.TargetDuty,
            snapshot.RpmError,
            snapshot.RpmFeedbackState,
            snapshot.FanFault,
            snapshot.CpuUsagePercent,
            snapshot.MemoryUsagePercent,
            snapshot.CpuPackagePowerWatts,
            snapshot.PowerMode,
            snapshot.FanControlMode,
            snapshot.Error,
            eventName)
        {
            CurveTargetRpm = curveDecision?.TargetRpm,
            CurveActualRpm = curveDecision?.ActualRpm,
            CurveRpmError = curveDecision?.RpmError,
            CurveTrackingState = curveDecision is { TrackingState: not FanCurveRpmTrackingState.Disabled }
                ? curveDecision.TrackingState.ToString() : null
        };
}
