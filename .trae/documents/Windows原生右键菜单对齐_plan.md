# Windows 原生右键菜单对齐实施计划

## 目标与验收口径

让文件列表、磁盘列表的本机文件/文件夹/空白处右键菜单恢复为 **Windows 原生 Shell 菜单**：使用系统原生渲染、排序、图标、勾选/单选、默认项、快捷键、级联子菜单和键盘操作，并完整保留 WinMerge、TortoiseGit、TortoiseSVN 等扩展。

本次“和真实 Windows 一致”的默认口径是：

- 与当前 Windows 10 22H2 资源管理器的经典右键菜单一致。
- 在 Windows 11 上对应“显示更多选项”里的完整经典菜单，**不包含** Win11 简化版 `IExplorerCommand` 主菜单；后者需要 sparse package / 打包集成，另列后续阶段。
- 原生菜单跟随 Windows 主题，不再由 `App.axaml` 的自绘菜单令牌控制。当前系统为深色、应用也为深色，视觉一致；若应用主题与 Windows 主题相反，以系统原生为准。

## 仓库调研结论

1. **原生实现已经存在，但入口被主动关闭。**
   - [WindowsShellMenuPopup.cs](file:///d:/TabTaskExplorer/src/TabTaskExplorer.Platform.Windows/WindowsShellMenuPopup.cs) 已实现 `IContextMenu`、`QueryContextMenu`、`TrackPopupMenuEx`、`IContextMenu2/3` 消息转发和命令唤起。
   - [FileListPanel.axaml.cs](file:///d:/TabTaskExplorer/src/TabTaskExplorer.App/Views/FileListPanel.axaml.cs#L195-L215) 构造函数中的 `ContextRequestedEvent` 隧道拦截已被注释，当前只走 Avalonia 自绘菜单。
   - `OnListContextRequested`、`BuildOwnContextCommands`、`ExecuteOwnContextCommand` 和降级菜单逻辑仍保留，可直接复用。
   - 因此本任务不是从零写原生菜单，而是修复并重新启用现有链路。

2. **当前自绘菜单与 Windows 的差距。**
   - Avalonia `ContextMenu` 的尺寸、内边距、图标列、字体、圆角、阴影、分隔线、快捷键列和子菜单动画由 Fluent 模板决定，不是系统菜单。
   - Shell 扩展的所有者绘制、动态子菜单和部分图标经“枚举成数据再重建”后会损失信息；原生 HMENU 可直接保留这些能力。

3. **现有原生实现不能不加修改地打开。**
   - `CreateItemsContextMenu` 的 `GetUIObjectOf` 仍使用 `IntPtr[]` 封送。此前独立探针已证实这种写法会导致访问冲突；生产枚举读取器的多选路径也有同类写法，需要统一改为显式 PIDL 指针数组。
   - 线程使用 `CoInitializeEx(STA)`，应改为与 Shell 枚举一致的 `OleInitialize`，避免依赖 OLE 的扩展初始化不完整。
   - 条目菜单缺少 `CMF_ITEMMENU`、`CMF_CANRENAME`，未按 Shift 传递 `CMF_EXTENDEDVERBS`；背景菜单直接 `CreateViewObject(IContextMenu)`，而枚举读取器已使用 `IShellView.GetItemObject(SVGIO_BACKGROUND)`。
   - `CMINVOKECOMMANDINFOEX` 未设置 `CMIC_MASK_PTINVOKE` 等标志，`hwnd` 使用前台窗口而不是明确的应用 owner，影响部分扩展的定位与模态行为。
   - 本程序命令目前整体置顶，且包含“打开/复制/剪切/重命名/删除”等与 Shell 重复的项；直接启用会形成两张命令集合的拼接，不符合资源管理器习惯。
   - 原生菜单不属于 Avalonia `ContextMenuSingleton`，需要单独防止重入、双菜单和超时后又弹出降级菜单。

4. **覆盖范围。**
   - 文件列表：详情视图、图标视图、空白处、多选。
   - 磁盘视图：磁盘/目录行和列表空白处；矩形图有自己的应用专属菜单，不混入文件 Shell 菜单。
   - 远程/SFTP/FTP、压缩包、此电脑无具体目录的空白处继续使用 Avalonia 有限菜单。
   - 进程、启动项、网络端点、清理中心等非文件 Shell 目标的应用专属菜单不变。
   - 网页端 `/api/ctxmenu` 继续使用现有枚举/执行链路，不改 HTTP 契约、权限校验和前端。

## 改动文件与模块

- `src/TabTaskExplorer.Platform.Windows/WindowsShellMenuPopup.cs`
  - 修复 PIDL 数组封送、OLE 初始化、Shell flags、调用信息和 owner 窗口。
  - 调整本程序命令为末尾独立分组/子菜单，支持嵌套命令 ID 与生命周期管理。
  - 增加重入保护、活动会话关闭和关键日志。
- `src/TabTaskExplorer.Platform.Windows/WindowsShellContextMenuReader.cs`
  - 同步修正多选 `GetUIObjectOf` 的显式 PIDL 指针构造，消除同类崩溃隐患；不改变现有 3 秒 STA 自愈与超时日志。
- `src/TabTaskExplorer.Kernel/Models/NativeContextMenu.cs`
  - 为请求补充 owner 窗口句柄等必要信息；命令模型保持向后兼容。
- `src/TabTaskExplorer.Kernel/Abstractions/ISystemContextMenuService.cs`
  - 如需要，增加“关闭当前原生菜单”的可选能力；默认实现同步补齐。
- `src/TabTaskExplorer.Platform.Windows/WindowsSystemContextMenuService.cs`
  - 传递 owner 句柄并暴露关闭当前原生菜单能力。
- `src/TabTaskExplorer.App/Views/FileListPanel.axaml.cs`
  - 重新注册 `ContextRequestedEvent` 隧道处理；防止与 Avalonia 菜单同时弹出。
  - 精简重复的本程序命令，保留应用独有动作；原生命令返回后刷新受影响标签。
  - 处理构建中重复右键、超时降级、取消和异常。
- `src/TabTaskExplorer.App/Views/DiskViewPanel.axaml.cs`
  - 为磁盘 `ListBox` 区域接入同一原生菜单服务，复用现有命令动作与日志。
- `src/TabTaskExplorer.App/Views/MainWindow.axaml.cs`
  - 窗口失焦、移动、最小化、关闭时同时关闭当前原生菜单；保留原 Avalonia 单例逻辑。
- `src/TabTaskExplorer.Tests/SystemShellContextMenuTests.cs` 或新增同目录小测试文件
  - 为命令分组、Shift/flags 决策等可纯测逻辑补测试；COM 弹窗仍以真机验证为准。
- `docs/modern-design/implementation/ctxmenu-progress.md`
  - 记录本次原生对齐的验证命令、HTTP/日志和残留限制。

不修改 `Services/Capture/*`、`FileDropPolicy.cs`、`Assets/web/app.css`，不覆盖工作区里其他任务的未提交改动。

## 实施步骤

1. **先修原生会话的稳定性与 Shell 参数。**
   - 用 `AllocHGlobal` 构造 PIDL 指针数组，调用后释放非托管数组；PIDL 本身仍由会话统一释放。
   - `OleInitialize` / `OleUninitialize` 配对，保留失败回退。
   - 条目使用 `CMF_NORMAL | CMF_EXPLORE | CMF_ITEMMENU`，应用支持重命名时加 `CMF_CANRENAME`；Shift 右键追加 `CMF_EXTENDEDVERBS`。
   - 背景菜单改为从 `IShellView.GetItemObject(SVGIO_BACKGROUND)` 取得 `IContextMenu`，与已验证的枚举路径一致。
   - 使用真实 Avalonia 顶层窗口句柄作为命令 owner 和前台激活窗口；保留隐藏消息窗口接收 `WM_INITMENUPOPUP`、`WM_DRAWITEM`、`WM_MEASUREITEM`、`WM_MENUCHAR`。
   - 按 `CMINVOKECOMMANDINFOEX` 结构设置 Unicode、调用点等标志。

2. **调整菜单结构，做到“系统菜单为主体、应用增强不重复”。**
   - 先让 Shell 在位置 0 构建完整菜单，不改变其命令 offset；不在 Shell 构建前往里插本程序项。
   - Shell 项之后追加分隔线和 `TabTaskExplorer` 级联菜单，集中放应用独有命令：
     - 在新标签/本程序打开、复制完整路径、压缩为、解压到、比较所选两项、终端、VS Code、修改权限、永久删除等。
     - 空白处保留返回上一级等应用独有导航；系统已有的刷新、粘贴、新建、排序/查看不重复放置。
   - 多选时增强命令作用于全部目标；无目标或不适用的项禁用而不是消失，保持 Windows 菜单习惯。
   - 本程序命令继续使用 `0x8000` 以上 ID；嵌套子菜单也纳入 `ownMenuIds/ownCommands` 映射，选择后仍走 `ExecuteOwnContextCommand`。
   - 不按 canonical verb 大面积删除系统项，避免破坏命令 offset 和第三方扩展。

3. **重新接入文件列表并消除双菜单。**
   - 在构造函数中以 `RoutingStrategies.Tunnel, handledEventsToo: true` 注册 `OnListContextRequested`。
   - 仅对本机目录/条目拦截；远程、压缩包、此电脑背景直接放行原 Avalonia 菜单。
   - 请求开始时关闭已有 Avalonia 菜单；`e.Handled = true` 必须发生在 Avalonia 的 `ContextMenu` 默认打开之前。
   - 增加 `nativeMenuPending/nativeMenuOpen` 重入保护：构建中再次右键只记录并忽略，不启动第二张菜单。
   - 只有 `MenuShown=false` 时才调用 `OpenFallbackContextMenu`；一旦原生菜单已显示，即使用户取消或命令失败也不再弹自绘菜单。
   - 原生 Shell 命令返回后刷新当前目录及所有同路径标签；异步扩展若稍后完成，继续由现有文件监听/手动刷新兜底。

4. **接入磁盘视图。**
   - 只在磁盘 `ListBox` 及其行模板范围内拦截，通过 `ListBoxItem.DataContext` 获取 `DiskRow`，避免把矩形图菜单替换掉。
   - 复用文件列表的请求构造、屏幕坐标、超时降级和日志模式。
   - 命令执行复用 `DiskViewPanel` 现有打开、复制、剪切、粘贴、重命名、删除、资源管理器定位方法，不重写文件操作。

5. **补齐生命周期与日志。**
   - 原生活动会话使用进程内锁/原子状态保证最多一个；重复请求、构建超时、显示失败、用户取消、本程序命令、Shell 命令和异常均写中文日志。
   - `MainWindow` 的既有失焦/移动/最小化处理先关 Avalonia，再请求关闭原生菜单；`Esc` 和点击外部优先交给 Windows 原生菜单自身处理，不额外挂钩键盘。
   - 不引入全局鼠标钩子、不注入 Explorer、不修改系统右键注册表。

6. **构建、测试和真机对照。**
   - 先运行目标测试与 `dotnet build`；发布前按既有流程执行 `stop.bat`，只停本程序，不强杀 `TabXExplorer64`。
   - 启动最新 `output\TabTaskExplorer.exe`，在临时测试目录中与同一目录的资源管理器并排对照。
   - 使用真实鼠标右键注入或用户协助完成验收；不仅凭 `/api/ctxmenu` 的 JSON 推断原生弹窗正确。

## 验证清单

- [ ] 文件、文件夹、多选、文件夹空白处均只出现一张原生菜单，无“原生 + Avalonia”双层叠加。
- [ ] 与 Explorer 同一目标相比，系统标准项、分组顺序、分隔线、默认粗体、禁用态、勾选/单选、快捷键和子菜单基本一致。
- [ ] WinMerge、TortoiseGit、TortoiseSVN 及其他已注册扩展可见，级联子菜单可展开；连续 10 次右键无崩溃、无枚举/构建超时。
- [ ] 菜单可通过鼠标、键盘方向键、Enter、Esc、点击外部关闭；窗口移动/失焦/最小化后无残留。
- [ ] 在当前 Per-Monitor DPI 下弹出位置正确，不偏移到另一块屏幕或窗口外。
- [ ] 原生“新建文件夹”、复制/剪切/粘贴、重命名/删除等常用命令逐项抽测；执行后标签内容刷新，测试文件只在临时目录产生。
- [ ] 本程序增强组的新标签、复制路径、压缩/解压、比较等动作仍调用原逻辑；多选目标数正确。
- [ ] 磁盘视图行与空白处通过；矩形图、远程、压缩包、此电脑背景和进程等菜单无回归。
- [ ] 网页端 `/api/ctxmenu` 多选 10 次与权限校验不回归（本次不改实现，仅做冒烟）。
- [ ] `ui-YYYY-MM-DD.log` 无未处理异常、崩溃、原生菜单构建失败；超时若出现必须能定位目标和阶段。
- [ ] 清理测试目录、测试标签和外部对话框；更新进度文档并列出未覆盖项。

## 风险与处理

| 风险 | 处理 |
| --- | --- |
| 某些标准动词依赖真正的 `IShellView`，独立隐藏视图下行为不完整 | 背景使用 `IShellView.GetItemObject`；传入真实 owner；抽测重命名、删除、属性。若个别动词仍失败，保留对应应用自有动作并记录具体动词，不宣称 100% 等价。 |
| 第三方扩展 owner-draw / 动态子菜单异常 | 继续转发 `WM_INITMENUPOPUP/WM_DRAWITEM/WM_MEASUREITEM/WM_MENUCHAR`，异常隔离；用 WinMerge/TortoiseGit/SVN 实测。 |
| 多选 PIDL 封送导致 0xC0000005 | 启用前改为显式指针数组，并先跑多选与连续右键；这是阻断级检查。 |
| 慢扩展导致 2.5 秒等待或超时后双菜单 | 重入保护 + `MenuShown` 状态 + 仅未显示时降级；超时日志记录目标与调用方。 |
| 原生主题不跟随应用深浅色 | 明确以 Windows 主题为准；不引入未公开的菜单暗色 Hook。若要求跟随应用主题，则需改回自绘路线，属于另一项视觉需求。 |
| Windows 11 简化版主菜单仍不一致 | 本次交付完整经典菜单；如必须要 Win11 顶层简化菜单，再单独立项做 sparse package / `IExplorerCommand`。 |
| 工作区已有大量其他改动 | 只触碰列出的文件，不执行全仓格式化、不还原他人修改、不提交 Git。 |

## 需要确认的口径

批准本计划即表示同意：**优先恢复 Windows 原生经典菜单，系统 Shell 项为主体，本程序独有功能放入末尾 `TabTaskExplorer` 子菜单；原生菜单跟随 Windows 主题。**

如果你要求的是“连 Windows 11 简化版主菜单也要一模一样”或“必须继续跟随应用自定义主题”，请在批准前指出，这两项需要改用不同的实现范围。
