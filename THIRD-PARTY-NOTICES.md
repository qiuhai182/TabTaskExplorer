# 第三方声明

## WinRust

- 来源：`D:\TabTaskExplorer\references\WinRust`（工作区版本 0.8.1）
- 项目：WinRust（<https://github.com/Lemxy/WinRust>）
- 版权：Copyright (c) 2026 Lemxy
- 许可证：MIT OR Apache-2.0（项目内同时提供 `LICENSE-MIT` 与 `LICENSE-APACHE`）
- 使用方式：吸收用户可见功能、算法思路与必要的原生调用；以 C#/.NET 重新实现，不直接内嵌 Rust 二进制。
- 修改说明：移植到 TabTaskExplorer 后会按本项目架构拆分命名空间、接口、设置、日志与界面；具体修改见各来源文件头和 `references/winrust-function-matrix.md`。
- 与本项目许可证的关系：WinRust 代码采用 MIT OR Apache-2.0 双许可，可选择 MIT 路径；若发行物同时包含已吸收的 Argus/AGPL 代码，整体发行须遵守 AGPL-3.0-or-later，WinRust 的原始版权与许可声明仍须保留。
- 名称与图标：不使用 WinRust 名称或图标暗示官方背书。

MIT 许可全文见 `references/WinRust/LICENSE-MIT`，Apache License 2.0 全文见 `references/WinRust/LICENSE-APACHE`。若发行包不包含 `references` 目录，发布时必须一并携带上述两份许可证文本。

## 其他组件

本项目还使用 Avalonia、CommunityToolkit.Mvvm、SSH.NET、SharpCompress、ZXing.Net 等组件；其各自版权与许可证随 NuGet 包和对应上游项目保留。本文件当前仅记录本轮新增的 WinRust 来源，不替代完整发行包的第三方许可证汇总。
