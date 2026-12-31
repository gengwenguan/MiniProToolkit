using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiniProToolkit.Core;
using MiniProToolkit.Hardware;
using Button = System.Windows.Controls.Button;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using Forms = System.Windows.Forms;

namespace MiniProToolkit.App;

public partial class FanWindow : Window, IAppCommandEndpoint
{
    private readonly FanCalibration _calibration;
    private readonly FanModeStepStore _profiles;
    private readonly AppPreferencesStore _preferencesStore = new();
    private AppPreferences _preferences = new();
    private readonly PowerSwitchHardware? _hardware;
    private readonly CpuMonitor? _cpuMonitor;
    private readonly GuardianLeaseStore? _leases;
    private readonly DateTimeOffset _demoStart = DateTimeOffset.UtcNow;
    private readonly FanStepSession? _session;
    private readonly FanModeControl? _modeControl;
    private readonly SemaphoreSlim _gate = new(1);
    // Slightly above 1 s so WPF timer jitter never fires a few ms before ControlInterval.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1050) };
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly ExitRequestGate _exit = new();
    private readonly Forms.NotifyIcon _tray;
    private readonly Forms.ToolStripMenuItem _trayModes = new("整机模式");
    private readonly Forms.ToolStripMenuItem _trayHandback = new("立即交回主机");
    private readonly Forms.ToolStripMenuItem _trayStartup = new("随 Windows 启动") { CheckOnClick = false };
    private readonly System.Drawing.Icon _trayIcon;
    private readonly int _minimumRpm, _midPresetRpm, _fullRpm;
    private readonly string _appVersion;
    private int? _gaugeRpm;
    private readonly EventWaitHandle _stopEvent;
    private readonly RegisteredWaitHandle _stopWait;
    private bool _powerEventsSubscribed;
    private int _resumeQueued;
    private StepRow[] _rows = [];
    private PowerMode _editorMode = PowerMode.Unknown;
    private Button? _editorOpener;
    private FanModeReadout? _latest;
    private bool _changing;
    private bool _handingBack;
    private bool _trayHintShown;
    private bool _syncingFixedSwitch;
    private bool _syncingFixedInput;
    private bool _syncingSettings;
    private bool _quitRequested;
    private bool _canClose;

    private enum NoticeSeverity { Success, Warning, Error }

    private sealed class StepRow(int index, FanCurvePoint point)
    {
        public string Temperature { get; set; } = point.TemperatureC.ToString("0", CultureInfo.InvariantCulture);
        public string Rpm { get; set; } = point.TargetRpm!.Value.ToString(CultureInfo.InvariantCulture);
        public string Name => index switch { 1 => "一档", 2 => "二档", _ => "三档" };
        public string TemperatureLabel => $"第 {index} 档升温阈值，摄氏度";
        public string SpeedLabel => $"第 {index} 档目标转速，RPM";
    }

    public FanWindow(bool demo)
    {
        InitializeComponent();
        MaxHeight = Math.Max(280, SystemParameters.WorkArea.Height - 24);
        Width = Math.Min(Width, Math.Max(MinWidth, SystemParameters.WorkArea.Width - 24));
        var infoVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
            ?? "0.3.0";
        _appVersion = $"v{infoVersion.Split('+')[0]}";
        VersionText.Text = VersionLabel.Text = _appVersion;
        _preferences = _preferencesStore.Load(out var prefWarning);
        TrendPanel.SetWindowMinutes(_preferences.TrendWindowMinutes);
        TrendPanel.WindowMinutesChanged += minutes =>
        {
            _preferences = _preferences with { TrendWindowMinutes = minutes };
            SavePreferences();
        };
        _calibration = new FanCalibrationStore().LoadOrDefault(out var warning);
        if (warning is not null)
            SetNotice("旧标定无法读取，当前使用内置转速范围。", NoticeSeverity.Warning);
        else if (prefWarning is not null)
            SetNotice(prefWarning, NoticeSeverity.Warning);
        _profiles = new FanModeStepStore(_calibration);
        var minDuty = PowerSwitchHardware.MinimumCurveDuty;
        string source = ReferenceEquals(_calibration, FanCalibration.Default) ? "内置标定估算" : "本机标定换算";
        _minimumRpm = _calibration.RpmForDuty(minDuty);
        _fullRpm = _calibration.RpmForDuty(100);
        _midPresetRpm = Math.Clamp((int)(Math.Round(_calibration.RpmForDuty(70) / 50.0) * 50), _minimumRpm, _fullRpm);
        FixedSlider.Maximum = _fullRpm;
        FixedMinimumLabel.Text = $"最低 {_minimumRpm}";
        FixedPresetStop.ToolTip = $"0 RPM 停转（CPU 低于 {FanStopPolicy.CoolEntryC} °C 可用）";
        FixedPresetLow.ToolTip = $"低速 {_minimumRpm} RPM";
        FixedPresetMid.ToolTip = $"中速 {_midPresetRpm} RPM";
        FixedPresetFull.ToolTip = $"满速 {_fullRpm} RPM";
        DraftMinimum.Text = _minimumRpm.ToString(CultureInfo.InvariantCulture);
        GaugeMaximum.Text = _fullRpm.ToString(CultureInfo.InvariantCulture);
        GaugeView.ToolTip = $"环形刻度：实际转速 / 标定满速 {_fullRpm} RPM";
        RangeHint.Text = $"{_minimumRpm}–{_fullRpm} RPM（{source}，驱动 {minDuty}–100%）。档位降温回差为 2 °C。固定转速可单独调至 0 RPM。";
        _noticeTimer.Tick += (_, _) => HideNotice();
        if (!demo)
        {
            _hardware = new PowerSwitchHardware();
            _cpuMonitor = new CpuMonitor();
            _leases = new GuardianLeaseStore();
            var writeGate = new FanCurveLeaseGate();
            _session = new FanStepSession(new GuardianLeasedFanTarget(_hardware, _leases, writeGate),
                _calibration, _leases, writeGate, Environment.ProcessId, GuardianProcessIdentity.CurrentStartUtc);
            _modeControl = new FanModeControl(_session, _profiles,
                () => _hardware.ReadSnapshot(includeSystemMetrics: false), _hardware.SetPowerMode, GuardianAvailability.IsRunning);
        }
        using (var stream = System.Windows.Application.GetResourceStream(new Uri("/MiniProToolkit;component/Assets/FanControl.ico", UriKind.Relative))!.Stream)
        using (var icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize))
            _trayIcon = (System.Drawing.Icon)icon.Clone();
        _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = Title };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add($"打开{Title}", null, (_, _) => ShowPanel());
        foreach (var mode in new[] { PowerMode.Silence, PowerMode.Balance, PowerMode.Performance })
        {
            var item = new Forms.ToolStripMenuItem(ModeName(mode)) { Tag = mode };
            item.Click += async (_, _) => await RunTrayActionAsync(SetModeAsync(mode));
            _trayModes.DropDownItems.Add(item);
        }
        menu.Items.Add(_trayModes);
        _trayHandback.Click += async (_, _) => await RunTrayActionAsync(HandBackAsync());
        menu.Items.Add(_trayHandback);
        _trayStartup.Checked = StartupRegistration.IsEnabled();
        _trayStartup.Click += (_, _) => ToggleStartupRegistration();
        menu.Items.Add(_trayStartup);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出并交回主机", null, (_, _) => RequestQuit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowPanel();
        _tray.Visible = true;
        _stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MiniProToolkit.Shutdown");
        _stopWait = ThreadPool.RegisterWaitForSingleObject(_stopEvent, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted && _exit.TryBeginExit(ExitRequestSource.ShutdownSignal))
                Dispatcher.BeginInvoke(() => _ = FinishExitAsync());
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                HideToTray(fromClose: false);
        };
        try
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerEventsSubscribed = true;
        }
        catch (Exception ex)
        {
            AppLog.Write("power mode subscription failed", ex);
        }
        Closing += WindowClosing;
        Closed += (_, _) =>
        {
            _noticeTimer.Stop();
            if (_powerEventsSubscribed)
            {
                try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
                catch (Exception ex) { AppLog.Write("power mode unsubscription failed", ex); }
                _powerEventsSubscribed = false;
            }
            using (var waitDone = new ManualResetEvent(false))
            {
                if (_stopWait.Unregister(waitDone))
                    waitDone.WaitOne(TimeSpan.FromSeconds(2));
            }
            _stopEvent.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _trayIcon.Dispose();
            menu.Dispose();
            _cpuMonitor?.Dispose();
            _hardware?.Dispose();
        };
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { _timer.Start(); await InitializeAsync(); };
        UpdateButtons();
    }

    private async Task InitializeAsync()
    {
        if (_modeControl is null || !_preferences.AutoApplyModeStepsOnStartup)
        {
            await RefreshAsync();
            return;
        }
        if (_exit.IsExitInFlight || !await _gate.WaitAsync(TimeSpan.FromSeconds(3)))
            return;
        try
        {
            var next = await Task.Run(() => _modeControl.TryApplyCurrentModeOnStartup());
            Render(next);
            if (next.ActionError is { } error)
                SetNotice(error, NoticeSeverity.Warning);
            else if (next.Active)
                SetNotice($"已按启动偏好自动恢复{ModeName(next.Sample.PowerMode)}模式的温度档位。", NoticeSeverity.Success);
        }
        catch (Exception ex)
        {
            AppLog.Write("startup auto-apply", ex);
            SetNotice($"启动自动恢复失败：{ex.GetBaseException().Message}", NoticeSeverity.Error);
        }
        finally { _gate.Release(); }
    }

    private int SelectedFixedRpm => (int)Math.Round(FixedSlider.Value);

    private FanModeReadout DemoSample(DateTimeOffset time)
    {
        static double Load(double seconds)
        {
            double phase = (seconds % 120 + 120) % 120;
            double ramp = Math.Clamp(Math.Min((phase - 14) / 23, (94 - phase) / 29), 0, 1);
            return ramp * ramp * (3 - 2 * ramp) * (.87 + .09 * Math.Sin(phase / 4.8) + .04 * Math.Sin(phase / 2.3));
        }
        var elapsed = (time - _demoStart).TotalSeconds;
        double load = Load(elapsed);
        var sample = new HardwareSnapshot(time, Math.Round(35 + 28 * Load(elapsed - 5)),
            (int)Math.Round(1412 + 1480 * Load(elapsed - 12)), null, PowerMode.Silence,
            (int)Math.Round(3 + 71 * load), null, FanControlMode.FirmwareAutomatic, null, null)
        {
            CpuPackagePowerWatts = Math.Round(4.1 + 26 * load, 1),
            CpuFrequencyMhz = Math.Round(2254 + 1760 * load)
        };
        return new(sample, false, false, false, null, _profiles.For(PowerMode.Silence));
    }

    private async Task RefreshAsync()
    {
        if (_exit.IsExitInFlight || _changing || _handingBack || !await _gate.WaitAsync(0)) return;
        try
        {
            // Read the latest slider position once, on the UI thread. Dragging never queues
            // hardware writes; only an already-active fixed session consumes this sample.
            int? requested = _latest is { FixedTargetRpm: not null, ReturningToMode: false } ? SelectedFixedRpm : null;
            var next = await Task.Run(() => _modeControl?.Sample(requested) ?? DemoSample(DateTimeOffset.UtcNow));
            if (next.ActionError is { } error && requested == SelectedFixedRpm && next.FixedTargetRpm is { } applied)
            {
                FixedSlider.Value = applied;
                SyncFixedInputAndPresets(applied);
                SetNotice(error, NoticeSeverity.Warning);
            }
            Render(next);
        }
        catch (Exception ex)
        {
            AppLog.Write("fan read", ex);
            Render(new(HardwareSnapshot.ErrorSnapshot(ex.GetBaseException().Message), false,
                _session?.Active == true, _session?.RecoveryPending == true, null, null) { FixedTargetRpm = _session?.FixedTargetRpm,
                    SpinningUp = _session?.SpinningUp == true, ReturningToMode = _session?.ReturningToMode == true,
                    ResumesSteps = _session?.ResumesSteps == true, EmergencyLatched = _session?.EmergencyLatched == true });
        }
        finally { _gate.Release(); }
    }

    private static string ModeName(PowerMode mode) => mode switch
    {
        PowerMode.Silence => "静音", PowerMode.Balance => "均衡", PowerMode.Performance => "性能", _ => "未知"
    };

    private void Render(FanModeReadout state)
    {
        var sample = _cpuMonitor?.Latest?.ForDisplay(state.Sample, DateTimeOffset.UtcNow) ?? state.Sample;
        var displayed = state with { Sample = sample };
        if (_modeControl is null && _latest is null)
            TrendPanel.AppendRange(Enumerable.Range(-600, 600).Select(offset => DemoSample(sample.Timestamp.AddSeconds(offset))).Append(displayed));
        else
            TrendPanel.Append(displayed);
        bool enteringFixed = state.FixedTargetRpm.HasValue && _latest?.FixedTargetRpm is null;
        if (state.ReturningToMode && _latest?.ReturningToMode != true && !_changing &&
            sample.CpuTemperatureC >= FanStopPolicy.RestartTemperatureC)
            SetNotice("温度已升高，正在复转并恢复当前模式的调速方式。", NoticeSeverity.Warning);
        _latest = state;
        if (enteringFixed)
        {
            FixedSlider.Value = state.FixedTargetRpm!.Value;
            SyncFixedInputAndPresets(state.FixedTargetRpm!.Value);
        }
        string name = ModeName(sample.PowerMode);
        CurrentModeText.Text = $"当前：{name}";
        TemperatureValue.Text = sample.CpuTemperatureC?.ToString("0.#") ?? "—";
        SpeedValue.Text = sample.Fan1Rpm?.ToString() ?? "—";
        SetGauge(sample.Fan1Rpm);
        PowerValue.Text = (sample.CpuPackagePowerWatts?.ToString("0.#") ?? "—") + " W";
        UsageValue.Text = (sample.CpuUsagePercent?.ToString() ?? "—") + " %";
        FrequencyValue.Text = (sample.CpuFrequencyMhz?.ToString("0") ?? "—") + " MHz";
        UpdateModeRows(sample.PowerMode);
        string source = _modeControl is null ? "演示 · " : "";
        _tray.Text = sample.Error is null
            ? $"{Title}\n{source}{name} · {TemperatureValue.Text} °C · {SpeedValue.Text} RPM"
            : $"{Title}\n读数中断";
        foreach (Forms.ToolStripMenuItem item in _trayModes.DropDownItems)
            item.Checked = Equals(item.Tag, sample.PowerMode);
        var decision = state.Result?.Decision;
        FanStatus.Text = state.Recovery ? "正在重试恢复自动控制" :
            state.EmergencyLatched ? "高温保护锁存 · 满速（需交回主机）" :
            state.SpinningUp ? "风扇正在复转" :
            state.Active && decision?.Level == FanTemperatureLevel.Emergency ? "高温保护 · 满速" :
            state.FixedTargetRpm is { } fixedRpm ? FixedLabel(fixedRpm) :
            state.Active && decision?.TargetRpm is { } rpm ? $"温度档位 · 目标 {rpm} RPM" :
            state.Active ? "温度档位调速" :
            state.Profile is null ? "等待读取整机模式" :
            "主机自动调速";
        if (state.FixedTargetRpm is { } targetRpm)
        {
            string restore = state.ResumesSteps ? $"按{name}模式的温度档位调速" : "由主机自动调速";
            FixedReturnHint.Text = state.EmergencyLatched ? "已触发 90 °C 紧急满速锁存；请待温度回落后点击「立即交回主机」解除。" :
                state.ReturningToMode ? $"确认复转后，{restore}。" :
                targetRpm < _minimumRpm ? $"达到 {FanStopPolicy.RestartTemperatureC} °C 或关闭后，{restore}。" : $"关闭后{restore}。";
            if (sample.CpuTemperatureC < FanStopPolicy.CoolEntryC && Notice.Text == FanStopPolicy.CoolEntryMessage)
                HideNotice();
        }
        bool hasReadings = sample is { Error: null, CpuTemperatureC: not null, Fan1Rpm: not null };
        SourceLabel.Text = _modeControl is null ? "演示模式" : hasReadings ? "监测中" : "读数中断";
        SourceDot.Fill = _modeControl is null ? WpfBrushes.SteelBlue : hasReadings ? WpfBrushes.Teal : WpfBrushes.DarkGoldenrod;
        ServiceStatus.Text = _modeControl is null ? "演示数据 · 硬件控制已关闭" :
            sample.Error is not null ? "无法读取主机温度或转速。请确认机型和 WMI 服务。" :
            !state.Guardian ? "Guardian 服务未运行，自定义调速不可用。" : "风扇保护服务已就绪";
        if (decision?.Action == FanCurveAction.RestoreAutomatic)
        {
            string reason = state.Result!.Error ?? (sample.Error is null ? decision.Reason : "温度读数不可用");
            SetNotice(state.Recovery ? $"恢复自动控制未完成：{reason}" : $"软件调速已停止，已请求主机自动控制：{reason}",
                state.Recovery ? NoticeSeverity.Error : NoticeSeverity.Warning);
        }
        if (Editor.IsVisible)
            UpdateDraftPreview();
        UpdateButtons();
    }

    private void UpdateModeRows(PowerMode selected)
    {
        void Update(Button button, TextBlock preference)
        {
            var mode = (PowerMode)button.CommandParameter;
            bool current = mode == selected;
            preference.Text = _profiles.For(mode)?.ApplyOnSelection == true ? "温度档位" : "主机自动";
            preference.ToolTip = $"下次切入：{preference.Text}";
            button.Tag = current ? "Selected" : null;
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, (current ? "当前模式，" : "") + $"下次切入：{preference.Text}");
        }
        Update(QuietMode, QuietPreference);
        Update(BalancedMode, BalancedPreference);
        Update(FastMode, FastPreference);
    }

    private void UpdateButtons()
    {
        bool idle = !_changing && !_handingBack && !_exit.IsExitInFlight;
        bool ready = _modeControl is not null && idle;
        bool canHandBack = _modeControl is not null && !_handingBack && !_exit.IsExitInFlight;
        bool readable = _latest?.Sample is { Error: null, CpuTemperatureC: not null, Fan1Rpm: not null };
        bool fixedOn = _latest?.FixedTargetRpm.HasValue == true;
        bool returning = _latest?.ReturningToMode == true;
        bool latched = _latest?.EmergencyLatched == true;
        bool controlled = _latest is { Active: true } || fixedOn || returning || _latest?.Recovery == true || latched;
        RestoreButton.Visibility = DrawerHandback.Visibility = controlled ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = DrawerHandback.IsEnabled = _trayHandback.Enabled = canHandBack;
        RestoreButton.Style = (Style)FindResource(latched ? "DangerPrimary" : "Action");
        RestoreButton.Content = latched ? "解除高温锁存并交回主机" : "立即交回主机";
        DrawerHandback.Content = latched ? "解除锁存并交回" : "立即交回主机";
        bool fixedSelected = fixedOn && !returning;
        bool safeStart = _latest is { Guardian: true, Recovery: false, Profile: not null,
            Sample: { Error: null, FanFault: null, CpuTemperatureC: > 0 and < FixedRpmControlSession.EmergencyTemperatureC, Fan1Rpm: >= 0 and <= 10000 } };
        if (!_changing && FixedToggle.IsChecked != fixedSelected)
        {
            _syncingFixedSwitch = true;
            try { FixedToggle.IsChecked = fixedSelected; }
            finally { _syncingFixedSwitch = false; }
        }
        FixedToggle.IsEnabled = ready && !returning && !latched && (fixedOn || safeStart);
        FixedToggle.ToolTip = latched ? "已触发 90 °C 紧急满速锁存，请点击「解除高温锁存并交回主机」解除" :
            fixedOn ? "关闭后恢复当前模式原有的调速方式" :
            _modeControl is null ? "演示模式仅供预览" : "临时使用固定 RPM，需要正常读数及风扇保护服务";
        FixedControls.Visibility = fixedOn ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Margin = fixedOn ? new Thickness(0, 9, 0, 0) : new Thickness(0);
        bool canAdjustFixed = ready && fixedSelected && readable && !latched && _latest?.Result?.Decision.Level != FanTemperatureLevel.Emergency;
        FixedSlider.IsEnabled = FixedRpmInput.IsEnabled = ApplyFixedRpmButton.IsEnabled = canAdjustFixed;
        bool allowStop = _latest?.Sample.CpuTemperatureC is < FanStopPolicy.CoolEntryC;
        FixedPresetStop.IsEnabled = canAdjustFixed && allowStop;
        FixedPresetStop.ToolTip = allowStop
            ? $"0 RPM 停转（CPU 低于 {FanStopPolicy.CoolEntryC} °C 可用）"
            : $"当前 ≥ {FanStopPolicy.CoolEntryC} °C，暂不支持 0 RPM 停转";
        FixedPresetLow.IsEnabled = FixedPresetMid.IsEnabled = FixedPresetFull.IsEnabled = canAdjustFixed;
        QuietMode.IsEnabled = BalancedMode.IsEnabled = FastMode.IsEnabled = _trayModes.Enabled = ready && readable && !returning && !latched;
        EditQuiet.IsEnabled = EditBalanced.IsEnabled = EditFast.IsEnabled = idle;
        CloseEditor.IsEnabled = EditorFields.IsEnabled = ResetDefaultsButton.IsEnabled = idle;
        SettingsButton.IsEnabled = idle;
        SaveOnly.IsEnabled = ready;
        bool current = _editorMode != PowerMode.Unknown && _editorMode == _latest?.Sample.PowerMode;
        ApplySteps.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        ApplySteps.IsEnabled = ready && current && !fixedOn && !latched && _latest is { Guardian: true, Recovery: false,
            Sample: { Error: null, FanFault: null, CpuTemperatureC: > 0 and < 90, Fan1Rpm: > 0 and <= 20000 } };
        ApplySteps.Style = (Style)FindResource("Primary");
        SaveOnly.Style = (Style)FindResource(current ? "Action" : "Primary");
        EditorAvailability.Text = _modeControl is null ? "演示模式仅供预览。" :
            !readable ? "主机读数不可用，仍可保存档位。" :
            !current ? $"当前整机：{ModeName(_latest!.Sample.PowerMode)}。仅保存会保留当前调速。" :
            latched ? "已触发 90 °C 紧急满速锁存，请先交回主机。仍可保存档位。" :
            fixedOn ? "固定转速期间可以仅保存。关闭固定转速后可立即启用。" :
            _latest?.Recovery == true ? "正在交回主机，仍可保存档位。" :
            _latest?.Guardian != true ? "风扇保护服务未运行，仍可保存档位。" :
            _latest?.Sample.Fan1Rpm == 0 ? "风扇当前停转（0 RPM），暂无法直接启用温度档位，仍可保存。" :
            !ApplySteps.IsEnabled && ready ? "当前温度或转速读数暂不允许启用，仍可保存档位。" : "";
        EditorAvailability.Visibility = EditorAvailability.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string FixedLabel(int applied)
    {
        if (SelectedFixedRpm != applied) return $"目标 {SelectedFixedRpm} RPM · 待应用";
        if (applied > 0) return $"固定目标 {applied} RPM";
        return _latest?.Sample.Fan1Rpm == 0 ? "0 RPM · 已停转" : "0 RPM · 已请求停转";
    }

    private void SyncFixedInputAndPresets(int rpm)
    {
        _syncingFixedInput = true;
        try
        {
            if (!FixedRpmInput.IsKeyboardFocused)
                FixedRpmInput.Text = rpm.ToString(CultureInfo.InvariantCulture);
            FixedPresetStop.Tag = rpm == 0 ? "Selected" : null;
            FixedPresetLow.Tag = rpm == _minimumRpm ? "Selected" : null;
            FixedPresetMid.Tag = rpm == _midPresetRpm ? "Selected" : null;
            FixedPresetFull.Tag = rpm == _fullRpm ? "Selected" : null;
        }
        finally
        {
            _syncingFixedInput = false;
        }
    }

    private void ApplyFixedRpmInput()
    {
        if (_syncingFixedInput || _latest?.FixedTargetRpm is null) return;
        if (!int.TryParse(FixedRpmInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int rpm))
        {
            SetNotice("请输入 0 或最低起转转速以上的整数 RPM。", NoticeSeverity.Warning);
            SyncFixedInputAndPresets(SelectedFixedRpm);
            return;
        }
        rpm = Math.Clamp(rpm, 0, _fullRpm);
        if (rpm > 0 && rpm < _minimumRpm && _latest.Sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC)
        {
            SetNotice(FanStopPolicy.CoolEntryMessage, NoticeSeverity.Warning);
            FixedRpmInput.Text = SelectedFixedRpm.ToString(CultureInfo.InvariantCulture);
            return;
        }
        if (rpm == 0 && _latest.Sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC)
        {
            SetNotice(FanStopPolicy.CoolEntryMessage, NoticeSeverity.Warning);
            FixedRpmInput.Text = SelectedFixedRpm.ToString(CultureInfo.InvariantCulture);
            return;
        }
        FixedSlider.Value = rpm;
        FixedRpmInput.Text = rpm.ToString(CultureInfo.InvariantCulture);
        SyncFixedInputAndPresets(rpm);
    }

    private void ApplyFixedRpmClick(object sender, RoutedEventArgs e) => ApplyFixedRpmInput();

    private void FixedRpmInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyFixedRpmInput();
    }

    private void FixedRpmInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (_latest?.FixedTargetRpm is not null && FixedRpmInput.IsEnabled)
            ApplyFixedRpmInput();
    }

    private void FixedPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender == FixedPresetStop)
        {
            if (_latest?.Sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC)
            {
                SetNotice(FanStopPolicy.CoolEntryMessage, NoticeSeverity.Warning);
                return;
            }
            FixedSlider.Value = 0;
        }
        else if (sender == FixedPresetLow) FixedSlider.Value = _minimumRpm;
        else if (sender == FixedPresetMid) FixedSlider.Value = _midPresetRpm;
        else if (sender == FixedPresetFull) FixedSlider.Value = _fullRpm;
        FixedRpmInput.Text = SelectedFixedRpm.ToString(CultureInfo.InvariantCulture);
        SyncFixedInputAndPresets(SelectedFixedRpm);
    }

    private void FixedSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        SyncFixedInputAndPresets(SelectedFixedRpm);
        if (_latest?.FixedTargetRpm is { } applied && !_latest.SpinningUp && !_latest.EmergencyLatched &&
            _latest.Result?.Decision.Level != FanTemperatureLevel.Emergency)
            FanStatus.Text = FixedLabel(applied);
    }

    private async void FixedToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingFixedSwitch || _changing || _modeControl is null || _latest is not { } state) return;
        if (FixedToggle.IsChecked != true)
            await ChangeAsync(_modeControl.DisableFixed);
        else
        {
            int floor = state.Sample.CpuTemperatureC >= FanStopPolicy.CoolEntryC ? _minimumRpm : 0;
            int initial = Math.Clamp(state.Result?.Decision.TargetRpm ?? state.Sample.Fan1Rpm ?? _minimumRpm, floor, _fullRpm);
            await ChangeAsync(() => _modeControl.EnableFixed(state.Sample.PowerMode, initial));
        }
    }

    private void LayoutChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || PageBody is null) return;
        double width = e.NewSize.Width;
        bool stacked = width < 735, compact = width < 510;
        Grid.SetColumn(ModeCard, stacked ? 0 : 1);
        Grid.SetRow(ModeCard, stacked ? 1 : 0);
        ModeColumn.Width = new GridLength(stacked ? 0 : width < 820 ? 260 : 290);
        ModeCard.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(14, 0, 0, 0);
        GaugeView.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        GaugeView.Width = width < 680 ? 125 : 170;
        GaugeView.Height = width < 680 ? 125 : 162;
        PageBody.Margin = compact ? new Thickness(13, 13, 13, 12) : new Thickness(25, 18, 25, 14);
        Hero.Padding = compact ? new Thickness(15, 13, 12, 12) : new Thickness(25, 12, 18, 13);
        TrendCard.Padding = ModeCard.Padding = compact ? new Thickness(13, 13, 13, 14) : new Thickness(20, 16, 20, 16);
        TemperatureValue.FontSize = SpeedValue.FontSize = compact ? 36 : width < 680 ? 43 : 54;
        PowerValue.FontSize = UsageValue.FontSize = FrequencyValue.FontSize = compact ? 16 : 20;
    }

    private void SetGauge(int? measured)
    {
        if (_gaugeRpm == measured) return;
        _gaugeRpm = measured;
        if (measured is not > 0) { GaugeArc.Data = Geometry.Empty; return; }
        double sweep = 270 * Math.Clamp((double)measured.Value / _fullRpm, 0, 1);
        double angle = (135 + sweep) * Math.PI / 180;
        var arc = new StreamGeometry();
        using (var pen = arc.Open())
        {
            pen.BeginFigure(new WpfPoint(35.6533, 164.3467), false, false);
            pen.ArcTo(new WpfPoint(100 + 91 * Math.Cos(angle), 100 + 91 * Math.Sin(angle)),
                new System.Windows.Size(91, 91), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        GaugeArc.Data = arc;
    }

    private void EditClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var mode = (PowerMode)button.CommandParameter;
        if (_profiles.For(mode) is not { } profile) return;
        _editorOpener = button;
        _editorMode = mode;
        FanHeading.Text = $"{ModeName(mode)}模式";
        var points = profile.Settings.Points;
        BaseSpeed.Text = points[0].TargetRpm!.Value.ToString(CultureInfo.InvariantCulture);
        _rows = points.Skip(1).Select((point, index) => new StepRow(index + 1, point)).ToArray();
        StepRows.ItemsSource = _rows;
        RecallSteps.IsChecked = profile.ApplyOnSelection;
        RecallHost.IsChecked = !profile.ApplyOnSelection;
        EditorMessage.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = false;
        Editor.Visibility = Visibility.Visible;
        UpdateButtons();
        BaseSpeed.Focus();
        BaseSpeed.SelectAll();
        UpdateDraftPreview();
        if (profile.Warning is not null) ShowEditorMessage(profile.Warning);
    }

    private void CancelEdit(object sender, RoutedEventArgs e) => CloseDrawer();

    private void EditorBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Editor && CloseEditor.IsEnabled)
            CloseDrawer();
    }

    private void ResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        if (_editorMode == PowerMode.Unknown) return;
        var recommended = FanSpeedSteps.DefaultForMode(_calibration, _editorMode);
        BaseSpeed.Text = recommended.Points[0].TargetRpm!.Value.ToString(CultureInfo.InvariantCulture);
        _rows = recommended.Points.Skip(1).Select((point, index) => new StepRow(index + 1, point)).ToArray();
        StepRows.ItemsSource = _rows;
        UpdateDraftPreview();
        ShowEditorMessage($"已填入{ModeName(_editorMode)}模式推荐默认档位，点击保存生效。");
    }

    private void WindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (SettingsOverlay.IsVisible)
        {
            e.Handled = true;
            CloseSettingsDrawer();
        }
        else if (Editor.IsVisible && CloseEditor.IsEnabled)
        {
            e.Handled = true;
            CloseDrawer();
        }
    }

    private void CloseDrawer()
    {
        Editor.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = true;
        _editorMode = PowerMode.Unknown;
        _editorOpener?.Focus();
    }

    private FanCurveSettings ReadDraft()
    {
        static int Number(string text, string label) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                ? value : throw new ArgumentException($"{label}须填写整数。");
        return FanSpeedSteps.Create(_calibration, Number(BaseSpeed.Text, "基础转速"),
            _rows.Select(r => (Number(r.Temperature, "温度阈值"), Number(r.Rpm, "目标转速"))).ToArray());
    }

    private void DraftChanged(object sender, TextChangedEventArgs e)
    {
        if (Editor?.IsVisible != true) return;
        EditorMessage.Visibility = Visibility.Collapsed;
        // Let the TextBox binding commit to StepRow before reading the whole draft.
        _ = Dispatcher.InvokeAsync(UpdateDraftPreview, DispatcherPriority.DataBind);
    }

    private void DraftPlotChanged(object sender, SizeChangedEventArgs e) => UpdateDraftPreview();

    private void UpdateDraftPreview()
    {
        if (Editor?.IsVisible != true || DraftPlot.ActualWidth < 2 || DraftPlot.ActualHeight < 8) return;
        FanCurveSettings settings;
        try { settings = ReadDraft(); }
        catch (ArgumentException)
        {
            DraftLine.Data = DraftPoints.Data = Geometry.Empty;
            DraftCurrentTempLine.Visibility = Visibility.Collapsed;
            DraftTempLabel.Text = "目标 RPM";
            DraftEmpty.Visibility = Visibility.Visible;
            return;
        }
        DraftEmpty.Visibility = Visibility.Collapsed;
        var steps = new StreamGeometry();
        var markers = new GeometryGroup();
        double width = DraftPlot.ActualWidth, height = DraftPlot.ActualHeight;
        double Y(FanCurvePoint p) => height - 4 - (height - 8) * (p.TargetRpm!.Value - _minimumRpm) / Math.Max(1, _fullRpm - _minimumRpm);
        using (var drawing = steps.Open())
        {
            double y = Y(settings.Points[0]);
            drawing.BeginFigure(new WpfPoint(0, y), false, false);
            foreach (var point in settings.Points.Skip(1))
            {
                double x = point.TemperatureC / settings.EmergencyTemperatureC * width;
                drawing.LineTo(new WpfPoint(x, y), true, false);
                y = Y(point);
                var threshold = new WpfPoint(x, y);
                drawing.LineTo(threshold, true, false);
                markers.Children.Add(new EllipseGeometry(threshold, 2.6, 2.6));
            }
            drawing.LineTo(new WpfPoint(width, y), true, false);
        }
        steps.Freeze(); markers.Freeze();
        DraftLine.Data = steps; DraftPoints.Data = markers;
        if (_latest?.Sample.CpuTemperatureC is { } cpuTemp && cpuTemp > 0)
        {
            double tx = Math.Clamp(cpuTemp / settings.EmergencyTemperatureC, 0, 1) * width;
            DraftCurrentTempLine.X1 = DraftCurrentTempLine.X2 = tx;
            DraftCurrentTempLine.Y1 = 0;
            DraftCurrentTempLine.Y2 = height;
            DraftCurrentTempLine.Visibility = Visibility.Visible;
            DraftTempLabel.Text = $"当前 {cpuTemp:0.#} °C";
        }
        else
        {
            DraftCurrentTempLine.Visibility = Visibility.Collapsed;
            DraftTempLabel.Text = "目标 RPM";
        }
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        FanCurveSettings settings;
        try { settings = ReadDraft(); }
        catch (ArgumentException ex) { ShowEditorMessage(ex.Message); return; }
        var mode = _editorMode;
        bool recall = RecallSteps.IsChecked == true;
        string? error;
        if (sender == ApplySteps)
            error = await ChangeAsync(() => _modeControl!.SaveAndEnable(mode, settings, recall),
                _ => $"{ModeName(mode)}模式的温度档位已启用。");
        else
            error = await RunActionAsync(async () =>
            {
                await Task.Run(() => _profiles.SaveOnly(mode, settings, recall));
                if (_latest is { } current)
                {
                    if (current.Sample.PowerMode == mode) _latest = current with { Profile = _profiles.For(mode) };
                    UpdateModeRows(current.Sample.PowerMode);
                }
                SetNotice($"{ModeName(mode)}档位已保存。下次切入：{(recall ? "温度档位" : "主机自动")}。", NoticeSeverity.Success);
                return null;
            });
        if (error is null) CloseDrawer();
    }

    private Task<string?> SetModeAsync(PowerMode mode) => ChangeAsync(
        () => _modeControl!.Select(mode),
        state => state.ReturningToMode ? "正在恢复所选模式的调速方式。" :
            state.FixedTargetRpm.HasValue ? "当前模式正在使用固定转速。" :
            state.Active ? $"已启用{ModeName(mode)}模式的温度档位。" : $"{ModeName(mode)}模式由主机自动调速。");

    private async void ModeClick(object sender, RoutedEventArgs e) =>
        await SetModeAsync((PowerMode)((Button)sender).CommandParameter);

    private Task<string?> HandBackAsync() => ChangeAsync(() => _modeControl!.HandBack(),
        state => state.SpinningUp ? "正在复转，随后交回主机。" : "已请求主机自动调速。各模式的偏好已保留。", handback: true);

    private async void RestoreClick(object sender, RoutedEventArgs e) => await HandBackAsync();

    private Task<string?> ChangeAsync(Func<FanModeReadout> operation, Func<FanModeReadout, string>? success = null, bool handback = false)
        => RunActionAsync(async () =>
        {
            var next = await Task.Run(operation);
            Render(next);
            if (next.ActionError is { } error) SetNotice(error, NoticeSeverity.Error);
            else if (success?.Invoke(next) is { } notice) SetNotice(notice, next.SpinningUp || next.ReturningToMode ? NoticeSeverity.Warning : NoticeSeverity.Success);
            else HideNotice();
            return next.ActionError;
        }, handback);

    private async Task<string?> RunActionAsync(Func<Task<string?>> action, bool handback = false)
    {
        if (_modeControl is null || _handingBack || (_changing && !handback) || _exit.IsExitInFlight)
            return "当前无法执行此操作。";
        if (handback) _handingBack = true; else _changing = true;
        UpdateButtons();
        bool acquired = false;
        try
        {
            // A handback waits for an in-flight native call; new and still-queued acquisitions yield to it.
            acquired = await _gate.WaitAsync(handback ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(3));
            if (!acquired || _exit.IsExitInFlight)
                throw new InvalidOperationException("主机正忙，请稍后重试。");
            if (!handback && _handingBack) return "已优先处理交回主机请求。";
            return await action();
        }
        catch (Exception ex)
        {
            string error = ex.GetBaseException().Message;
            SetNotice(error, NoticeSeverity.Error);
            AppLog.Write("fan control", ex);
            return error;
        }
        finally
        {
            if (acquired) _gate.Release();
            if (handback) _handingBack = false; else _changing = false;
            UpdateButtons();
        }
    }

    private void SetNotice(string message, NoticeSeverity severity = NoticeSeverity.Warning)
    {
        _noticeTimer.Stop();
        var (bg, border, fg) = severity switch
        {
            NoticeSeverity.Success => (WpfColor.FromRgb(234, 247, 242), WpfColor.FromRgb(167, 218, 203), WpfColor.FromRgb(19, 86, 74)),
            NoticeSeverity.Error => (WpfColor.FromRgb(253, 238, 238), WpfColor.FromRgb(230, 176, 176), WpfColor.FromRgb(143, 38, 38)),
            _ => (WpfColor.FromRgb(254, 246, 231), WpfColor.FromRgb(232, 201, 143), WpfColor.FromRgb(122, 77, 22))
        };
        NoticeBar.Background = new SolidColorBrush(bg);
        NoticeBar.BorderBrush = new SolidColorBrush(border);
        Notice.Foreground = new SolidColorBrush(fg);
        Notice.Text = message;
        NoticeBar.Visibility = Visibility.Visible;
        if (severity == NoticeSeverity.Success)
            _noticeTimer.Start();
        if (Editor.IsVisible) ShowEditorMessage(message);
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private void DismissNoticeClick(object sender, RoutedEventArgs e) => HideNotice();

    private void ShowEditorMessage(string message)
    {
        EditorMessage.Text = message;
        EditorMessage.Visibility = Visibility.Visible;
    }

    private void SavePreferences()
    {
        try
        {
            _preferencesStore.Save(_preferences);
        }
        catch (Exception ex)
        {
            AppLog.Write("preferences save failed", ex);
            SetNotice($"无法保存偏好设置：{ex.GetBaseException().Message}", NoticeSeverity.Warning);
        }
    }

    private void OpenSettingsClick(object sender, RoutedEventArgs e)
    {
        _syncingSettings = true;
        try
        {
            bool startup = StartupRegistration.IsEnabled();
            _trayStartup.Checked = startup;
            SettingsStartupToggle.IsChecked = startup;
            SettingsAutoApplyToggle.IsChecked = _preferences.AutoApplyModeStepsOnStartup;
            CloseToTrayRadio.IsChecked = _preferences.CloseToTray;
            CloseExitRadio.IsChecked = !_preferences.CloseToTray;
        }
        finally
        {
            _syncingSettings = false;
        }
        Dashboard.IsEnabled = false;
        SettingsOverlay.Visibility = Visibility.Visible;
        CloseSettings.Focus();
    }

    private void CloseSettingsClick(object sender, RoutedEventArgs e) => CloseSettingsDrawer();

    private void SettingsBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == SettingsOverlay)
            CloseSettingsDrawer();
    }

    private void CloseSettingsDrawer()
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = true;
        SettingsButton.Focus();
    }

    private void SettingsStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        ApplyStartupRegistration(SettingsStartupToggle.IsChecked == true);
    }

    private void SettingsPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _preferences = _preferences with
        {
            AutoApplyModeStepsOnStartup = SettingsAutoApplyToggle.IsChecked == true,
            CloseToTray = CloseToTrayRadio.IsChecked == true
        };
        SavePreferences();
    }

    private void OpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetDirectoryName(AppLog.Path);
            if (string.IsNullOrWhiteSpace(dir)) return;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("open log directory failed", ex);
            SetNotice($"无法打开目录：{ex.GetBaseException().Message}", NoticeSeverity.Warning);
        }
    }

    private void QuitFromSettingsClick(object sender, RoutedEventArgs e)
    {
        CloseSettingsDrawer();
        RequestQuit();
    }

    private void ToggleStartupRegistration() => ApplyStartupRegistration(!_trayStartup.Checked);

    private void ApplyStartupRegistration(bool enabled)
    {
        try
        {
            StartupRegistration.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            AppLog.Write("startup registration toggle failed", ex);
            var msg = $"无法更改开机启动设置：{ex.GetBaseException().Message}";
            SetNotice(msg, NoticeSeverity.Warning);
            if (!IsVisible)
                _tray.ShowBalloonTip(4000, Title, msg, Forms.ToolTipIcon.Warning);
        }
        bool actual = StartupRegistration.IsEnabled();
        _trayStartup.Checked = actual;
        _syncingSettings = true;
        try { SettingsStartupToggle.IsChecked = actual; }
        finally { _syncingSettings = false; }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            {
                AppLog.Write("power: system suspending");
            }
            else if (e.Mode == Microsoft.Win32.PowerModes.Resume &&
                     Interlocked.Exchange(ref _resumeQueued, 1) == 0 &&
                     !Dispatcher.HasShutdownStarted)
            {
                AppLog.Write("power: system resumed");
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    Volatile.Write(ref _resumeQueued, 0);
                    if (!_canClose && !_exit.IsExitInFlight)
                        _ = RefreshAsync();
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("power mode change handling failed", ex);
        }
    }

    private void ShowPanel()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void HideToTray(bool fromClose)
    {
        Hide();
        if (_trayHintShown) return;
        _trayHintShown = true;
        string body = fromClose
            ? "已收起到系统托盘，监测与调速继续运行。如需完全退出并交回主机，请右键托盘选择「退出并交回主机」。"
            : "已收起，监测与调速继续运行。双击托盘图标可打开窗口。";
        _tray.ShowBalloonTip(3500, Title, body, Forms.ToolTipIcon.Info);
    }

    private void RequestQuit()
    {
        _quitRequested = true;
        Close();
    }

    private async Task RunTrayActionAsync(Task<string?> action)
    {
        if (await action is { } error && !IsVisible)
            _tray.ShowBalloonTip(4000, Title, error, Forms.ToolTipIcon.Warning);
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        if (_exit.IsExitInFlight) return;
        if (_preferences.CloseToTray && !_quitRequested)
        {
            HideToTray(fromClose: true);
            return;
        }
        if (_exit.TryBeginExit(ExitRequestSource.User))
            Dispatcher.BeginInvoke(() => _ = FinishExitAsync());
    }

    private async Task FinishExitAsync()
    {
        _timer.Stop();
        UpdateButtons();
        bool acquired = await _gate.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            if (!acquired) throw new TimeoutException("正在等待读取结束，请稍后重试退出。");
            await Task.Run(() =>
            {
                _session?.Restore();
                if (_leases?.Read() is { } leaving &&
                    leaving.ProcessId == Environment.ProcessId &&
                    leaving.ProcessStartUtc == GuardianProcessIdentity.CurrentStartUtc)
                    _leases.ClearOwned(leaving);
            });
            _exit.BeginTeardown();
            _canClose = true;
            Close();
        }
        catch (Exception ex) when (!_canClose)
        {
            AppLog.Write("fan exit recovery", ex);
            if (_exit.DecideFailureNotice() == ExitFailureNotice.ShowDialog)
            {
                ShowPanel();
                SetNotice($"恢复自动控制后才能退出：{ex.GetBaseException().Message}", NoticeSeverity.Error);
            }
            _quitRequested = false;
            bool retry = _exit.Rearm();
            _timer.Start();
            UpdateButtons();
            if (retry && _exit.TryBeginExit(ExitRequestSource.ShutdownSignal))
                _ = Dispatcher.BeginInvoke(() => _ = FinishExitAsync());
        }
        finally { if (acquired) _gate.Release(); }
    }

    async Task<ToolkitCommandIpcResponse> IAppCommandEndpoint.HandleAppCommandAsync(ToolkitCommand command, string id)
    {
        if (_exit.IsExitInFlight)
            return ToolkitCommandIpcProtocol.Unavailable(id, command.Action, "程序正在退出。");
        if (command.Action == ToolkitCommandAction.Activate)
        {
            ShowPanel();
            return ToolkitCommandIpcProtocol.Ok(id, command.Action, "窗口已打开。");
        }
        if (command.Action == ToolkitCommandAction.Status)
        {
            var s = _latest;
            var report = new ToolkitCommandIpcReport(PowerMode: s?.Sample.PowerMode.ToString().ToLowerInvariant(),
                CpuTemperatureC: s?.Sample.CpuTemperatureC, Fan1Rpm: s?.Sample.Fan1Rpm,
                TargetRpm: s?.Result?.Decision.TargetRpm, TargetDuty: s?.AppliedDuty, GuardianRunning: s?.Guardian == true,
                ManualLeaseActive: s?.Active == true,
                CurveEnabled: s?.Active == true && s.FixedTargetRpm is null, Demo: _modeControl is null,
                FanControlMode: s?.FixedTargetRpm is not null ? "fixedrpm" : s?.Sample.FanControlMode.ToString().ToLowerInvariant(),
                FanFault: s?.Recovery == true);
            return ToolkitCommandIpcProtocol.Ok(id, command.Action, "当前风扇状态", report);
        }
        string? error;
        if (command.Action == ToolkitCommandAction.RestoreAutomatic)
            error = await ChangeAsync(() => _modeControl!.RestoreAutomatic(), handback: true);
        else if (command.Action == ToolkitCommandAction.SetMode && command.Mode is { } mode)
            error = await SetModeAsync(mode);
        else return ToolkitCommandIpcProtocol.Rejected(id, command.Action, "精简版支持整机模式和恢复自动控制。");
        return error is null ? ToolkitCommandIpcProtocol.Ok(id, command.Action, "操作完成。")
            : ToolkitCommandIpcProtocol.Failed(id, command.Action, error);
    }
}
