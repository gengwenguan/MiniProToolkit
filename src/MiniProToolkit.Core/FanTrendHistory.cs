namespace MiniProToolkit.Core;

/// <summary>Timestamped optional Windows counters; merged only after the fan control pass.</summary>
public sealed record CpuMonitorSample(DateTimeOffset Timestamp, int? UsagePercent, double? PackageWatts, double? FrequencyMhz)
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(3);

    public HardwareSnapshot ForDisplay(HardwareSnapshot sample, DateTimeOffset now)
    {
        var age = now - Timestamp;
        bool fresh = age >= TimeSpan.Zero && age <= MaximumAge && (sample.Timestamp - Timestamp).Duration() <= MaximumAge;
        return sample with
        {
            CpuUsagePercent = fresh && UsagePercent is >= 0 and <= 100 ? UsagePercent : null,
            CpuPackagePowerWatts = fresh && PackageWatts is >= 0 and <= 1000 ? PackageWatts : null,
            CpuFrequencyMhz = fresh ? CpuFrequencyNormalizer.NormalizeMhz(FrequencyMhz) : null
        };
    }
}

public readonly record struct FanTrendPoint(double TimeFraction, double Value, bool StartsLine);

/// <summary>UI-thread-owned in-memory readings (up to configured retention). No disk logging and no hardware access.</summary>
public sealed class FanTrendHistory
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ShortWindow = Window;
    public static readonly TimeSpan LongWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaximumGap = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _retention;
    private readonly List<HardwareTelemetryRecord> _samples;

    public FanTrendHistory(TimeSpan? retention = null)
    {
        var chosen = retention ?? Window;
        if (chosen <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retention), "趋势窗口必须大于 0。");
        _retention = chosen;
        DisplayWindow = chosen > Window ? Window : chosen;
        _samples = new(Math.Min(601, (int)Math.Ceiling(chosen.TotalSeconds) + 1));
    }

    public TimeSpan DisplayWindow { get; private set; }
    public int Count => _samples.Count;

    public void SetDisplayWindow(TimeSpan window)
    {
        if (window <= TimeSpan.Zero || window > _retention)
            throw new ArgumentOutOfRangeException(nameof(window), "显示窗口须在 0 与保留时长之间。");
        DisplayWindow = window;
    }

    public void Add(FanModeReadout state)
    {
        var s = state.Sample;
        bool applied = s.Error is null && state.Active && !state.Recovery &&
            state.Result is { Success: true, Decision.Action: not FanCurveAction.RestoreAutomatic };
        // The EC returns actual RPM only. A stale snapshot of our previous command must
        // not create a target/duty line after a mode switch, fault, or firmware hand-back.
        var record = HardwareTelemetryRecord.FromSnapshot(s with
        {
            CpuTemperatureC = s.Error is null && s.CpuTemperatureC is > 0 and <= 125 ? s.CpuTemperatureC : null,
            Fan1Rpm = s.Error is null && s.Fan1Rpm is >= 0 and <= 20000 ? s.Fan1Rpm : null,
            TargetRpm = null,
            TargetDuty = applied ? state.AppliedDuty : null
        }, curveDecision: applied && state.Result!.Decision.Level != FanTemperatureLevel.Emergency ? state.Result.Decision : null);

        if (_samples.Count > 0 && s.Timestamp < _samples[^1].Timestamp)
            _samples.Clear(); // Wall clock moved back: start a new timeline.
        if (_samples.Count > 0 && s.Timestamp.ToUnixTimeSeconds() == _samples[^1].Timestamp.ToUnixTimeSeconds())
            _samples.RemoveAt(_samples.Count - 1); // Commands may also refresh the UI between ticks.
        int expired = 0;
        while (expired < _samples.Count && s.Timestamp - _samples[expired].Timestamp > _retention) expired++;
        if (expired > 0) _samples.RemoveRange(0, expired);
        _samples.Add(record);
    }

    public IEnumerable<FanTrendPoint> Points(HistoryChartSeries series)
    {
        if (_samples.Count == 0) yield break;
        var end = _samples[^1].Timestamp;
        var window = DisplayWindow;
        DateTimeOffset? last = null;
        foreach (var s in _samples)
        {
            if (end - s.Timestamp > window) continue;
            if (HistoryChartScale.Value(s, series) is not { } value)
            {
                last = null;
                continue;
            }
            double x = 1 - (end - s.Timestamp).TotalSeconds / window.TotalSeconds;
            yield return new(x, value, last is null || s.Timestamp - last.Value > MaximumGap);
            last = s.Timestamp;
        }
    }

    /// <summary>Snap both plots to the same recorded second. Empty time and sampling gaps stay empty.</summary>
    public (double TimeFraction, HardwareTelemetryRecord? Sample) Inspect(double timeFraction)
    {
        if (!double.IsFinite(timeFraction)) return (0, null);
        timeFraction = Math.Clamp(timeFraction, 0, 1);
        if (_samples.Count == 0) return (timeFraction, null);
        var end = _samples[^1].Timestamp;
        var window = DisplayWindow;
        var age = window * (1 - timeFraction);
        TimeSpan Distance(HardwareTelemetryRecord s) => (end - s.Timestamp - age).Duration();
        var closest = _samples.Where(s => end - s.Timestamp <= window).MinBy(Distance);
        if (closest is null || Distance(closest) > TimeSpan.FromSeconds(1))
            return (timeFraction, null);
        return (1 - (end - closest.Timestamp) / window, closest);
    }

    public static HistoryAxis Axis(HistoryChartSeries series, IEnumerable<FanTrendPoint> points)
    {
        var unit = HistoryChartScale.Unit(series);
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        foreach (var p in points) { low = Math.Min(low, p.Value); high = Math.Max(high, p.Value); }
        var outer = HistoryChartScale.Axis(unit, [high]);
        if (!double.IsFinite(low)) return outer;
        var step = unit switch { HistoryChartUnit.Rpm => 250d, HistoryChartUnit.Percent => 10d, _ => 5d };
        return outer with
        {
            Minimum = Math.Clamp((Math.Floor(low / step) - 1) * step, 0, outer.Maximum - step),
            Maximum = Math.Clamp((Math.Ceiling(high / step) + 1) * step, step, outer.Maximum)
        };
    }
}
