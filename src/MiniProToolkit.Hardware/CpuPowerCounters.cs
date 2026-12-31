using System.Diagnostics;

namespace MiniProToolkit.Hardware;

/// <summary>Windows CPU load and package power. Each sampling thread owns its own counters.</summary>
internal sealed class CpuPowerCounters : IDisposable
{
    private static readonly TimeSpan MissingInstanceBackoff = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ReadFailureBackoff = TimeSpan.FromSeconds(15);
    private PerformanceCounter? _usage;
    private PerformanceCounter? _power;
    private TimeSpan? _powerRetryAfter;

    public int? ReadUsage()
    {
        try
        {
            if (_usage is null)
            {
                _usage = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                _ = _usage.NextValue();
                return null; // A rate needs a second sample.
            }
            float value = _usage.NextValue();
            return float.IsFinite(value) ? Math.Clamp((int)Math.Round(value), 0, 100) : null;
        }
        catch
        {
            _usage?.Dispose();
            _usage = null;
            return null;
        }
    }

    public double? ReadPackageWatts()
    {
        var now = Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp());
        if (_powerRetryAfter is { } retryAfter && now < retryAfter) return null;
        try
        {
            if (_power is null)
            {
                var instances = new PerformanceCounterCategory("Energy Meter").GetInstanceNames();
                string? package = instances.FirstOrDefault(s => s.Contains("_PKG", StringComparison.OrdinalIgnoreCase))
                    ?? instances.FirstOrDefault(s => s.Contains("Package", StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(package))
                {
                    _powerRetryAfter = now + MissingInstanceBackoff;
                    return null;
                }
                _power = new PerformanceCounter("Energy Meter", "Power", package, readOnly: true);
            }
            float milliwatts = _power.NextValue();
            _powerRetryAfter = null;
            return float.IsFinite(milliwatts) && milliwatts is > 0 and <= 1_000_000
                ? Math.Round(milliwatts / 1000d, 1) : null;
        }
        catch
        {
            _power?.Dispose();
            _power = null;
            _powerRetryAfter = now + ReadFailureBackoff;
            return null;
        }
    }

    public void Dispose()
    {
        _usage?.Dispose();
        _power?.Dispose();
    }
}
