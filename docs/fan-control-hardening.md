# 风扇控制安全加固说明（v0.2.9）

## 1. 核心安全不变量

1. **Guardian 必须在线**：启动温度档位、固定转速或停转前，必须确认 `MiniProToolkitGuardian` 服务处于运行态，且通过 `TryAcquireCurve` 获取独占租约。
2. **写前原子门禁**：所有占空比写入（含 `0..39%` 低速/停转）均经 `FanCurveLeaseGate` 与跨进程锁内 `TryRenewOwnedFresh` 校验；租约失效、被清理或锁忙立即拒写并触发交回主机恢复。
3. **模式漂移即释放**：控制期间若检测到整机模式被外部改变（例如厂商工具或快捷键），立即停止软件调速并请求主机自动控制。
4. **严格 90 °C 紧急满速锁存**：固定转速模式下任一采样达到 `90 °C` 立即写入 `100%` 并置位 `EmergencyLatched`；即使温度回落，关闭「固定转速」开关或切换整机模式均被拒绝，**只有显式点击「立即交回主机」或执行 CLI `restore-automatic --confirm` 才会解除锁存并交还 EC**。

## 2. 斜率爬坡期 RPM 跟踪保护（v0.2.9 修复）

温度档位模式为每个节点设置了显式 `TargetRpm`，因此启用 `FanCurveRpmTrackingController` 闭环跟踪。当目标从低档跳变至高档（例如默认模板从 `40%` 跳至 `82 °C / 100%`）时，输出占空比仍受 `MaximumDutyChangePerTick`（默认 `10%/s`）斜率限制逐秒爬升。

- 在 `_lastDuty < feedForwardDuty` 期间，引擎将 `rampLimited = true` 传入跟踪器：
  - 清零 `_unreachableSamples`，避免风扇尚在爬坡阶段就误报 `UnreachableFault` 强制交回主机；
  - 失速判定收紧为仅在真正停转（`rpm <= 100`）时累计（连续 4 帧仍报 `StallFault`）；
  - 丢失 RPM 反馈（缺失或越界）照常累计 `_badSamples`。
- 一旦输出占空比抵达 `feedForwardDuty`，恢复完整的闭环误差修正、失速比例与不可达检测。

## 3. 固定转速动态调速与低温停转边界

- **无过冲动态调速**：滑条变更时，`FixedRpmControlSession.Tick` 先调用 `Retarget` 写入新目标前馈占空比，并在**同帧跳过误差微调**（保留停转计数），避免把调速前的高/低旧转速误算成当帧 `±3%` 占空比过冲。
- **低温停转（0 RPM）与低速区（`< 40%` 标定转速）**：
  - 仅在 `CPU < 55 °C` 时允许切入低速或停转；
  - 硬件层 `_sync` 锁内二次调用 `FanStopPolicy.ValidateLowWrite` 校验温度上限与反馈新鲜度（容忍 1 秒内系统时钟微调，过期上限 2 秒）；
  - 处于停转或低速区时，一旦 `CPU >= 60 °C` 自动请求 `100%` 复转并退回当前模式的常规策略，降温后不会自动重新停转；
  - 脱离停转必须等待**写入时间戳之后的新采样**确认 `Fan1Rpm > 100`，超过 5 秒未确认则交回主机自动控制。

## 4. 退出恢复与后台解耦

- 退出流程与控制操作共用 `_gate` 信号量；关闭主窗口先请求 `_session.Restore()`，并执行记录级 compare-and-clear 兜底清理租约；CLI `restore-automatic` 以高优先级（`handback: true`）排队执行，且在恢复请求发出后即使后续读取异常也安全返回。
- 窗口关闭销毁阶段使用 `ManualResetEvent` 与 `_stopWait.Unregister(waitDone)` 成对释放 `Local\MiniProToolkit.Shutdown` 监听句柄，防止释放正在被线程池回调使用的事件对象。
- 监听 `SystemEvents.PowerModeChanged`：睡眠仅记录日志（不写入 EC），唤醒后合并触发一次主动刷新；`CpuPowerCounters` 与 `CpuFrequencyReader` 异常后按 15/60/120 秒退避重试，不再永久失效。
