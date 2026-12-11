# WinRust 功能吸收合并 - 实施计划

## Task 1: 功能覆盖矩阵、来源台账与许可证基线
- **Status**: `completed`
- **Completion Evidence**:
  - TR-1.1：`references/winrust-function-matrix.md` 覆盖全部插件、`common`、`ReShell`、安装/更新/模组，并逐项标注结论、目标与验证状态。
  - TR-1.2：新增 `THIRD-PARTY-NOTICES.md`，含 Lemxy 版权、MIT/Apache-2.0 双许可、来源和修改说明；未复制密钥或真实配置。
  - TR-1.3：`output/build-winrust-baseline.txt.exitcode=0`，构建 0 错误；`output/test-winrust-baseline.txt` 记录 244/244 通过、0 失败。
- **Priority**: high
- **Depends On**: None
- **Description**:
  - 在 `references` 或现有分析文档中建立 WinRust 覆盖矩阵，逐项对应 spec 的模块表、FR-8 和 Argus 既有任务编号。
  - 新增 `THIRD-PARTY-NOTICES.md`，记录 WinRust 版权、MIT/Apache-2.0 双许可、来源路径、修改说明和本项目许可证现状。
  - 对后续直接移植文件统一添加来源标识；检查不复制签名私钥、真实配置和机器特定数据。
  - 保存基线构建与测试结果，确认当前工作区从可构建状态开始。
- **Acceptance Criteria Addressed**: AC-1, AC-8
- **Test Requirements**:
  - `rule` TR-1.1: 覆盖矩阵包含 README 全部插件及 `common`/`ReShell`，每项有且只有“本期实现/已存在/并入 Argus/单独批准/不采用”之一，并链接代码或后续任务；Review 时无空白项。
  - `rule` TR-1.2: 第三方声明含 `Copyright (c) 2026 Lemxy`、MIT/Apache-2.0 来源和修改说明；敏感文件扫描无私钥、真实用户配置。
  - `rule` TR-1.3: 基线 `output\build-winrust-baseline.txt.exitcode=0`；基线测试命令与结果写入完成证据。
- **Notes**: Task 1 时未修改 LICENSE；随后工作区中的 Argus 吸收工作已将整体 LICENSE 更新为 AGPL-3.0，`THIRD-PARTY-NOTICES.md` 已补充 WinRust 双许可与整体 AGPL 发行关系，最终发行仍需做完整许可审查。

## Task 2: 快速运行、安全表达式与命令面板
- **Status**: `completed`
- **Completion Evidence**:
  - 新增表达式/命令/历史模型与面板；`CommandPaletteTests` 36 项通过，覆盖表达式、历史、路径、取消确认与失败保留。
  - 已接入主窗口标题栏按钮和可配置 Ctrl+K；2026-12-11 10:11 实测 `(12+8)*3` 显示 60，截图 `output/winrust-command-palette.png`，日志 `output/winrust-ui-smoke.txt`。
  - 真实程序/URL 启动、`kill` 测试进程和 Web 命令执行未做端到端实测；Web 未提供命令执行入口，因此 TR-2.3 以“无未鉴权入口”满足，TR-2.2 的完整实测部分保留到 Task 9。
- **Priority**: high
- **Depends On**: Task 1
- **Description**:
  - 在 Kernel 新增独立的命令解析/计算/历史模型，避免把表达式和进程启动逻辑写入代码后台。
  - 实现路径、文件夹、URL、本项目页面/动作和 Windows 常用工具搜索；提供文件系统路径补全。
  - 实现安全算术表达式（白名单语法、长度/深度/超时限制），结果可复制；不使用 `DataTable.Compute`、PowerShell `Invoke-Expression` 或脚本执行。
  - `kill <名称>` 只查询并展示匹配进程，确认后复用现有进程结束服务与 PID/启动时间核对。
  - 历史保存到本项目数据目录，支持删除单条/清空；运行失败保留输入并记录中文日志。
  - 增加主界面入口、可配置快捷键和冲突提示；管理员运行仅在用户选择后调用既有提权路径。
- **Acceptance Criteria Addressed**: AC-2, AC-9
- **Test Requirements**:
  - `rule` TR-2.1: 表达式单元测试覆盖四则运算、括号、小数、除零、非法字符、超长/嵌套输入；合法结果正确，非法输入不执行代码。
  - `rule` TR-2.2: 用临时测试程序验证路径/程序/参数启动、历史持久化、失败保留输入和 `kill` 确认；未确认时不结束进程。
  - `rule` TR-2.3: Web 若提供命令执行，必须复用同一内核动作、访问控制和二次确认；未授权请求被拒绝，未提供时不显示可用假入口。
  - `rubric` TR-2.4: 命令面板交互质量；scale 1-5；1=输入卡顿/入口难寻/错误不明，3=可完成但补全和键盘流程不完整，5=键盘可完成全部核心流程、结果分类清晰、错误与空状态完整；threshold >= 4；证据为桌面与 Web 走查。

## Task 3: `/select` 单实例定位、鼠标导航与开发工具入口
- **Status**: `completed`
- **Completion Evidence**:
  - `SelectPathCommandLineTests` 32 项通过；支持 `/select,path`、`/select path`、`/select=path`、资源管理器 `/e,/select,...`、Unicode/空格和旧协议兼容。
  - 2026-12-11 10:12 实测第二实例 PID 19508 转发后退出，主实例 PID 54892 新建父目录标签、登记并滚动到 `选中我-winrust.txt`；日志记录“定位目标已滚动到可见区域”。
  - 鼠标 XButton1/XButton2 与终端/VS Code 菜单已接入并编译；真实鼠标侧键和开发工具启动仍待人工冒烟，故 Task 9 保留该项复核。
- **Priority**: high
- **Depends On**: Task 1
- **Description**:
  - 扩展现有命令行与第二实例消息协议，传递“打开父目录并选中目标”的结构化参数，不只转发原始字符串。
  - 在 MainWindowViewModel/FileTabViewModel 中复用现有标签激活、目录加载、选中和滚动逻辑；重复调用优先复用标签，不新增主窗口。
  - 为文件列表接入鼠标 XButton1/XButton2 后退/前进，复用现有导航历史；压缩包/远程路径无法前进时不重复发请求。
  - 检测 Windows Terminal、`cmd`/PowerShell 和 VS Code 的可用入口；仅在可用时显示“在此处打开终端 / 用 VS Code 打开”，参数正确转义。
- **Acceptance Criteria Addressed**: AC-3, AC-8
- **Test Requirements**:
  - `rule` TR-3.1: 参数解析测试覆盖 `/select,path`、`/select path`、带空格路径、不存在路径和文件夹目标；非法/不存在目标有明确反馈。
  - `rule` TR-3.2: 实测已有标签和新标签两种场景均选中目标；第二实例转发后进程数不增加，任务栏不新增第二个窗口按钮。
  - `rule` TR-3.3: 鼠标后退/前进与 Alt+Left/Right 行为一致；无历史时不影响其他鼠标功能。
  - `rule` TR-3.4: 终端/VS Code 未安装时无死按钮；安装检测和启动参数测试通过，不通过 `cmd /c` 拼接不可信路径。

## Task 4: 启动项最近启动耗时与保守匹配
- **Status**: `completed`
- **Completion Evidence**:
  - `StartupImpactTests` 29 项通过；启动事件 XML 解析、单位、排序、唯一/歧义/无匹配覆盖；与 StartupTests/TabContractTests 合并 37 项通过。
  - 已注册平台提供器并接入桌面启动项详情与 Web 只读文本；无权限显示真实原因。
  - 当前普通权限读取目标事件通道返回 `UnauthorizedAccessException (0x80070005)`，实机事件查看器对照待有权限环境补验。
- **Priority**: medium
- **Depends On**: Task 1
- **Description**:
  - 在 Windows 平台层读取 `Microsoft-Windows-Diagnostics-Performance/Operational` 中与启动性能相关的事件，提取事件时间、名称、发布者、耗时和降级字段；读取失败返回明确原因。
  - 在 Kernel 定义启动影响数据模型与匹配器，按可执行文件名、命令行、计划任务路径分级匹配；不唯一时标记“可能对应”。
  - 扩展启动项详情/列（按现有列配置能力），无数据时显示“无记录/需要权限/日志不可用”，不写 0。
  - Web 端只读展示同一数据；不改变现有启用/禁用实现。
- **Acceptance Criteria Addressed**: AC-4, AC-9
- **Test Requirements**:
  - `rule` TR-4.1: 使用脱敏构造事件样本测试 XML/事件属性解析、单位换算、时间排序和匹配分级；重名或路径不足时返回可能匹配而非确定关联。
  - `rule` TR-4.2: 实机至少抽取一项与事件查看器核对；无事件日志/权限时界面显示真实原因，启动项启停回归通过。
  - `rule` TR-4.3: 事件读取为后台执行且限频，不阻塞启动项列表；重复刷新不创建累积事件订阅。

## Task 5: 基于现有磁盘快照的矩形图
- **Status**: `completed`
- **Completion Evidence**:
  - `TreemapLayoutTests` 13 项、`TreemapViewModelTests` 4 项及磁盘扫描回归通过。
  - 已接入列表/矩形图切换、下钻/返回/F5、悬停和右键；2026-12-11 10:58–11:12 桌面实测显示“当前层合计 865.40/865.47 GB，显示 2 个矩形”，截图 `output/winrust-disk-treemap.png`。
  - 大量文件、混合 DPI、远程/压缩包路径的真实交互仍待压力和人工走查；Web 端按批准建议未做下钻右键。
- **Priority**: high
- **Depends On**: Task 1
- **Description**:
  - 在 Kernel 或 App 服务中定义轻量 Treemap 节点和 Squarify 布局算法，限制最多约 300 个可见项目并聚合“其他”，保留完整路径、大小、目录标志。
  - 从 `DiskScanService` 当前快照按目录生成子树，不创建第二套全盘扫描；复用扫描进度、取消和失效状态。
  - 在 DiskViewPanel 增加列表/矩形图切换、画布绘制、悬停提示、点击下钻、返回、F5 和现有右键菜单；适配 DPI/控件尺寸变化。
  - 空目录、无权限、扫描中、快照过期、远程/压缩包不支持时显示明确状态；Web 复用聚合结果，先提供只读矩形图与路径/大小详情。
- **Acceptance Criteria Addressed**: AC-5, AC-9, AC-10
- **Test Requirements**:
  - `rule` TR-5.1: 布局单元测试覆盖空集合、零大小、单项、多项、极宽/极窄区域；矩形面积总和与输入有效面积一致（允许浮点误差），节点不重叠且在边界内。
  - `rule` TR-5.2: 构造目录的文件大小与节点映射测试通过；“其他”聚合不丢失总大小，下钻/返回路径正确。
  - `rule` TR-5.3: 实测至少一个本地测试目录：矩形图与现有列表大小抽样一致，右键打开/复制路径可用，刷新与尺寸变化不崩溃。
  - `rubric` TR-5.4: 可视化可用性与性能；scale 1-5；1=无法识别/经常误点/大数据卡死，3=基本可下钻但标签和反馈粗糙，5=面积与层级清晰、悬停/键盘/右键完整、缩放流畅且节点有上限；threshold >= 4。

## Task 6: 可恢复、可取消的安全清理中心
- **Status**: `completed`
- **Completion Evidence**:
  - `Cleanup` 相关 12 项测试通过：隔离、索引、SHA-256、恢复、冲突、篡改、未确认/未到期不清空、取消、容量与路径安全；`WebCleanupScanTests` 17 项通过，确认 Web 只有只读扫描且写动作/路由 404。
  - 桌面清理中心已接入命令面板；2026-12-11 11:12 实际打开并完成默认规则扫描：428 目录、586 文件、19 项约 633 MB，仅读取未删除，截图 `output/winrust-cleanup-center.png`。
  - 跨卷、磁盘写满、索引多进程并发和真实桌面恢复/清空尚未做端到端实测；Web 不提供写操作。
- **Priority**: high
- **Depends On**: Task 1
- **Description**:
  - 定义清理规则模型：根路径、匹配条件、最低未修改天数、风险级别、是否默认建议、是否需要管理员；首期限于用户临时文件、本程序旧日志/缓存和明确可重建的开发工具缓存。
  - 实现后台扫描：文件大小/最后写入时间/占用检测、重解析点识别、根目录边界检查、最近文件与源码/文档保护；结果按规则和分组展示。
  - 实现隔离区：同卷移动优先，跨卷复制并校验后删除原文件；索引保存原路径、隔离路径、大小、哈希、时间和状态；默认 30 天保留，清空需单独确认。
  - 实现取消、部分失败、占用跳过、进度、恢复和索引损坏隔离；接入现有任务中心与中文日志。
  - Web 端默认只提供扫描结果；清理/恢复/清空必须复用访问控制、危险动作确认和审计日志。
- **Acceptance Criteria Addressed**: AC-6, AC-9, AC-10
- **Test Requirements**:
  - `rule` TR-6.1: 路径安全单元测试覆盖 `..`、junction/symlink、根目录、文档/下载/桌面/源码项目、最近修改文件和不存在路径；任何越界项均不可删除。
  - `rule` TR-6.2: 用临时目录验证扫描只选中预期旧文件；清理后原位置消失、隔离区文件与哈希一致、索引可恢复；恢复后原文件内容一致。
  - `rule` TR-6.3: 模拟占用、跨卷、取消和索引损坏：失败项保留或可恢复，任务状态真实，不出现“成功”假报；清空需二次确认。
  - `rule` TR-6.4: Web 未授权/未确认写请求被拒绝；桌面与网页日志均记录来源、数量、字节数、成功/失败/取消。
  - `rubric` TR-6.5: 清理可理解性；scale 1-5；1=风险与路径不清或误删无挽回，3=可扫描清理但缺少分组/恢复说明，5=每项来源/风险/大小清晰、默认选择保守、恢复入口明显、进度与失败原因完整；threshold >= 4。

## Task 7: 图片 EXIF 方向与预览回归
- **Status**: `completed`
- **Completion Evidence**:
  - `ImageOrientationTests` 28 项及媒体相关测试合计 75 项通过；真实 Skia/Avalonia 无窗口探针验证方向 1–4 为 60×40、5–8 为 40×60，矩阵与 Fit 正确，原文件 SHA-256 不变。
  - 主查看器、缩略图和 QuickLook 已接入；真实桌面视觉、损坏 EXIF 与空格/Esc/方向键仍待人工回归，Web 方向未改。
- **Priority**: medium
- **Depends On**: Task 1
- **Description**:
  - 在平台图像解码前读取 EXIF Orientation，定义 1–8 到旋转/翻转的映射；无法读取或损坏时按正常方向降级并记录限频日志。
  - 将自动方向应用到图片显示位图或渲染变换，保证与现有缩放、平移、手动旋转共存；不修改原文件。
  - 核对空格 QuickLook、Esc 关闭、左右切换同目录图片及 Web 图片方向；必要时让 Web 使用同一规范化后的图像信息。
- **Acceptance Criteria Addressed**: AC-7, AC-8
- **Test Requirements**:
  - `rule` TR-7.1: 方向映射单元测试覆盖 1–8 和缺失/非法值；组合后的宽高交换正确。
  - `rule` TR-7.2: 使用 Orientation=1/3/6/8 与损坏 EXIF 样例打开，截图或像素尺寸符合预期；打开前后原文件 SHA-256 不变。
  - `rule` TR-7.3: 空格预览、Esc、方向键切换和缩放回归通过；Web 端同一样例无颠倒/镜像。

## Task 8: 双端入口、设置、快捷键与日志整合
- **Status**: `completed`
- **Completion Evidence**:
  - Ctrl+K 加入快捷键目录、默认值和旧配置一次性迁移；矩形图偏好加入 `AppSettings`；启动影响与 Web 只读清理接入现有 Web 模型。
  - 新窗口均使用 `ShowInTaskbar=false` + `WindowHostStyler.MakeAuxiliary`，命令面板/清理中心日志确认工具窗口和 Owner。
  - `node --check` 通过 Web 脚本；旧配置加载由全量测试和实际启动验证。Web 清理写入口不存在，不显示删除/恢复按钮。
- **Priority**: medium
- **Depends On**: Task 2, Task 3, Task 4, Task 5, Task 6, Task 7
- **Description**:
  - 将新入口整合到现有工具栏/命令面板/设置中心/任务中心，不新增独立设置窗口或第二套配置文件。
  - 统一桌面与 Web 的动作名称、权限判定、加载/空/错/无权限/取消状态和危险操作确认。
  - 将运行历史、清理保留天数、矩形图偏好、快捷键等加入现有 `AppSettings` 并保证旧配置升级默认值安全。
  - 补齐中文日志、敏感信息脱敏和快捷键冲突提示；更新用户文档中的功能入口和边界。
- **Acceptance Criteria Addressed**: AC-1, AC-2, AC-4, AC-5, AC-6, AC-9
- **Test Requirements**:
  - `rule` TR-8.1: 旧 `settings.json` 可直接加载，新增默认值不改变既有文件视图、截图和安全设置；重复保存/升级不丢配置。
  - `rule` TR-8.2: 每个新动作在桌面与 Web 的可见性和权限一致；不支持的平台/远程路径有明确原因，无假数据或死按钮。
  - `rubric` TR-8.3: 双端一致性与视觉质量；scale 1-5；按 AC-9 锚点评分，threshold >= 4；证据为同一测试数据下的桌面/Web 截图和操作对照。

## Task 9: 全量构建、测试、性能与回归验收
- **Status**: `blocked`
- **Description**:
  - 构建与自动化测试已通过：`output/build-winrust-integrate5.txt` exit=0；全量测试曾记录 463/463 通过，后续新增 Web 清理测试 17 项，最终完整 `dotnet test` 命令 exit=0。
  - 已实测：命令面板计算、`/select` 单实例定位、磁盘矩形图、清理中心真实只读扫描。
  - 待完成：真实程序/URL 与 `kill` 端到端、鼠标侧键和终端/VS Code、启动事件权限对照、跨卷/写满清理、EXIF 桌面视觉与快捷键、Web 图片方向、混合 DPI/大文件性能。
  - 当前工作区同时存在 Argus 进程/性能模块的并行未提交修改（`git status` 约 142 项），交付审查需区分本轮 WinRust 文件与并行改动；未提交 Git。
- **Blocked By**: 启动事件日志普通权限读取被拒（0x80070005）；桌面实例多次被并行 Web/Argus 测试关闭，无法稳定完成全部人工交互；当前没有第二卷、混合 DPI 和完整 Web 图片测试环境。
- **Unblock Condition**: 在有事件日志读取权限的会话中核对启动事件；暂停其他 UI 自动化后完成命令运行/kill、鼠标侧键、终端/VS Code、EXIF 快捷键回归；准备第二卷与混合 DPI 环境后补跨卷和性能验证。
- **Priority**: high
- **Depends On**: Task 8
- **Description**:
  - 执行解决方案构建、全部 xUnit、新增测试和核心功能冒烟；记录 exit code 与日志路径。
  - 构造大量命令/启动项/文件节点和清理测试树，验证搜索限流、Treemap 节点上限、后台扫描、取消与内存稳定。
  - 回归文件、压缩、搜索、进程、启动项、磁盘、图片、截图、单实例和任务栏行为；确认没有新增顶层任务栏按钮。
  - 汇总未验证的 Linux/macOS、Web、远程路径和权限场景，明确剩余边界。
- **Acceptance Criteria Addressed**: AC-8, AC-10
- **Test Requirements**:
  - `rule` TR-9.1: `dotnet build TabTaskExplorer.sln` 与 `dotnet test TabTaskExplorer.sln` 均 exit=0；既有测试无回归，新增测试全部通过。
  - `rule` TR-9.2: 核心冒烟清单逐项通过；发现的问题均修复或记录为经用户接受的限制；无未处理异常和新增严重错误日志。
  - `rubric` TR-9.3: 性能与资源控制；按 AC-10 的 1-5 锚点评分，threshold >= 4；证据为构造数据计时、取消响应、内存/句柄观察。
  - `rubric` TR-9.4: 交付完整性与可诊断性；scale 1-5；1=缺少日志/证据/边界，3=主要功能有记录但少量失败路径不可诊断，5=成功/失败/取消均有中文日志、证据可复现、边界和平台差异清楚；threshold >= 4。
