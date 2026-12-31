# 许可证记录：MIT（2026-11-02 决定）

## 决定

- 许可证：**MIT**（官方原文，未改写条款），文件位于仓库根 [LICENSE](../LICENSE)。
- 版权人字符串：`2006sila`；年份：2026。
- 随包分发的第三方组件（.NET 9 运行时与微软官方 NuGet 包）按各自许可证提供，见 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)。

## 落地状态（v0.2.9）

| 项 | 状态 |
| --- | --- |
| 仓库根 `LICENSE`（MIT 原文，`Copyright (c) 2026 2006sila`） | 已落地 |
| `scripts/publish-release.ps1` 复制并校验 `LICENSE` 到 `docs\LICENSE` | 已落地 |
| `scripts/package-common.ps1` `Assert-PackagePayload` 包含 `docs\LICENSE` 与 `docs\license.md` | 已落地 |
| `installer/MiniProToolkit.iss` 增加 `LicenseFile=..\LICENSE` | 已落地 |
| `THIRD-PARTY-NOTICES.md` 更新为精简版实际依赖清单 | 已落地 |
| 安装包代码签名 | 未配置（NotSigned，属发布者决策） |
