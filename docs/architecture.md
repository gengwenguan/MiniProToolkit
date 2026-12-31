# MiniProToolkit 架构说明（v0.2.9 精简版）

本文描述精简后的 **MINI PRO 控制中心 0.2.9** 工程架构。依赖许可信息见 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)。

## 项目结构

解决方案包含 4 个生产项目与 1 个离线测试项目（全部使用默认 SDK 编译规则，无未编译死文件）：

| 项目 | 目标框架 | 职责 |
|---|---|---|
| `src/MiniProToolkit.Core` | `net9.0` | 纯业务逻辑与状态机：三档温控（`FanSpeedSteps`）、分模式存储（`FanModeStepStore`）、统一控制会话（`FanStepSession`）、用例门面（`FanModeControl`）、低温停转策略（`FanStopPolicy`）、固定 RPM 闭环、曲线 RPM 跟踪、趋势图历史（`FanTrendHistory`）、Guardian 租约协议、退出请求门与 CLI IPC 协议 |
| `src/MiniProToolkit.Hardware` | `net9.0-windows` | 硬件访问层：`PowerSwitchHardware`（`root\WMI` 唯一通道）、`CpuMonitor`（后台异步线程）、`CpuPowerCounters` 与 `CpuFrequencyReader`（带异常退避重试的只读性能计数器） |
| `src/MiniProToolkit.App` | `net9.0-windows` | WPF 主界面（`FanWindow`、`FanTrendPanel`、`FanDashboardStyles.xaml`）、托盘菜单（含 `StartupRegistration` 开机自启开关）、系统睡眠/唤醒监听、单实例互斥锁与命名管道 CLI 服务端、受控租约写入代理（`GuardianLeasedFanTarget`） |
| `src/MiniProToolkit.Guardian` | `net9.0-windows` | Windows 后台服务（`MiniProToolkitGuardian`）：每 2 秒巡检租约文件，在超时（8 s）、主进程消失或 PID 复用时调用 `PowerSwitchHardware.RestoreAutomatic()` 并以 compare-and-clear 清除租约 |
| `tests/MiniProToolkit.Core.Tests` | `net9.0` | xUnit 离线单元测试与 `FanWindow`/`GuardianLeasedFanTarget` 源码接线护栏测试 |

## 唯一硬件通道：ACPI-WMI

- 通过 `root\WMI` 的 `PowerSwitchInterface`（实例 `ACPI\PNP0C14\IP3POWERSWITCH_0`）通信：
  - 读取：EC CPU 温度（`GetHwTemp`）、Fan1/Fan2 RPM（`GetFanControl`）、整机模式（`GetPowerMode`）。
  - 写入：风扇占空比（`SetFanControl`，`FanNumber = 1`，`0..100` 或 `101` 请求 EC 自动）、整机模式（`SetPowerMode`，附带 1 秒预算回读确认）。
- 不访问 EC MMIO、不执行端口 I/O、不安装内核驱动。
- CPU 占用、Energy Meter 封装功耗与 CPU 频率由 `CpuMonitor` 在独立后台线程每 1 秒采样，仅用于展示，绝不进入控制锁或安全阈值判断。

## 跨进程安全与租约（fail-closed）

```text
FanWindow (UI/Tray/CLI)
  └─ FanModeControl
       └─ FanStepSession (串行控制、租约核验、90 °C 锁存、停转/复转状态机)
            └─ GuardianLeasedFanTarget (FanCurveLeaseGate + 锁内 CAS 续约)
                 └─ PowerSwitchHardware (硬件锁内二次新鲜度/温度校验 -> WMI)

MiniProToolkitGuardian (Windows 服务)
  └─ 每 2 s 读取 %ProgramData%\MiniProToolkit\guardian-lease.json
       └─ 超时/退出/PID 复用 -> RestoreAutomatic(101) -> compare-and-clear 租约
```

- 跨进程互斥采用同目录兄弟文件 `guardian-lease.json.lock`（只读 `FileShare.None`，有界等待 300 ms，永不删除以避免 delete-pending 竞态）。
- 启用任何控制会话时仅使用 `TryAcquireCurve`（要求磁盘租约严格为 `Missing`）。
- 每次写入前通过 `TryRenewOwnedFresh` 在跨进程锁内原子校验并续约；租约失效、被清除或锁忙一律拒写。
- 恢复自动控制与退出清理优先采用记录级 compare-and-clear（`ClearOwned(expected)`），防止误删新属主租约。

## 持久化与数据位置

- 用户配置（`%LOCALAPPDATA%\MiniProToolkit\`）：`fan-steps-silence.json`、`fan-steps-balance.json`、`fan-steps-performance.json`（兼容读取旧版 `fan-steps.json` 仅作编辑器预填模板，不自动接管）、`fan-calibration.json`、轮转应用日志 `miniprotoolkit.log`。
- 机器级状态（`%ProgramData%\MiniProToolkit\`）：`guardian-lease.json`、`guardian-lease.json.lock`、`guardian.log`、`diagnostic-events.jsonl`。
- 2 分钟趋势图数据仅保留在内存中，不写入磁盘。
