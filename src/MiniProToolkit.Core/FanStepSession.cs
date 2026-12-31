namespace MiniProToolkit.Core;

/// <summary>One serialized, leased owner for temperature steps, fixed RPM or intentional standstill.</summary>
public sealed class FanStepSession(IFanControlTarget target, FanCalibration calibration,
    GuardianLeaseStore leases, FanCurveLeaseGate writeGate, int processId, DateTimeOffset processStart,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly int _regularMinimumRpm = calibration.RpmForDuty(FanStopPolicy.RegularMinimumDuty);
    private FanCurveController? _controller;
    private FixedRpmControlSession? _fixed;
    private StopState? _stop;
    // The actual underlying policy for this session, independent of edits to the saved profile.
    private FanCurveSettings? _modeSteps;
    private HardwareSnapshot? _passSample;
    private PowerMode _mode = PowerMode.Unknown;
    private bool _retryRestore;

    private sealed class StopState(int rpm)
    {
        public int SelectedRpm = rpm;
        public bool ReturnToMode;
        public long? RestartTime;
        public DateTimeOffset RestartWriteAt;
    }

    private bool FixedRunning => _fixed is { IsActive: true } or { IsEmergencyFullSpeed: true };
    public int? FixedTargetRpm => _stop?.SelectedRpm ?? (FixedRunning ? _fixed!.TargetRpm : null);
    public bool SpinningUp => _stop?.RestartTime is not null;
    public bool ReturningToMode => _stop?.ReturnToMode == true;
    public bool ResumesSteps => FixedTargetRpm.HasValue && _modeSteps is not null;
    public string? FixedRequestNotice { get; private set; }
    public bool Active => _stop is not null || FixedRunning || _controller?.IsEnabled == true;
    public int? CurrentDuty => _stop is not null ? (SpinningUp ? 100 : 0) :
        FixedRunning ? _fixed!.CurrentDuty : _controller?.IsEnabled == true ? _controller.CurrentDuty : null;
    public PowerMode ActiveMode => Active ? _mode : PowerMode.Unknown;
    public bool RecoveryPending => _retryRestore || (!Active && (_controller?.RecoveryRequired == true || _fixed?.RecoveryRequired == true));
    public bool EmergencyLatched => _fixed?.IsEmergencyFullSpeed == true || _controller?.EmergencyLatched == true;

    public FanCurveApplyResult Start(FanCurveSettings settings, HardwareSnapshot sample, bool guardianRunning)
    {
        ValidateStart(sample, guardianRunning, settings.EmergencyTemperatureC);
        var next = new FanCurveController(target, settings, calibration);
        Restore();
        Acquire(sample.PowerMode);
        _fixed = null;
        _controller = next;
        _modeSteps = settings;
        _controller.Enable();
        return Tick(sample, guardianRunning)!;
    }

    private void ValidateStart(HardwareSnapshot sample, bool guardianRunning, double emergencyTemperature, bool fixedSpeed = false)
    {
        if (!guardianRunning) throw new InvalidOperationException("风扇保护服务未运行，请先恢复服务。");
        if (RecoveryPending) throw new InvalidOperationException("风扇正在恢复自动控制，请稍后重试。");
        if (sample.PowerMode is not (PowerMode.Silence or PowerMode.Balance or PowerMode.Performance))
            throw new InvalidOperationException("无法确认当前整机模式。");
        if (!(fixedSpeed ? FanStopPolicy.HasFreshFeedback(sample, _clock.GetUtcNow()) : ValidCurveReading(sample)))
            throw new InvalidOperationException("温度或风扇转速读数无效，请等待读数恢复后再启用。");
        if (sample.CpuTemperatureC >= emergencyTemperature)
            throw new InvalidOperationException("已达到满速保护温度，请等主机降温后再启用温控。");
    }

    private bool ValidCurveReading(HardwareSnapshot sample)
    {
        var age = _clock.GetUtcNow() - sample.Timestamp;
        return sample is { Error: null, FanFault: null, CpuTemperatureC: > 0 and <= 125, Fan1Rpm: > 0 and <= 20000 }
            && age >= TimeSpan.FromSeconds(-1) && age <= TimeSpan.FromSeconds(5);
    }

    private void Acquire(PowerMode mode)
    {
        if (!leases.TryAcquireCurve(processId, processStart))
            throw new InvalidOperationException("上一次风扇控制尚未释放，请等待 Guardian 恢复自动控制。");
        _mode = mode;
    }

    public FanCurveApplyResult StartFixed(int rpm, HardwareSnapshot sample, bool guardianRunning)
    {
        ValidateStart(sample, guardianRunning, FixedRpmControlSession.EmergencyTemperatureC, fixedSpeed: true);
        if (FixedTargetRpm.HasValue) return Tick(sample, guardianRunning, rpm)!;
        if (LowRequestError(rpm, sample) is { } error) throw new InvalidOperationException(error);
        if (!Active)
        {
            Acquire(sample.PowerMode);
            _modeSteps = null;
        }
        return GuardedPass(sample, guardianRunning, true, () =>
        {
            if (!FanStopPolicy.HasFreshFeedback(sample, _clock.GetUtcNow()))
                return HandBack("固定转速需要有效的最新读数。");
            _controller = null;
            if (rpm == 0) return HoldZero(sample);
            if (sample.Fan1Rpm <= 100) return BeginSpinUp(rpm, returnToMode: false);
            return StartRunning(rpm, sample);
        });
    }

    private string? LowRequestError(int rpm, HardwareSnapshot sample)
    {
        if (rpm < 0) return "目标转速须大于或等于 0 RPM。";
        if (rpm >= _regularMinimumRpm) return null;
        if (target is not IFanLowDutyTarget) return "当前接口不支持低速和停转。";
        if (sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC && (FixedTargetRpm is not { } current ||
                current >= _regularMinimumRpm || (rpm == 0 && current != 0)))
            return FanStopPolicy.CoolEntryMessage;
        return null;
    }

    private void WriteFixedDuty(int duty)
    {
        if (duty >= FanStopPolicy.RegularMinimumDuty) target.SetCurveDuty(duty);
        else if (target is IFanLowDutyTarget low && _passSample is { } sample)
        {
            FanStopPolicy.ValidateLowWrite(duty, sample, _clock.GetUtcNow());
            low.SetLowDuty(duty, sample);
        }
        else throw new InvalidOperationException("低速写入缺少当前控制采样。");
    }

    private FanCurveApplyResult StartRunning(int rpm, HardwareSnapshot sample)
    {
        _stop = null;
        _fixed = new FixedRpmControlSession(calibration, WriteFixedDuty, target.RestoreAutomatic, _clock,
            fullRange: target is IFanLowDutyTarget);
        try { _fixed.Start(rpm); }
        catch (Exception) when (_fixed.Fault is not null)
        {
            return new(false, FanCurveDecision.Restore(_fixed.Fault), _fixed.Fault);
        }
        return FixedResult(sample, previousDuty: null);
    }

    private FanCurveApplyResult HoldZero(HardwareSnapshot sample)
    {
        _fixed = null;
        _stop = new(0);
        WriteFixedDuty(0);
        return new(true, FanCurveDecision.SetDuty(0, "已请求停转") with { TargetRpm = 0, ActualRpm = sample.Fan1Rpm });
    }

    private FanCurveApplyResult BeginSpinUp(int rpm, bool returnToMode)
    {
        _fixed = null;
        _stop = new(Math.Min(rpm, calibration.RpmForDuty(100))) { ReturnToMode = returnToMode };
        target.SetCurveDuty(100);
        _stop.RestartWriteAt = _clock.GetUtcNow(); // Only a sample acquired after this write can confirm spin-up.
        _stop.RestartTime = _clock.GetTimestamp();
        return new(true, FanCurveDecision.SetDuty(100, "正在复转"));
    }

    internal FanCurveApplyResult RestartForMode(FanCurveSettings? resume, HardwareSnapshot sample, bool guardianRunning)
    {
        // A mode change after standstill may still read 0 RPM. Verify rotation before
        // applying the new mode's controller, including when its preference is firmware.
        ValidateStart(sample, guardianRunning, double.PositiveInfinity, fixedSpeed: true);
        Acquire(sample.PowerMode);
        _modeSteps = resume;
        return GuardedPass(sample, guardianRunning, true, () => BeginSpinUp(0, returnToMode: true));
    }

    public FanCurveApplyResult? EndFixed(HardwareSnapshot sample, bool guardianRunning, bool returnToHost = false)
    {
        if (FixedTargetRpm is not { } rpm) return Tick(sample, guardianRunning);
        if (!returnToHost && _fixed?.IsEmergencyFullSpeed == true)
        {
            var check = Tick(sample, guardianRunning);
            if (_fixed?.IsEmergencyFullSpeed == true)
                throw new InvalidOperationException("已触发 90 °C 紧急满速锁存，请待温度回落后点击「立即交回主机」解除。");
            return check;
        }
        if (returnToHost) _modeSteps = null;
        if (_stop is not null || sample.Fan1Rpm is >= 0 and <= 100)
        {
            return GuardedPass(sample, guardianRunning, true, () =>
            {
                if (!FanStopPolicy.HasFreshFeedback(sample, _clock.GetUtcNow())) return HandBack("复转读数无效");
                if (!SpinningUp) return BeginSpinUp(rpm, returnToMode: true);
                _stop!.ReturnToMode = true;
                return AdvanceStop(sample, null);
            });
        }
        if (_modeSteps is null) { Restore(); return null; }
        return GuardedPass(sample, guardianRunning, true, () => ValidCurveReading(sample)
            ? ResumeMode(sample) : HandBack("读数无效，无法恢复温度档位。"));
    }

    private FanCurveApplyResult ResumeMode(HardwareSnapshot sample)
    {
        if (_modeSteps is not { } settings)
        {
            Restore(explicitlyRequested: true);
            return new(true, FanCurveDecision.NoChange("已请求主机自动调速"));
        }
        var next = new FanCurveController(target, settings, calibration);
        _fixed = null;
        _stop = null;
        _controller = next;
        next.Enable();
        return next.Apply(sample);
    }

    private FanCurveApplyResult AdvanceStop(HardwareSnapshot sample, int? requested)
    {
        var stop = _stop!;
        if (!FanStopPolicy.HasFreshFeedback(sample, _clock.GetUtcNow())) return HandBack("停转期间温度或转速反馈无效。");
        if ((sample.CpuTemperatureC >= FanStopPolicy.RestartTemperatureC && stop.SelectedRpm < _regularMinimumRpm) ||
            sample.CpuTemperatureC >= FixedRpmControlSession.EmergencyTemperatureC)
            stop.ReturnToMode = true;
        if (!stop.ReturnToMode && requested is { } rpm) stop.SelectedRpm = Math.Min(rpm, calibration.RpmForDuty(100));
        if (stop.RestartTime is not { } started)
        {
            if (stop.ReturnToMode || stop.SelectedRpm > 0) return BeginSpinUp(stop.SelectedRpm, stop.ReturnToMode);
            return new(true, FanCurveDecision.NoChange("保持停转请求") with { TargetRpm = 0, ActualRpm = sample.Fan1Rpm });
        }
        if (_clock.GetElapsedTime(started) >= FanStopPolicy.RestartTimeout)
            return HandBack("复转超时，请检查实际风扇转速。");
        if (sample.Timestamp <= stop.RestartWriteAt || sample.Fan1Rpm <= 100)
            return new(true, FanCurveDecision.NoChange("等待复转读数"));
        if (stop.ReturnToMode || (stop.SelectedRpm == 0 && sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC)) return ResumeMode(sample);
        return stop.SelectedRpm == 0 ? HoldZero(sample) : StartRunning(stop.SelectedRpm, sample);
    }

    public FanCurveApplyResult? Tick(HardwareSnapshot sample, bool guardianRunning, int? requestedFixedRpm = null)
    {
        FixedRequestNotice = null;
        if (!Active && !RecoveryPending) return null;
        return GuardedPass(sample, guardianRunning, Active, () =>
        {
            if (FixedTargetRpm is null) return _controller!.Apply(sample);
            var requested = requestedFixedRpm;
            if (requested is { } rpm && LowRequestError(rpm, sample) is { } reason)
            {
                FixedRequestNotice = reason;
                requested = null;
            }
            if (_stop is not null) return AdvanceStop(sample, requested);
            if (!_fixed!.IsEmergencyFullSpeed && sample.CpuTemperatureC < FixedRpmControlSession.EmergencyTemperatureC)
            {
                if (_fixed.TargetRpm < _regularMinimumRpm)
                {
                    if (!FanStopPolicy.HasFreshFeedback(sample, _clock.GetUtcNow())) return HandBack("低速调节期间读数无效。");
                    if (sample.CpuTemperatureC >= FanStopPolicy.RestartTemperatureC)
                        return BeginSpinUp(_fixed.TargetRpm.Value, returnToMode: true);
                }
                if (requested == 0) return HoldZero(sample);
            }
            int? previous = _fixed.CurrentDuty;
            _fixed.Tick(sample, guardianRunning, requestedRpm: requested);
            return FixedResult(sample, previous);
        });
    }

    private FanCurveApplyResult FixedResult(HardwareSnapshot sample, int? previousDuty)
    {
        var loop = _fixed!;
        if (!FixedRunning) return new(false, FanCurveDecision.Restore(loop.Fault ?? "固定转速已停止。"), loop.Fault);
        if (loop.CurrentDuty is not { } duty) return HandBack(loop.Fault ?? "未能确认满速保护写入。");
        bool hot = loop.IsEmergencyFullSpeed;
        var decision = duty == previousDuty ? FanCurveDecision.NoChange("保持当前驱动")
            : FanCurveDecision.SetDuty(duty, hot ? "高温保护" : "固定转速");
        return new(true, decision with { Level = hot ? FanTemperatureLevel.Emergency : FanTemperatureLevel.Normal,
            EmergencyLatched = hot, TargetRpm = hot ? null : loop.TargetRpm, ActualRpm = sample.Fan1Rpm,
            RpmError = hot ? null : loop.ErrorRpm });
    }

    private FanCurveApplyResult GuardedPass(HardwareSnapshot sample, bool guardianRunning, bool controlling,
        Func<FanCurveApplyResult> apply)
    {
        try
        {
            var valid = GuardianCurveWriteLeasePolicy.CanWrite(leases.Read(), processId, processStart,
                DateTimeOffset.UtcNow, GuardianCurveWriteLeasePolicy.ControlLeaseTimeout);
            var permission = FanCurveLeasePolicy.Evaluate(controlling, RecoveryPending, guardianRunning, valid);
            writeGate.SetPass(permission.MayApply);
            if (!permission.MayApply) return HandBack(permission.Reason);
            if (sample.Error is null && sample.PowerMode != _mode)
                return HandBack("整机模式已变化或无法确认，已交回主机控制。");
            _passSample = sample;
            var result = apply();
            if (!Active || !result.Success) return result;
            if (!leases.TryRenewOwnedFresh(processId, processStart, "fan-curve",
                    static () => DateTimeOffset.UtcNow, GuardianCurveWriteLeasePolicy.ControlLeaseTimeout))
                return HandBack(FanCurveLeasePolicy.LeaseInvalidReason);
            return result;
        }
        catch (Exception ex) { return HandBack(ex.GetBaseException().Message); }
        finally { _passSample = null; }
    }

    private FanCurveApplyResult HandBack(string reason)
    {
        var decision = FanCurveDecision.Restore(reason);
        try { Restore(explicitlyRequested: true); return new(true, decision); }
        catch (Exception ex) { return new(false, decision, ex.GetBaseException().Message); }
    }

    public void Restore(bool explicitlyRequested = false)
    {
        if (!Active && !RecoveryPending && !explicitlyRequested) return;
        writeGate.Close();
        _retryRestore = true;
        _stop = null;
        _modeSteps = null;
        if (_fixed is { } loop && (FixedRunning || loop.RecoveryRequired)) loop.RestoreAutomatic();
        else if (_controller is { } curve && (curve.IsEnabled || curve.RecoveryRequired)) curve.Disable();
        else target.RestoreAutomatic();
        _retryRestore = false;
        _fixed = null;
        _controller = null;
    }
}
