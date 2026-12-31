using MiniProToolkit.Core;

namespace MiniProToolkit.Hardware;

/// <summary>Optional, read-only counters. A slow Windows provider never holds the EC or UI gate.</summary>
public sealed class CpuMonitor : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private CpuMonitorSample? _latest;
    private int _disposed;

    public CpuMonitor() => _worker = Task.Run(ReadLoopAsync);
    public CpuMonitorSample? Latest => Volatile.Read(ref _latest);

    private async Task ReadLoopAsync()
    {
        var token = _stop.Token;
        using var counters = new CpuPowerCounters();
        using var frequency = new CpuFrequencyReader();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var started = DateTimeOffset.UtcNow;
                var reading = new CpuMonitorSample(started, counters.ReadUsage(), counters.ReadPackageWatts(),
                    frequency.Read().CurrentMhz);
                Volatile.Write(ref _latest, reading);
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        // A native counter read can still be in flight. Its worker owns the handles and
        // disposes them after returning; fan restoration never waits for optional telemetry.
        _ = _worker.ContinueWith(finished =>
        {
            _ = finished.Exception;
            _stop.Dispose();
        }, TaskScheduler.Default);
    }
}
