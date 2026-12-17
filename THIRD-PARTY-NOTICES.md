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

## 内置浏览器组件（Windows WebView2）

- **Microsoft Edge WebView2 SDK**（NuGet `Microsoft.Web.WebView2` 1.0.2478.35）
  - 来源：<https://learn.microsoft.com/microsoft-edge/webview2/>
  - 许可证：Microsoft 软件许可条款（随 NuGet 包分发，见包内 `LICENSE.txt`）
  - 使用方式：仅在 Windows 上直接托管 `CoreWebView2Environment` / `CoreWebView2Controller` 于程序自建的 Win32 子窗口，用于网页标签；运行时分发依赖系统已安装的 WebView2 Runtime（未安装时显示可操作提示，不随本程序打包）。
  - 用户数据目录固定为 `%LOCALAPPDATA%\TabTaskExplorer\WebView2\Default`，不复用 Edge/Chrome 用户数据目录。

- **Dark Reader**（`Assets/browser/vendor/darkreader.js`，API 包版本 4.9.130）
  - 来源：<https://github.com/darkreader/darkreader>
  - 版权：Copyright (c) 2026 Dark Reader Ltd.
  - 许可证：MIT（全文见 `src/TabTaskExplorer.App/Assets/browser/vendor/darkreader.LICENSE`）
  - 使用方式：由 `npm run api` 生成 API 包并作为嵌入资源注入网页，通过 `DarkReader.enable/disable` 应用深色主题；未修改其源码。浅色强制分支由本项目自写脚本（`browser-bootstrap.js`）实现。
  - 修改说明：无源码修改；仅在调用侧传入本项目主题颜色与 `mode: 1` 等参数。

- **Readability.js**（`Assets/browser/vendor/readability.js`，npm 包 `readability` 0.5.0）
  - 来源：<https://github.com/mozilla/readability>
  - 版权：Copyright (c) 2010 Arc90 Inc
  - 许可证：Apache License 2.0（声明见 `src/TabTaskExplorer.App/Assets/browser/vendor/readability.LICENSE`）
  - 使用方式：嵌入网页标签，仅在用户开启阅读模式时对克隆的文档调用 `new Readability(clone, options).parse()` 提取正文；未修改其源码。

- **内置广告规则**（`AdBlockRuleMatcher.DefaultRulesText`）
  - 为本项目自建的常见广告域名与容器选择器精简规则，不包含 EasyList/uBlock 等第三方订阅内容。

## 其他组件

本项目还使用 Avalonia、CommunityToolkit.Mvvm、SSH.NET、SharpCompress、ZXing.Net 等组件；其各自版权与许可证随 NuGet 包和对应上游项目保留。本文件当前记录 WinRust 来源与内置浏览器相关第三方组件，不替代完整发行包的第三方许可证汇总。
