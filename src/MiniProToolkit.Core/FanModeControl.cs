namespace MiniProToolkit.Core;

public sealed record FanModeReadout(HardwareSnapshot Sample, bool Guardian, bool Active, bool Recovery,
    FanCurveApplyResult? Result, FanModeSteps? Profile, string? ActionError = null)
{
    public int? AppliedDuty { get; init; }
    public int? FixedTargetRpm { get; init; }
    public bool SpinningUp { get; init; }
    public bool ReturningToMode { get; init; }
    public bool ResumesSteps { get; init; }
    public bool EmergencyLatched { get; init; }
}

/// <summary>Shared UI/CLI actions. The caller serializes these with sampling and shutdown.</summary>
public sealed class FanModeControl(FanStepSession session, FanModeStepStore profiles,
    Func<HardwareSnapshot> read, Action<PowerMode> setMode, Func<bool> guardianRunning)
{
    // Startup, periodic reads and waking from sleep never acquire a lease.
    public FanModeReadout Sample() => Sample(null);

    /// <summary>Explicit opt-in startup auto-apply for the current firmware mode. Never switches modes.</summary>
    public FanModeReadout TryApplyCurrentModeOnStartup()
    {
        HardwareSnapshot sample;
        bool guardian;
        try { sample = read(); guardian = guardianRunning(); }
        catch (Exception ex)
        {
            var error = ex.GetBaseException().Message;
            return State(HardwareSnapshot.ErrorSnapshot(error), false, error: error);
        }
        if (session.Active || session.RecoveryPending || session.EmergencyLatched)
            return State(sample, guardian, session.Tick(sample, guardian));
        var profile = profiles.For(sample.PowerMode);
        if (sample.Error is not null || profile is null || !profile.ApplyOnSelection)
            return State(sample, guardian, error: profile?.Warning);
        if (!guardian)
            return State(sample, guardian, error: "启动自动恢复未启用：Guardian 服务未运行。");
        if (sample.FanFault is not null || sample.CpuTemperatureC is not (> 0 and < 90) || sample.Fan1Rpm is not (> 0 and <= 20000))
            return State(sample, guardian, error: "启动自动恢复未启用：当前温度或转速读数暂不满足启用条件。");

        var next = Start(profile.Settings, sample, guardian);
        return next.ActionError is null ? next : next with
        {
            ActionError = $"启动自动恢复未启用：{next.ActionError}"
        };
    }

    public FanModeReadout Sample(int? requestedFixedRpm)
    {
        HardwareSnapshot sample;
        bool guardian;
        try { sample = read(); guardian = guardianRunning(); }
        catch (Exception ex) when (session.Active || session.RecoveryPending)
        {
            sample = HardwareSnapshot.ErrorSnapshot(ex.GetBaseException().Message);
            return State(sample, false, session.Tick(sample, false));
        }
        var result = session.Tick(sample, guardian, requestedFixedRpm);
        return State(sample, guardian, result, session.FixedRequestNotice);
    }

    public FanModeReadout EnableFixed(PowerMode expectedMode, int targetRpm)
    {
        var sample = read();
        bool guardian = guardianRunning();
        if (sample.PowerMode != expectedMode || profiles.For(expectedMode) is null)
            return State(sample, guardian, session.Tick(sample, guardian), "整机模式已变化，请重新开启固定转速。");
        try
        {
            var result = session.StartFixed(targetRpm, sample, guardian);
            return State(sample, guardian, result, session.FixedTargetRpm.HasValue ? null : result.Error ?? result.Decision.Reason);
        }
        catch (InvalidOperationException ex)
        {
            // A rejected click at high temperature must still let the current curve engage full duty.
            return State(sample, guardian, session.Tick(sample, guardian), ex.Message);
        }
    }

    public FanModeReadout DisableFixed()
    {
        HardwareSnapshot sample;
        bool guardian;
        try { sample = read(); guardian = guardianRunning(); }
        catch
        {
            if (session.FixedTargetRpm.HasValue) session.Restore();
            throw;
        }
        FanCurveApplyResult? result;
        try { result = session.EndFixed(sample, guardian); }
        catch (Exception ex) { return State(sample, guardian, error: ex.GetBaseException().Message); }
        string? error = result?.Decision.Action == FanCurveAction.RestoreAutomatic ? result.Error ?? result.Decision.Reason : null;
        return State(sample, guardian, result, error);
    }

    public FanModeReadout Select(PowerMode mode)
    {
        var profile = profiles.For(mode) ?? throw new ArgumentException("未知整机模式。", nameof(mode));
        if (session.EmergencyLatched && mode != session.ActiveMode)
        {
            var before = read();
            bool running = guardianRunning();
            var result = session.Tick(before, running);
            return State(before, running, result, "已触发 90 °C 紧急满速锁存，请先点击「立即交回主机」再切换整机模式。");
        }
        if (session.ActiveMode == mode)
        {
            var before = read();
            if (before.Error is not null || before.PowerMode == mode || before.PowerMode == PowerMode.Unknown)
            {
                bool running = guardianRunning();
                var result = session.Tick(before, running);
                // Re-selecting the active mode preserves hysteresis and emergency control.
                // A pass that loses its lease returns its failure without reacquiring it.
                return State(before, running, result, session.Active ? null : result?.Error ?? result?.Decision.Reason);
            }
        }

        bool leavingStandstill = session.FixedTargetRpm == 0 || session.SpinningUp;
        session.Restore();
        setMode(mode);
        var sample = read();
        bool guardian = guardianRunning();
        if (sample.Error is not null || sample.PowerMode != mode)
            return State(sample, guardian, error: "未能确认所选整机模式，未启用自定义档位。");
        if (leavingStandstill)
        {
            try
            {
                var result = session.RestartForMode(profile.ApplyOnSelection ? profile.Settings : null, sample, guardian);
                return State(sample, guardian, result, session.SpinningUp ? profile.Warning : result.Error ?? result.Decision.Reason);
            }
            catch (Exception ex) { return State(sample, guardian, error: ex.GetBaseException().Message); }
        }
        if (!profile.ApplyOnSelection)
            return State(sample, guardian, error: profile.Warning);

        var next = Start(profile.Settings, sample, guardian);
        return next.ActionError is null ? next : next with
        {
            ActionError = $"整机模式已切换，保存的档位未启用：{next.ActionError}"
        };
    }

    public FanModeReadout SaveAndEnable(PowerMode editorMode, FanCurveSettings settings, bool applyOnSelection = true)
    {
        var sample = read();
        bool guardian = guardianRunning();
        if (session.FixedTargetRpm.HasValue)
            return State(sample, guardian, session.Tick(sample, guardian), "请先关闭固定转速，再保存温度档位。");
        if (profiles.For(editorMode) is null || sample.Error is not null || sample.PowerMode != editorMode)
            return State(sample, guardian, session.Tick(sample, guardian), "整机模式已变化或读数无效，本次编辑未保存。");

        var validated = profiles.ValidateSteps(settings);
        var next = Start(validated, sample, guardian);
        if (next.ActionError is not null) return next;
        try { profiles.Save(editorMode, validated, applyOnSelection); }
        catch
        {
            session.Restore();
            throw;
        }
        return next with { Profile = profiles.For(editorMode) };
    }

    public FanModeReadout HandBack()
    {
        // At standstill use the existing bounded spin-up with firmware as its only destination.
        // If feedback or Guardian is unavailable the session's recovery path requests EC control.
        if (session.FixedTargetRpm == 0 || session.SpinningUp)
        {
            var before = ReadForHandback();
            var result = session.EndFixed(before.Sample, before.Guardian, returnToHost: true);
            return State(before.Sample, before.Guardian, result, result?.Error);
        }
        try { session.Restore(explicitlyRequested: true); }
        catch (Exception ex)
        {
            var failed = ReadForHandback();
            return State(failed.Sample, failed.Guardian, error: ex.GetBaseException().Message);
        }
        var after = ReadForHandback();
        return State(after.Sample, after.Guardian);
    }

    private (HardwareSnapshot Sample, bool Guardian) ReadForHandback()
    {
        try { return (read(), guardianRunning()); }
        catch (Exception ex) { return (HardwareSnapshot.ErrorSnapshot(ex.GetBaseException().Message), false); }
    }

    public FanModeReadout RestoreAutomatic()
    {
        // Returning the fan takes priority over reading a mode or writing user preferences.
        session.Restore(explicitlyRequested: true);
        var (sample, guardian) = ReadForHandback();
        if (sample.Error is not null || profiles.For(sample.PowerMode) is not { } profile)
            return State(sample, guardian, error: "已请求主机自动调速。当前模式未知，保存的偏好未更改。");
        if (profile.ApplyOnSelection)
        {
            try { profiles.Save(sample.PowerMode, profile.Settings, applyOnSelection: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return State(sample, guardian, error: $"已请求主机自动调速，但未能保存此模式的偏好：{ex.Message}");
            }
        }
        return State(sample, guardian);
    }

    private FanModeReadout Start(FanCurveSettings settings, HardwareSnapshot sample, bool guardian)
    {
        try
        {
            var result = session.Start(settings, sample, guardian);
            string? error = result.Success && session.Active ? null : result.Error ?? result.Decision.Reason;
            return State(sample, guardian, result, error);
        }
        catch (Exception ex) { return State(sample, guardian, error: ex.Message); }
    }

    private FanModeReadout State(HardwareSnapshot sample, bool guardian,
        FanCurveApplyResult? result = null, string? error = null) =>
        new(sample, guardian, session.Active, session.RecoveryPending, result, profiles.For(sample.PowerMode), error)
        { AppliedDuty = session.CurrentDuty, FixedTargetRpm = session.FixedTargetRpm,
          SpinningUp = session.SpinningUp, ReturningToMode = session.ReturningToMode, ResumesSteps = session.ResumesSteps,
          EmergencyLatched = session.EmergencyLatched };
}
