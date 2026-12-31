# 第三方组件声明

> 本文件仅覆盖随包分发的第三方组件。MiniProToolkit 主项目采用 **MIT** 许可证（版权人 `2006sila`，2026），见仓库根 `LICENSE` 与 `docs/license.md`。

精简版已移除 `LibreHardwareMonitorLib` 及其传递依赖，当前仅使用以下微软官方 .NET 9 运行时与 NuGet 组件（均以未修改的二进制形式随自包含包分发）：

| 组件 | 版本 | 用途 | 许可证 |
|---|---|---|---|
| .NET 9 Runtime & Windows Desktop (WPF / WinForms) | 9.x | 应用运行时与桌面界面 | MIT |
| `System.Management` | 10.0.10 | `root\WMI` `PowerSwitchInterface` 读写 | MIT |
| `System.Diagnostics.PerformanceCounter` | 9.0.10 | CPU 占用、Energy Meter 封装功耗、频率计数器 | MIT |
| `System.ServiceProcess.ServiceController` | 9.0.10 | 查询 `MiniProToolkitGuardian` 服务运行状态 | MIT |
| `Microsoft.Extensions.Hosting.WindowsServices` | 9.0.10 | Guardian Windows 后台服务宿主 | MIT |

相关许可与版权声明见：

- [dotnet/runtime](https://github.com/dotnet/runtime)
- [dotnet/windowsdesktop](https://github.com/dotnet/windowsdesktop)
- [dotnet/extensions](https://github.com/dotnet/extensions)
