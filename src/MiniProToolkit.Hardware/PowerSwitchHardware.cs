using System.Diagnostics;
using System.Management;
using MiniProToolkit.Core;

namespace MiniProToolkit.Hardware;

public sealed class PowerSwitchHardware : IDisposable, IFanControlTarget
{
    public const int MinimumCurveDuty = 40;

    private const string NamespacePath = @"root\WMI";
    private const string InstanceName = @"ACPI\PNP0C14\IP3POWERSWITCH_0";
    private readonly object _sync = new();
    private ManagementObject? _instance;
    private FanControlMode _fanControlMode = FanControlMode.Unknown;
    private int? _targetDuty;
    private bool _restoreRequired;
    private bool _disposed;

    public bool RecoveryRequired
    {
        get { lock (_sync) return _restoreRequired; }
    }

    public HardwareSnapshot ReadSnapshot() => ReadSnapshot(includeSystemMetrics: false);

    public HardwareSnapshot ReadSnapshot(bool includeSystemMetrics)
    {
        _ = includeSystemMetrics;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sampledAt = DateTimeOffset.Now;
            try
            {
                var temperature = ReadTemperatureC();
                using var fanResult = Invoke("GetFanControl", new Dictionary<string, object>
                {
                    ["FanNumber"] = (byte)1
                });
                var packed = Convert.ToUInt32(fanResult["FanDuty"]
                    ?? throw new InvalidOperationException("Fan RPM is unavailable."));
                var fan1Rpm = (int)(packed & 0xFFFF);
                var fan2Rpm = (int)(packed >> 16);
                using var modeResult = Invoke("GetPowerMode");
                var modeValue = Convert.ToByte(modeResult["CurrentPowerMode"] ?? 255);
                return new HardwareSnapshot(
                    sampledAt,
                    temperature,
                    fan1Rpm,
                    fan2Rpm,
                    ToPowerMode(modeValue),
                    null,
                    null,
                    _fanControlMode,
                    _targetDuty,
                    null);
            }
            catch (Exception ex)
            {
                _instance?.Dispose();
                _instance = null;
                return HardwareSnapshot.ErrorSnapshot(ex.GetBaseException().Message) with
                {
                    FanControlMode = _fanControlMode,
                    TargetDuty = _targetDuty
                };
            }
        }
    }

    public void SetPowerMode(PowerMode mode)
    {
        if (mode is not (PowerMode.Balance or PowerMode.Performance or PowerMode.Silence))
            throw new ArgumentOutOfRangeException(nameof(mode));

        lock (_sync)
        {
            var clock = Stopwatch.StartNew();
            long? setterStatus = null;
            // Keep _sync through the write, reads and waits. Native calls cannot be
            // cancelled; the verifier checks their elapsed time after they return.
            PowerModeWriteVerification.Verify(
                mode,
                write: () =>
                {
                    using var setResult = Invoke("SetPowerMode", new Dictionary<string, object>
                    {
                        ["PowerMode"] = (byte)mode
                    });
                    setterStatus = ReadSetterStatus(setResult);
                },
                read: () =>
                {
                    using var verifyResult = Invoke("GetPowerMode");
                    return PowerModeWriteVerification.DecodeCurrentPowerMode(verifyResult["CurrentPowerMode"]);
                },
                elapsed: () => clock.Elapsed,
                wait: Thread.Sleep,
                getSetterStatus: () => setterStatus);
        }

        // ResultStatus is optional metadata, not an interpreted success/failure code.
        // Do not retain provider objects or invent a ReturnValue not supplied by WMI.
        static long? ReadSetterStatus(ManagementBaseObject result)
        {
            try
            {
                return result.Properties["ResultStatus"]?.Value switch
                {
                    byte value => value,
                    sbyte value => value,
                    short value => value,
                    ushort value => value,
                    int value => value,
                    uint value => value,
                    long value => value,
                    ulong value when value <= long.MaxValue => (long)value,
                    _ => null
                };
            }
            catch (Exception)
            {
                // Missing/unreadable optional status must not mask verification.
                return null;
            }
        }
    }

    public void SetCurveDuty(int dutyPercent)
    {
        if (dutyPercent is < MinimumCurveDuty or > 100)
            throw new ArgumentOutOfRangeException(nameof(dutyPercent),
                $"Curve duty must be between {MinimumCurveDuty} and 100 percent.");

        SetDutyCore(dutyPercent, FanControlMode.Curve);
    }

    public void SetLowDuty(int duty, HardwareSnapshot sample)
    {
        lock (_sync)
        {
            // Recheck freshness after waiting for both the lease and the WMI lock.
            FanStopPolicy.ValidateLowWrite(duty, sample, DateTimeOffset.UtcNow);
            SetDutyCore(duty, FanControlMode.ManualDuty);
        }
    }

    private void SetDutyCore(int duty, FanControlMode mode)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _restoreRequired = true;
            using var result = Invoke("SetFanControl", new Dictionary<string, object>
            {
                ["FanNumber"] = (byte)1,
                ["FanDuty"] = (byte)duty
            });
            _fanControlMode = mode;
            _targetDuty = duty;
        }
    }

    public void RestoreAutomatic()
    {
        lock (_sync)
        {
            using var result = Invoke("SetFanControl", new Dictionary<string, object>
            {
                ["FanNumber"] = (byte)1,
                ["FanDuty"] = (byte)101
            });
            // The firmware reports RPM, not its control mode; this is a request state.
            using var verifyRead = Invoke("GetFanControl", new Dictionary<string, object>
            {
                ["FanNumber"] = (byte)1
            });
            _ = Convert.ToUInt32(verifyRead["FanDuty"]
                ?? throw new InvalidOperationException("Fan RPM is unavailable after automatic request."));
            _fanControlMode = FanControlMode.FirmwareAutomatic;
            _targetDuty = null;
            _restoreRequired = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            try
            {
                if (_restoreRequired)
                    RestoreAutomatic();
            }
            catch
            {
                // Shutdown must still release WMI resources.
            }
            finally
            {
                _instance?.Dispose();
                _instance = null;
                _disposed = true;
            }
        }
    }

    private int ReadTemperatureC()
    {
        using var result = Invoke("GetHwTemp", new Dictionary<string, object>
        {
            ["HwTempType"] = (byte)1
        });
        var raw = Convert.ToUInt32(result["Temp"] ?? uint.MaxValue);
        if (raw is 0x7FFFFFFF or uint.MaxValue || (raw & 0xFF) is 0 or > 125)
            throw new InvalidOperationException("EC temperature is unavailable.");
        return (int)(raw & 0xFF);
    }

    private ManagementBaseObject Invoke(string method, IDictionary<string, object>? arguments = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _instance ??= new ManagementObject(
            NamespacePath,
            $"PowerSwitchInterface.InstanceName='{InstanceName}'",
            null);
        using var parameters = arguments is null
            ? null
            : CreateParameters(method, arguments);
        return _instance.InvokeMethod(method, parameters, null)
            ?? throw new InvalidOperationException($"WMI method {method} returned no result.");
    }

    private ManagementBaseObject CreateParameters(string method, IDictionary<string, object> arguments)
    {
        var parameters = _instance!.GetMethodParameters(method);
        foreach (var argument in arguments)
        {
            if (parameters.Properties[argument.Key] is null)
                throw new InvalidOperationException($"WMI method {method} has no parameter {argument.Key}.");
            parameters[argument.Key] = argument.Value;
        }
        return parameters;
    }

    private static PowerMode ToPowerMode(byte value) => value switch
    {
        0 => PowerMode.Balance,
        1 => PowerMode.Performance,
        2 => PowerMode.Silence,
        _ => PowerMode.Unknown
    };
}
