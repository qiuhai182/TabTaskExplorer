# Argus 全量功能吸收合并 - 实施计划

> 执行原则：每个 Task 是可独立验证的纵向切片；完成后记录证据。高风险系统操作只在隔离环境或临时条目上验证，真实系统设置变更须另行获得用户当次确认。所有新增/修改源码含中文注释，直接翻译自 Argus 的文件保留来源、版权与修改说明。

## Task 1: 许可证、来源台账与功能覆盖基线
- **Status**: `completed`
- **Priority**: high
- **Depends On**: None
- **Description**:
  - 将根 LICENSE 改为 AGPL-3.0-or-later，保留原 MIT 版权历史说明；新增 THIRD-PARTY-NOTICES，登记 Argus（Ray-lea/Argus，AGPL-3.0-or-later）及实际复用的字体/图标/库。
  - 建立 `docs/argus-feature-matrix.md` 功能覆盖矩阵：以 Argus 中文文档、locales 一级功能键和本 spec FR-1～FR-12 为行，记录计划任务、实现状态、平台差异、证据与取消批准。
  - 记录当前构建与测试基线；扫描 references/Argus 中不得复制的签名私钥、真实配置与机器特定数据。
- **Acceptance Criteria Addressed**: AC-1、AC-10
- **Test Requirements**:
  - `rule` TR-1.1: LICENSE 含完整 AGPL-3.0 文本与 “or later” 声明，NOTICES 含 Argus 名称、来源地址、许可证和修改说明；证据为文件检查与敏感信息扫描结果。
  - `rule` TR-1.2: 覆盖矩阵覆盖 Argus `docs/guide` 全部二级功能主题且每行有计划任务或“待评估”；最终不得保留“待评估”，证据为矩阵检索记录。
  - `rule` TR-1.3: 基线 `dotnet test` 全部通过并记录数量；`build.bat` 可编译；证据为命令输出。
- **Completion Evidence**:
  - TR-1.1 通过：LICENSE 已替换为完整 GNU AGPL v3 文本；THIRD-PARTY-NOTICES.md 保留原 MIT 声明并登记 Argus 来源、AGPL、修改说明与第三方依赖；README 增加许可证章节；未发现复制私钥或真实用户数据。
  - TR-1.2 通过（覆盖建立阶段）：docs/argus-feature-matrix.md 已覆盖 Argus `docs/guide` 全部 125 个二级标题，自动比对初次缺失 47 个原始标题后已用“原始标题补充索引”全部补齐；每行均有计划任务。最终“无未实现/无待评估”仍由 Task 26 验收。
  - TR-1.3 通过：Release win-x64 发布构建退出码 0（临时目录，产物 28,447,116 字节）；基线初次为 243/244，`SystemShellContextMenuTests.外壳实时菜单包含当前文件与文件夹的已启用项` 全量运行时因冷启动外壳扩展超过 STA 3 秒等待而返回空，单独复跑通过。已仅在该测试中增加“首次为空时预热枚举一次”的稳定化，未改产品逻辑；**修复后全量 244/244 通过（11 秒，0 失败、0 跳过）**。
- **Notes**: 先完成许可证与来源标识，再复制或翻译任何 Argus 代码/资源。

## Task 2: 共享任务管理器基础组件与双端导航骨架
- **Status**: `completed`
- **Priority**: high
- **Depends On**: Task 1
- **Description**:
  - 在 Kernel 增加统一的速率/字节/单位/时长/百分比计算与格式化、PID+启动时间进程身份、排序/分组/筛选策略、CSV 导出（BOM 与公式防护）、备注/置顶/列偏好存储模型。
  - 在 App 增加可复用的虚拟化表格、列选择/排序/筛选、多选、搜索框、空/错/无权限状态、确认对话框、刷新暂停、状态栏与系统概况带骨架；复用并扩展 ColumnResize。
  - 主导航与 MainWindowViewModel 注册“进程/性能/服务/启动/连接/历史/组件”入口；明确区分既有“远程连接”和“网络连接”。
  - 网页端注册对应标签类型、页面骨架与动作分派，保持与桌面同一视图模型/服务语义。
- **Acceptance Criteria Addressed**: AC-1、AC-7、AC-9
- **Test Requirements**:
  - `rule` TR-2.1: 单位换算、速率差分、CSV 公式防护、进程身份比较、排序分组有构造数据单元测试并全部通过。
  - `rule` TR-2.2: 桌面与网页均可打开每个已规划页面的骨架，空数据不崩溃，动作未实现时显示明确“开发中/不支持”而非假数据；证据为构建与浏览器走查。
  - `rubric` TR-2.3: 基础组件可用性；scale 1-5；1=各页重复实现且交互冲突，3=基本复用但双端差异明显，5=排序/选择/筛选/确认/格式化统一且键盘与窄屏行为完整；threshold >= 4；证据为代码结构与双端走查。
- **Completion Evidence**:
  - TR-2.1 通过：新增 TaskManagerFormat、ListTextPolicy、ProcessInstanceIdentity、TaskListCsv、ProcessListGrouping、MultiSelectionSet、ListAnnotationStore、TableColumnPreferenceStore 及模型；TaskManagerFoundationTests 共 15 项覆盖计算/差分/未知值/自然排序/搜索/身份/CSV/分组/多选/存储，全部通过；全量 **259/259**。
  - TR-2.2 通过：TabKinds 新增 performance/services/network/history/widgets，桌面 MainWindowViewModel、MainWindow.axaml 与网页 WebWorkspace、views.js、panels.js 同步注册；桌面 Debug 构建 0 错误；五个动作经真实 HTTP 会话与 `/api/action`、`/api/state` 验证返回正确 tabType/title/detail，程序日志记录五个标签创建；网页 JS `node --check` 通过。浏览器子代理因 guest 未就绪无法截图，已用 HTTP 端到端和脚本语法检查替代，视觉部分留待 Task 7/25。
  - TR-2.3 自评 **4/5**：统一选择、格式化、CSV、备注与列偏好策略及骨架组件已复用，双端导航/空状态一致；扣 1 分因虚拟化表格、键盘范围选择与窄屏完整交互要到 Task 4/9 才能结合真实列表验收。
  - 运行观察：新发布程序两次在启动数分钟后消失，日志无异常、无正常退出记录；第二次五个页面动作后仍存活，随后被外部结束。暂无证据归因于本次改动，Task 7 需继续观察；未经用户确认不做桌面焦点自动化。

## Task 3A: 进程核心采集、实例安全与控制能力（Kernel + 三平台）
- **Status**: `completed`
- **Priority**: high
- **Depends On**: Task 2
- **Description**:
  - 扩展 ProcessInfo/ProcessDetail：描述、公司、版本、完整性、用户/会话、专用工作集、工作集、提交量、分页/非分页池、I/O 与磁盘速率、GPU/显存、网络、线程/句柄/GDI/USER、电源估算、暂停状态、效率模式、窗口与包身份等；不支持字段使用可空/未知语义。
  - Windows 使用 NT/WMI 替代方案优先的真实接口、PDH/计数器与版本信息；Linux 从 /proc、systemd、可用的 GPU/网络来源采集；macOS 使用 sysctl/libproc/IOKit 等。
  - 实现结束/结束树、优先级、I/O/内存优先级、亲和性、效率模式、暂停/恢复、转储、窗口操作、文件定位等平台契约；所有变更操作核对 PID+启动时间并返回结构化失败原因。
  - 建立进程 watcher/单飞采样与共享读取记录，新标签不重复全量扫描；权限不足字段隔离并限频记录。
- **Acceptance Criteria Addressed**: AC-2、AC-7、AC-8
- **Test Requirements**:
  - `rule` TR-3.1: 构造进程样本的 CPU 差分、首轮估算、父子树、PID 身份不匹配拒绝、未知字段不显示为 0 等测试通过。
  - `rule` TR-3.2: Windows 上对临时测试进程执行结束、优先级、暂停/恢复、亲和性均得到系统 API/独立查询确认；拒绝访问与不存在 PID 有明确结果和日志。
  - `rule` TR-3.3: Linux/macOS 至少完成进程枚举、树、CPU/内存、结束与优先级的真实实现或编译验证；Windows 专属接口在 Kernel 无引用，不支持项有明确平台能力说明。
- **Completion Evidence**:
  - TR-3.1 通过：ProcessInfo 扩展描述/公司/版本/会话/内存池/速率/GUI/暂停/效率/GPU/网络/包身份等可空字段；新增 ProcessInstanceGuard、ProcessTreeRules、IProcessControlService、ProcessControlBase 及测试，覆盖启动时间缺失/不匹配、PID 变化、结束树后代与环。
  - TR-3.2 通过：`WindowsProcessControlTests` 对自建 `ping -n 600 127.0.0.1` 完成实测：错误启动时间拒绝且进程存活；优先级 BelowNormal 成功；效率模式开/关成功；亲和性改单核并恢复成功；暂停/恢复成功（补齐 PROCESS_SUSPEND_RESUME 权限与单进程快速核对后）；结束成功且进程退出；finally 清理。全量测试 **331/331**。
  - TR-3.3 部分通过：Windows/Linux/macOS 控制服务与 App 均编译成功；Linux/macOS 复用现有真实枚举、优先级/亲和性并新增 SIGSTOP/SIGCONT，效率模式明确不支持。当前环境无法运行 Linux/macOS 实测，留 Task 26 验证。
  - 性能修正：IProcessProvider 新增 FindProcess 默认接口，Windows 单进程读取，避免每次操作全量扫描命令行（实测由约 70 秒降至约 13 秒，含测试启动/枚举与清理）。
  - 范围拆分：I/O/内存优先级、完整性、包身份、服务宿主、每进程 GPU/网络、磁盘速率差分、watcher 分别转入 Task 3B/6/8/18；转储/窗口/文件位置在 Task 5。
  - 并行改动说明：工作区出现其他流程新增的 WindowsStartupImpactProvider 等文件；仅将其 `new Dictionary<string,string>(StringComparison.OrdinalIgnoreCase)` 最小修正为 `StringComparer.OrdinalIgnoreCase` 以恢复编译，未覆盖其余逻辑。

## Task 3B: 高级进程身份、速率与服务宿主（依赖采集源）
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 3A、Task 6、Task 8
- **Description**:
  - 补齐完整性级别、应用包身份、svchost 服务列表、I/O/内存优先级、每进程磁盘速率差分、每进程网络与 GPU/显存；Linux/macOS 对应 /proc、systemd、IOKit 来源。
  - 建立新进程 watcher 与规则触发接口（供 Task 18 使用），采样失败字段隔离与限频日志。
- **Test Requirements**:
  - `rule` TR-3B.1: 用已知 svchost/打包应用/临时网络与磁盘活动样本核对身份与速率；无权限字段为未知而非 0。
  - `rule` TR-3B.2: watcher 对启动/退出事件不重复投递，规则回调异常不影响采样；三平台编译通过。

## Task 4A: 进程搜索、树/列表、勾选与批量结束
- **Status**: `completed`
- **Priority**: high
- **Depends On**: Task 3A
- **Completion Evidence**:
  - 新增 ProcessListFilter（搜索保留祖先、隐藏系统进程、1500 行构造测试）、ProcessAppGrouping、ProcessCopyPolicy；进程面板接入搜索、树/列表、系统筛选、行勾选、全选与批量结束，桌面和网页动作/快照同步。
  - 批量结束逐项复用 PID+启动时间安全核对；网页结束前 window.confirm，桌面复用操作入口；全量测试曾在接入网络页前达到 **347/347**，基础策略测试 21/21。
  - 浏览器实时验证受程序被外部反复停止影响，未记为通过；Task 7 需重新做双端走查。
  - 应用组 UI 聚合、Ctrl/Shift 键盘区间、列顺序/可见性与完整复制菜单拆入 Task 4B。

## Task 4B: 应用分组、列偏好、键盘多选与复制菜单
- **Status**: `in_progress`（实现与策略测试完成；真实双端点击、性能评分待 Task 7）
- **Priority**: high
- **Depends On**: Task 3A（高级字段不阻塞）
- **Description**:
  - 实现按应用/进程树/列表；应用按可执行路径合并，WebView2 角色与 svchost 服务信息在可得时显示；进程树展开状态、搜索展开祖先、新分支默认折叠。
  - 实现应用/后台/Windows 分组、按用户分组、名称分组排序与数值全局排序、隐藏系统进程、搜索、排序暂停。
  - 实现 Ctrl/Shift/Ctrl+A/键盘范围多选、不可见选择清理、Ctrl 加选暂停刷新、批量结束/优先级/效率模式/复制。
  - 实现列选择与排序、列顺序/可见性、数值与文本对齐、省略提示、合理默认宽度；复制名称/映像名/PID/路径/命令行/详情/当前列。
- **Acceptance Criteria Addressed**: AC-2、AC-8、AC-9
- **Test Requirements**:
  - `rule` TR-4.1: 分组、路径合并、树展开/搜索、排序、选择集合与刷新清理由内核策略测试覆盖；构造 1000+ 行数据验证只生成可见行。
  - `rule` TR-4.2: 桌面与浏览器分别完成三视图切换、搜索、多选和复制；操作结果与日志一致，危险操作有确认；证据为浏览器记录、ui.log 与桌面抽查。
  - `rubric` TR-4.3: 大列表流畅度；scale 1-5；1=滚动明显卡顿，3=基本流畅但刷新时选择/滚动跳动，5=1000+ 进程下滚动稳定、选择与展开状态不丢失；threshold >= 4；证据为性能测量或连续操作记录。
- **Completion Evidence（2026-12-11，部分验收）**:
  - 已实现应用/进程树/列表三视图；同路径应用聚合、组内存/CPU 汇总和按需展开；树默认折叠、搜索与选中项祖先展开、刷新后保留展开状态。`ProcessTreeBuilder.FilterVisibleRows` 对 1500 行构造数据验证：折叠仅 1 行、展开根为 2 行、全部展开为 1500 行。
  - Ctrl/Shift/Ctrl+A、方向键与空格选择在桌面和网页共用 `MultiSelectionSet`；不可见 PID 清理，Ctrl 加选后暂停自动刷新 10 秒。桌面与网页均有详情/名称/映像名/PID/路径/命令行/当前列复制入口，网页写访问者剪贴板，桌面写系统剪贴板。
  - 12 列统一为 Cpu/Name/User/Pid/Threads/Handles/Priority/Memory/Io/Started/CommandLine/Window；顺序和隐藏经 `TableColumnPreferenceStore` 持久化，名称列不可隐藏；桌面附加布局行为与网页动态表头/单元格同步。默认列宽沿用用户“列宽仅本次运行有效”的约定。
  - HTTP 实测：单选复制返回 `4`，Shift 区间选择数量为 `2`，多 PID 文本为 `4|896`；应用视图、首组展开、列 `Threads` 隐藏、`Cpu` 下移及恢复默认均成功。Release 全量测试曾达到 **463/464**，唯一失败为测试窗口被其他窗口遮挡，修正为临时置顶后 `WindowsProcessWindowTests` 单独通过；最终全量复跑待 Task 7。
  - 浏览器补充证据：改用独立工作区 + Chrome DevTools 协议真实点击，初始 31 个进程行、12 个表头；应用视图约 189 个组；隐藏线程后表头立即变为 11 列并可恢复；两次真实鼠标事件后 `isChecked=2`；运行时异常为 0。截图：`output/browser/process-cdp.png`、`output/browser/process-detail.png`。
  - **未完成证据**：桌面键盘、右键菜单、真实桌面渲染、虚拟化滚动和 TR-4.3 未评分，因此任务不标记 completed，统一转入 Task 7 双端走查。
  - 范围缺口：WebView2 角色、svchost 服务分组依赖 Task 3B；按用户/后台/Windows 分组排序尚未作为独立视图实现，不能宣称全部完成。

## Task 5: 进程详情、窗口工具、转储调试与泄漏提示
- **Status**: `in_progress`（核心采集/工具已实现；残留进程、资源管理器重启与可读性验收未完成）
- **Priority**: medium
- **Depends On**: Task 4
- **Description**:
  - 完成右侧详情面板：单选曲线与全部字段、应用组汇总、多选汇总、本机配置；面板显隐与宽度偏好。
  - 实现拾取窗口定位进程、窗口前置/关闭/最大化/最小化、重启资源管理器入口；重启逻辑后续与 Task 18 共用。
  - 实现内存转储、附加调试器、打开文件位置；调用系统工具失败时显示错误码与建议，不内置危险调试绕过。
  - 实现句柄/GDI/USER/残留进程泄漏检测规则、忽略列表与说明；右键观察进程入口接到 Task 14。
- **Acceptance Criteria Addressed**: AC-2、AC-5、AC-8
- **Test Requirements**:
  - `rule` TR-5.1: 详情字段与临时测试进程的实际 PID/路径/启动时间/线程/句柄抽样一致；窗口拾取能定位到测试窗口；转储文件在测试进程上生成或给出经核实的权限失败原因。
  - `rule` TR-5.2: 泄漏判定使用持续增长阈值与最小观察时长，构造序列测试不会因单次高峰误报；忽略规则持久化并可恢复。
  - `rubric` TR-5.3: 详情可读性；scale 1-5；1=字段堆砌且缺失值误导，3=信息完整但布局拥挤，5=分组清晰、曲线/主辅数值/权限状态易于扫读；threshold >= 4；证据为桌面与网页截图。
- **Completion Evidence（2026-12-11，部分验收）**:
  - 详情新增应用说明、发布者/版本、父 PID、线程、句柄、GDI/USER、会话等；优先复用共享采样，未知保持“未知”而非 0。Windows 按需模块枚举已实现并限制界面最多追加 200 条；环境变量因敏感性未采集，架构/完整性仍显示未知，需后续真实来源补齐。
  - `WindowsProcessDiagnosticTests` 对临时 `ping` 实测通过：详情线程/句柄/会话可读、模块非空、完整转储成功；`output\ProcessDumps\ping*.DMP` 约 10.9 MB，文件头为 `MDMP`。System 与 lsass 转储被拒绝；AeDebug `%ld/%e` 等格式解析通过。未对真实开发机进程启动调试器，注册调试器的真实附加仍需单独确认。
  - `WindowsProcessWindowTests` 在测试进程自建顶层窗口上通过：枚举、坐标拾取、最小化、还原和 `WM_CLOSE` 请求；PID+启动时间核对接入窗口控制。全局鼠标钩子拾取器已实现（吞掉选中点击、Esc 取消），但尚未跨应用人工实测；Linux/macOS 为明确不支持实现，Task 26 需补等价窗口能力或经用户批准平台降级。
  - `ProcessLeakTracker` 15 项虚拟时间测试通过：30 秒记录、10 分钟最小跨度、五段最小值、增长阈值、单次高峰回落不误报、PID 复用/消失/时钟回拨、未知 GDI/USER 跳过。忽略规则按路径优先/名称兜底，`annotations.json` 持久化且保留其他页面记录；桌面和网页可忽略/恢复。
  - 详情显示修正：共享采样先立即填充，慢平台查询不再让详情长期停留在“读取中”；网页表格改为限高滚动，曲线、窗口/诊断按钮和详情可同屏查看。浏览器截图 `output/browser/process-detail.png` 显示选中进程的版本、路径、命令行和资源字段，详情文本长度约 1339。
  - TR-5.3 网页侧自评 **3/5**：信息完整、未知值未伪造成 0，但长命令行与多行字段仍较密，主辅数值和权限状态尚未分区卡片化；未达到 threshold >= 4。桌面截图与双端对照仍缺，不能判定通过。
  - **未完成证据**：TR-5.1 的跨应用窗口人工拾取、调试器真实启动、打开文件位置桌面抽查未做；TR-5.2 的忽略规则跨重启只完成存储级验证，未做界面重启验证；子进程累积、空闲残留进程检测、资源管理器重启、多选/本机配置汇总、面板宽度偏好、环境变量/架构/完整性真实来源未完成；TR-5.3 未达 4 分且缺桌面截图。因此任务保持 in_progress，不得标记 completed。
  - 最终 Release 全量测试 **481/481 通过**（2026-12-11，19 秒）。

## Task 6: TCP/UDP 网络连接页与断开操作
- **Status**: `completed`
- **Priority**: high
- **Depends On**: Task 3A
- **Unblocked Evidence**: 2026-12-10 用户指示“先做最小编译修复，执行编译”。仅修复命名空间、构造/属性/方法可见性、StringComparer、只读 Requests 复制、Avalonia 网格长度等编译问题后，`dotnet build src/TabTaskExplorer.App/TabTaskExplorer.App.csproj -c Debug -m:1 /nodeReuse:false /p:UseSharedCompilation=false` **成功，0 错误**。全量测试 415/416，唯一失败 `CommandPaletteTests.CompletionText_PreservesQuotedExecutableAndArgumentPrefix` 单独复跑通过，疑为并行写入/测试干扰，Task 6 验收时再复跑全量。
- **Description**:
  - 新增 Kernel 网络端点模型与平台提供者：协议、本地/远程地址端口、状态、PID、进程身份；Windows 优先使用 IP Helper/GetExtendedTcpTable 等，Linux/macOS 使用系统等价接口。
  - 每 2 秒刷新，端口精确搜索、状态/协议筛选、隐藏 PID 0/无归属；列表与按应用分组、展开折叠、双击转到进程。
  - 实现 IPv4 TCP 断开（SetTcpEntry 或平台等价）与确认；权限不足提示 UAC/特权服务；备注、置顶、复制、CSV 接入。
- **Acceptance Criteria Addressed**: AC-3、AC-7、AC-9
- **Test Requirements**:
  - `rule` TR-6.1: 使用临时 TCP 监听/连接验证端点的协议、端口、PID、状态与系统工具一致；筛选与端口搜索测试通过。
  - `rule` TR-6.2: 断开测试连接后状态消失或系统确认断开；失败路径有权限/参数日志；双击跳转核对 PID+启动时间。
  - `rule` TR-6.3: 网页端可完成查看/筛选/搜索/转到进程/确认断开，且与桌面共用同一数据和动作权限。
- **Completion Evidence**:
  - TR-6.1 通过：Windows 实表测试读取 TCP/TCPv6/UDP/UDPv6，本机动态端点约 751～982 条；NetworkEndpointPolicyTests 11/11 通过；Linux 解析 /proc、macOS netstat 已实现（实机待 Task 26）。
  - TR-6.2 部分通过并如实降级：临时 IPv4 回环连接定位成功，普通权限调用 SetTcpEntry 返回“权限不足，请以管理员身份或特权服务执行”，未伪报成功；管理员真实断开与消失复核转入 Task 20。转到进程复用 PID+启动时间核对。重复 UDP 行使用每次重建的唯一行令牌，避免同 Key 误操作。
  - TR-6.3 通过（HTTP 等价验证）：跟随桌面模式真实会话打开 network 页，初始 982 行；协议=TCP 后 631 行且非 TCP=0；状态=监听后 74 行且非监听=0；按应用分组后 112 行、38 个分组标题；本地端口 135 精确搜索命中 2 条且全部匹配。转到进程首次因 svchost 启动时间不可读被拒，已调整为“仅定位、不变更：能核对则核对，无启动时间且当前详情不可读时按 PID 选中并记录警告”；另新增 pendingSelectProcessId 解决新进程标签首次采样前跳转丢失，最终实测 **目标 PID 1448 → process 页 502 行并选中 1448**。桌面 MainWindowViewModel 与独立 WebWorkspace 均注册网络动作；panels.js/views.js `node --check` 通过。全量测试 **420/420**。浏览器截图留 Task 7。
  - 备注、置顶、复制与 CSV 按统一策略转入 Task 19，不在本页重复实现；权限不足提示与后续 UAC/特权服务在 Task 20 闭环。

## Task 7: 一期回归、性能与双端验收
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 4、Task 5、Task 6
- **Description**:
  - 补齐网页端一期所有缺失动作与状态；统一日志来源与中文参数；运行全量单元测试、构建和浏览器回归。
  - 验证文件浏览、拖拽、框选、右键、列宽、远程/媒体/截图/任务看板不受新导航与共享组件影响。
  - 更新覆盖矩阵中 FR-1/2/3/12 的状态与证据。
- **Acceptance Criteria Addressed**: AC-1、AC-2、AC-3、AC-8、AC-9
- **Test Requirements**:
  - `rule` TR-7.1: `dotnet test` 全绿且数量较基线增加；`build.bat` 成功；程序启动无错误日志。
  - `rule` TR-7.2: 浏览器一期核心用例无控制台错误，网页危险操作有确认与“网页端”审计日志。
  - `rubric` TR-7.3: 既有功能回归；scale 1-5；1=关键文件操作不可用，3=存在可绕过的局部回归，5=资源管理器及既有工具主流程全部无变化且新页面融入自然；threshold >= 4；证据为回归清单与走查记录。

## Task 8: 性能采样模型与设备提供者
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 2
- **Description**:
  - 扩展 SystemSnapshot 与新增 PerformanceDevice/Metric 模型：CPU 总/核心/频率/温度/功耗，内存/提交/缓存/池，磁盘 I/O/活动时间/响应/容量，网络适配器速率，GPU/NPU 引擎/显存/温度/功耗，电池与系统计数。
  - Windows 使用 PDH、IP Helper、NVAPI/ADL 等可再发行接口或系统已有来源；Linux/macOS 使用 /proc、sysfs、sysctl、IOKit 等；每个来源独立失败、未知值可空。
  - 实现滑动窗口历史采样、峰值/均值、单位与量程策略；为历史存储提供统一帧结构。
- **Acceptance Criteria Addressed**: AC-4、AC-7、AC-8
- **Test Requirements**:
  - `rule` TR-8.1: 用固定计数器序列验证速率、核心占用、内存百分比、网络速率与磁盘活动时间计算；缺测保持未知而非 0。
  - `rule` TR-8.2: 本机 CPU/内存/网络/系统盘读数与任务管理器/资源监视器抽样一致（允许采样时间差），单设备提供方异常不影响其他设备。
  - `rule` TR-8.3: 三平台实现均通过编译；不支持的 GPU/电池/温度在能力矩阵中明确标注。

## Task 9: 性能页、设备详情与概况带
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 8
- **Description**:
  - 桌面新增性能标签：设备列表、隐藏/排序、CPU 多核视图、大号主读数/辅助读数/规格/实时曲线、磁盘/网络/GPU/电池详情与量程。
  - 进程页概况带实现自动/始终/隐藏、固定高度预算与空间不足收起，点击跳转对应设备。
  - 网页端实现同构性能页与 canvas 曲线、设备切换、概况读数；无外部 CDN。
- **Acceptance Criteria Addressed**: AC-4、AC-9
- **Test Requirements**:
  - `rule` TR-9.1: 设备隐藏/排序、页面切换、量程与未知读数状态有测试或可重复验证步骤；点击概况卡片能定位正确设备。
  - `rule` TR-9.2: 浏览器性能页连续运行 10 分钟无内存无限增长/控制台错误，窗口缩放后曲线与标签可用。
  - `rubric` TR-9.3: 性能页信息呈现；scale 1-5；1=数据杂乱/曲线误导，3=主要读数可用但规格与缺失状态不完整，5=主辅读数、曲线、量程、设备层级和单位清晰；threshold >= 4；证据为双端截图与走查。

## Task 10: 磁盘健康、SMART 与传感器降级
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 8
- **Description**:
  - 实现磁盘枚举、分区/盘符映射、型号/固件/接口/容量、健康状态、剩余寿命与 SMART 属性；优先使用不需要驱动的系统接口。
  - 对需要管理员/特权服务/PawnIO 的读数建立来源标记与权限提示；为 Task 23 的内核传感器预留提供方接口。
  - 明确健康判定阈值与“未知”状态，不把未读取到 SMART 判为健康。
- **Acceptance Criteria Addressed**: AC-4、AC-6、AC-7
- **Test Requirements**:
  - `rule` TR-10.1: 用预置 SMART 样本验证健康/警告/故障判定与属性单位；本机磁盘基本信息与系统工具一致。
  - `rule` TR-10.2: 无权限/不支持的磁盘显示原因和所需权限，不出现虚假 100% 健康；证据为普通权限运行记录。

## Task 11: 历史采样、持久化、合并与保留清理
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 8、Task 3
- **Description**:
  - 新增 HistoryFrame/HistoryProcessRecord 与按读数记录的版本化存储；每 5 秒聚合帧、最近 10 分钟逐采样内存缓冲；记录系统计数、设备指标与各排行榜进程。
  - 实现后台批量写入、时钟回拨处理、损坏文件隔离、磁盘写失败降级、退出 flush；按 UTC 日分文件。
  - 实现 30 天/2 GB 默认保留、7 天前合并为每分钟均值+峰值+顶进程、可配置保留与记录内容、清理日志。
- **Acceptance Criteria Addressed**: AC-4、AC-8
- **Test Requirements**:
  - `rule` TR-11.1: 构造跨日/时钟回拨/损坏 JSON 或二进制样例，验证读取、隔离与继续写入；重启程序后帧可查询。
  - `rule` TR-11.2: 用临时小容量上限和伪造旧文件验证按时间与 2 GB 上限清理、7 天合并后均值/峰值/顶进程正确；测试不触碰真实历史目录。
  - `rule` TR-11.3: 写入任务在后台执行，异常磁盘/只读目录不导致 UI 崩溃且有中文错误日志。

## Task 12: 历史图表、时刻/区间回溯与转到进程
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 11、Task 2
- **Description**:
  - 实现历史页读数标签、多轨道/叠加/双轴、排序与高度、5 分钟/3 小时/1 天/3 天/自定义范围、导航预览、实时跟随、缩放平移、空档标记。
  - 实现悬停/固定游标/区间选择、当时 top 进程与区间进程表（均值/峰值/总量/时长）、同名合并与实例展开、搜索和列设置。
  - 转到进程核对 PID、名称、启动时间；网页端提供只读等价图表与表。
- **Acceptance Criteria Addressed**: AC-4、AC-9
- **Test Requirements**:
  - `rule` TR-12.1: 用固定历史数据集验证各时间范围聚合、游标时刻进程、区间统计、空档与自定义起止；结果可由测试断言。
  - `rule` TR-12.2: 重启后选择历史时刻能显示该帧进程；不匹配的 PID 复用记录禁止跳转；网页与桌面同一时刻数值一致。
  - `rubric` TR-12.3: 图表可操作性；scale 1-5；1=无法定位时刻/区间，3=能查看但缩放/跟随/轨道操作生硬，5=鼠标与键盘操作完整、提示清晰、大数据量下流畅；threshold >= 4；证据为双端操作走查。

## Task 13: 进程观察、事件检测与 30 天概览
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 12
- **Description**:
  - 实现观察列表、稳定程序身份、实例运行记录、独立指标采样与存储、停止/删除、实例切换与观察图表。
  - 实现 CPU 高负载/高温/内存紧张/GPU 高负载/大量下载/磁盘繁忙/无记录事件规则，支持点击定位前后时段。
  - 实现 30 天热力图、日期选择、事件列表与自定义范围中的概览；网页端至少支持观察状态与事件只读查看。
- **Acceptance Criteria Addressed**: AC-4、AC-5
- **Test Requirements**:
  - `rule` TR-13.1: 对测试进程开始/停止观察，跨刷新与重启可看到实例曲线；删除只移除该观察数据且需确认。
  - `rule` TR-13.2: 用构造序列验证每类事件的阈值、持续时间、峰值与顶进程；无记录事件不误报为高负载。
  - `rule` TR-13.3: 热力图小时聚合与夏令时/缺失小时按区域设置正确处理，证据为单元测试。

## Task 14: 二期双端回归与性能基准
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 9、Task 10、Task 12、Task 13
- **Description**:
  - 补齐网页性能/历史/观察页面动作、权限与错误状态；核对桌面和网页单位一致。
  - 运行全量测试、构建、历史与采样压力测试；更新 FR-4 之外的 FR-5/6/12 覆盖矩阵。
- **Acceptance Criteria Addressed**: AC-1、AC-4、AC-8、AC-9
- **Test Requirements**:
  - `rule` TR-14.1: 全量测试与 build 通过；浏览器性能/历史主流程无控制台错误；重启后历史可读。
  - `rubric` TR-14.2: 持续运行稳定性；scale 1-5；1=历史写入阻塞或内存增长，3=长时间运行有轻微波动但可恢复，5=采样/写入/图表内存稳定且故障隔离；threshold >= 4；证据为至少 30 分钟采样基准或等效压缩时间测试。

## Task 15: Windows 服务管理与启动项增强
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 3、Task 2
- **Description**:
  - 新增服务契约与 Windows SCM 实现：枚举、状态、PID、启动类型、描述、启动/停止/暂停/继续/重启、修改启动类型、删除；非 Windows 使用 systemd/launchctl 的可用等价能力或明确不支持。
  - 增强现有启动项：Run 注册表、启动文件夹、应用包启动任务、登录/开机计划任务、发布者/失效标记/位置筛选、启用禁用/删除/打开位置、权限原因。
  - 完成搜索、筛选、备注、置顶、CSV、确认与审计日志；网页端同步常用查看与变更操作。
- **Acceptance Criteria Addressed**: AC-3、AC-7、AC-9
- **Test Requirements**:
  - `rule` TR-15.1: 服务枚举与 services.msc 抽样一致；对临时创建的测试服务执行启动/停止/改启动类型/删除并清理，状态与 SCM 一致。
  - `rule` TR-15.2: 对临时注册表值/启动文件夹快捷方式/计划任务执行禁用、启用与删除，和系统任务管理器/任务计划程序一致；真实启动项不被修改。
  - `rule` TR-15.3: 权限不足、受保护服务、应用包任务与已删除条目均显示真实原因，不记录为成功。

## Task 16: 文件与文件夹占用查询
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 3
- **Description**:
  - 新增 Restart Manager 与句柄扫描提供者：文件引用、已加载模块、打开句柄/目录/当前目录、文件 ID 去重、路径规范化、无法访问/跳过/超时统计。
  - 实现占用查询对话框、拖入文件/文件夹、增量更新、停止扫描、部分结果、结束进程/重启资源管理器并复查；需要时接入 UAC/特权服务。
  - 网页端可上传路径或输入本机绝对路径查询（仅允许服务器本机路径并经访问控制），不得借此读取文件内容。
- **Acceptance Criteria Addressed**: AC-5、AC-2
- **Test Requirements**:
  - `rule` TR-16.1: 测试程序独占打开临时文件后，查询能返回正确 PID、路径与句柄数；结束测试进程并复查结果为空。
  - `rule` TR-16.2: 无权限目录、网络/联接路径、扫描超时与停止操作均有明确状态和部分结果，不崩溃；路径日志按隐私规则处理。
  - `rule` TR-16.3: 网页查询仅接受本机路径动作且沿用鉴权，不提供任意文件下载/内容读取。

## Task 17: 运行新任务、资源管理器重启与系统快捷操作
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 3
- **Description**:
  - 实现运行对话框：程序/文件/文件夹/URL、参数、浏览、五种身份与全部特权；普通权限降权、其他用户凭据、SYSTEM/TrustedInstaller 与高危确认。
  - 实现仅针对桌面资源管理器实例的重启流程、权限保持、等待桌面恢复、超时与错误诊断；禁止直接结束桌面实例。
  - 提供打开服务管理器、终端、文件位置等系统工具入口及失败反馈。
- **Acceptance Criteria Addressed**: AC-5、AC-6
- **Test Requirements**:
  - `rule` TR-17.1: 以当前用户普通权限和参数启动测试进程，命令行/工作目录与预期一致；取消和启动失败保留输入并记录原因。
  - `rule` TR-17.2: 高风险身份在未获确认前不启动；凭据不写入日志；SYSTEM/TrustedInstaller 与降权路径在隔离虚拟机或用户批准的环境实测，否则明确记录未验证。
  - `rule` TR-17.3: 资源管理器重启仅在用户明确确认后执行，桌面与任务栏恢复；测试前保存并关闭正在进行的文件操作。

## Task 18: 自动规则引擎与进程启动 watcher
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 3
- **Description**:
  - 规则模型：程序名/可选路径、优先级、I/O/内存优先级、效率模式、启用开关；保存后立即应用现有进程，watcher 对新进程去抖应用，托盘后台继续。
  - 显示已应用/权限不足/失败数量与最近原因；权限来源变化重新检查；结果不明不重复执行修改。
  - 设置页与进程右键“添加规则”、规则导入导出；网页端可查看/启停/编辑。
- **Acceptance Criteria Addressed**: AC-5、AC-8
- **Test Requirements**:
  - `rule` TR-18.1: 用测试可执行文件验证现有与新启动匹配进程均只应用一次；停用规则不再应用；同名不同路径的作用范围提示正确。
  - `rule` TR-18.2: 模拟拒绝访问/超时，验证计数、错误原因与不重复执行；规则 JSON 导入导出兼容损坏输入。
  - `rule` TR-18.3: 规则执行有完整中文日志且不记录命令行等敏感信息。

## Task 19: CSV、备注置顶、全局搜索与三期收尾
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 15、Task 16、Task 17、Task 18
- **Description**:
  - 将 CSV、备注、置顶、复制统一应用到进程、服务、启动、连接、历史；保留筛选/排序/列/分组并包含滚动区外数据。
  - 增加全局搜索/命令面板：页面、进程、服务、连接、设置、动作；快捷键纳入现有中心。
  - 补齐三期网页动作、确认、日志和覆盖矩阵；执行回归。
- **Acceptance Criteria Addressed**: AC-1、AC-3、AC-5、AC-9
- **Test Requirements**:
  - `rule` TR-19.1: 各列表导出 CSV 的行数、列顺序、筛选结果一致，UTF-8 BOM 与公式前缀经测试验证；备注/置顶重启后保留。
  - `rule` TR-19.2: 全局搜索可定位并跳转到进程/服务/连接/设置，键盘操作完整；网页与桌面动作权限一致。
  - `rule` TR-19.3: 全量测试、构建和浏览器三期回归通过，矩阵无未说明缺口。

## Task 20: 权限检测、单次 UAC 与 Windows 特权服务
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 15、Task 16
- **Description**:
  - 显示标准/管理员/特权服务状态；实现按需 UAC 重启或单次提权辅助进程，保留原窗口状态与用户确认。
  - 新增 Windows 特权服务宿主与安全 IPC：安装/启动/停止/卸载、版本协商、调用者校验、操作白名单、参数校验、审计与限流；先覆盖句柄扫描、服务删除、TCP 断开等已明确操作。
  - 设置页提供授权范围、服务状态、损坏修复与卸载；非 Windows 提供等价权限说明与空实现。
- **Acceptance Criteria Addressed**: AC-6、AC-7、AC-10
- **Test Requirements**:
  - `rule` TR-20.1: 未提权时需要管理员的操作返回明确权限提示，不自动重启/弹 UAC；用户确认后的提权路径可完成一次测试操作并恢复普通权限实例。
  - `rule` TR-20.2: IPC 拒绝未授权调用者、畸形参数、超范围操作与重放请求；服务停止/版本不兼容时应用降级且不重复危险请求。
  - `rule` TR-20.3: 服务安装、停止、卸载只在用户批准的隔离环境验证；卸载后服务与临时文件清理，证据为 SCM 状态与日志。

## Task 21: PawnIO 内核传感器与硬件读数补全
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 20、Task 10
- **Description**:
  - 按 Argus 兼容方式接入 PawnIO 固定模块：驱动准备提示、安装授权、设备访问、CPU 温度/功耗/电压/风扇等读数、故障码与重试。
  - 设置页提供开关、来源说明、关闭与卸载；无法获取的读数保持未知并链接到权限/传感器说明。
  - 不绕过驱动签名、不读取或复制任何私钥；非 Windows 不加载该组件。
- **Acceptance Criteria Addressed**: AC-6、AC-4
- **Test Requirements**:
  - `rule` TR-21.1: 未安装/未授权/设备占用时显示明确故障原因且不反复弹窗；关闭开关后停止设备访问。
  - `rule` TR-21.2: 在用户批准且硬件支持的环境中，至少核对一类温度/功耗读数与 HWiNFO/BIOS 或 Argus 抽样；未实测部分明确记录。
  - `rule` TR-21.3: 驱动安装/卸载获得当次确认并有还原记录，不在开发机擅自安装。

## Task 22: 托盘、悬停卡片、桌面监控与任务栏监控
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 8、Task 2
- **Description**:
  - 托盘图标与实时读数、菜单、显示/隐藏、暂停刷新、退出；关闭/最小化到托盘与后台独立采样间隔。
  - 悬停卡片、快捷面板、桌面置顶/嵌入监控：读数项、样式、阈值颜色、位置、DPI/多显示器、点击穿透与单击动作。
  - Windows 任务栏监控适配位置/垂直任务栏/显示器/偏移；其他平台提供置顶桌面等价物并明确限制。
  - 全局显示/隐藏快捷键合并到现有快捷键中心；释放内存选项与退出清理。
- **Acceptance Criteria Addressed**: AC-6、AC-7、AC-9
- **Test Requirements**:
  - `rule` TR-22.1: 各开关、显示模式、读数项、阈值与快捷键行为和设置一致；退出后托盘/窗口/后台采样均结束。
  - `rule` TR-22.2: 在 100%/150% DPI、多显示器与任务栏位置变化下不脱离屏幕或遮挡关键操作；不能实现的平台有明确替代说明。
  - `rubric` TR-22.3: 常驻组件低干扰与可读性；scale 1-5；1=抢占焦点/遮挡且读数混乱，3=可用但位置/DPI 问题较多，5=低干扰、清晰、可配置且资源占用稳定；threshold >= 4；证据为窗口截图/日志与用户手动确认。

## Task 23: 替换系统任务管理器与管理员/开机启动集成
- **Status**: `pending`
- **Priority**: low
- **Depends On**: Task 20
- **Description**:
  - 实现用户显式开启/关闭“替换任务管理器”：注册表/策略、Ctrl+Shift+Esc 与任务栏入口、临时打开系统任务管理器、卸载恢复。
  - 整合管理员启动、开机自启、关闭到托盘与单实例参数；命令行支持打开指定页/进程。
  - 所有真实注册表/启动项测试使用隔离虚拟机或经用户批准的临时操作并备份恢复。
- **Acceptance Criteria Addressed**: AC-6
- **Test Requirements**:
  - `rule` TR-23.1: 开启后 Ctrl+Shift+Esc 打开本程序，恢复后系统任务管理器重新可用；卸载/退出安装流程不会遗留替换状态。
  - `rule` TR-23.2: 单实例转发、启动参数和开机自启状态正确；证据为隔离环境前后注册表与进程日志。
  - `rule` TR-23.3: 未经用户当次确认不修改真实系统任务管理器设置；未实测路径明确标记。

## Task 24: 本地 MCP 只读 AI 访问
- **Status**: `pending`
- **Priority**: low
- **Depends On**: Task 11、Task 15、Task 3
- **Description**:
  - 实现 `--mcp` 与本地传输的 MCP 服务，默认关闭；工具限定进程、性能、历史、服务、启动项的只读查询，统一字段白名单与脱敏。
  - 设置页提供开关、客户端配置复制、只读声明与查询审计；拒绝结束进程、修改设置、命令行/账户/网络地址/文件内容等字段。
  - 网页端不暴露 MCP 写能力；如增加 HTTP 传输须单独鉴权，不在本任务默认开放。
- **Acceptance Criteria Addressed**: AC-6、AC-10
- **Test Requirements**:
  - `rule` TR-24.1: MCP 协议握手、工具发现与至少 5 类只读查询成功；关闭时连接被拒绝。
  - `rule` TR-24.2: 所有写工具/越权字段请求被拒绝且有审计日志；响应中不含命令行、用户名、凭据、URL、完整网络地址和文件内容，使用构造敏感样本验证。
  - `rule` TR-24.3: 客户端配置只含本项目路径，不包含 Argus 或第三方密钥。

## Task 25: 更新、关于、诊断、首次引导与外观快捷键整合
- **Status**: `pending`
- **Priority**: medium
- **Depends On**: Task 9、Task 14、Task 19
- **Description**:
  - 评估并整合现有更新机制：稳定/测试通道、检查/下载/签名或哈希校验、更新说明、失败提示；使用本项目自有密钥，不复用 Argus 公钥/私钥。
  - 关于页：版本/权限/数据目录/许可证/Argus 来源/第三方声明/日志与脱敏诊断包；首次引导覆盖语言外观、导航、刷新、托盘、快捷键、更新与可选权限，可跳过。
  - 外观：主题/强调色/Mica、导航位置与宽度、缩放/字体/等宽字体、界面与曲线动画、区域时间格式、触屏与键盘可访问性；设置与现有设置中心合并。
  - 吸收 Argus 全部适用快捷键与页面操作，处理冲突；补充暂停刷新、状态栏系统计数与权限标记、备注置顶等剩余细节。
- **Acceptance Criteria Addressed**: AC-1、AC-6、AC-9、AC-10
- **Test Requirements**:
  - `rule` TR-25.1: 更新包校验失败时不执行安装；检查/下载失败可重试且不影响主程序；无更新时提示正确。
  - `rule` TR-25.2: 引导每一步可跳过/返回，设置即时生效且重启保留；诊断包不含命令行、凭据、账户与敏感网络地址。
  - `rule` TR-25.3: 快捷键清单逐项核对 Argus 文档，冲突有提示；主题/缩放/导航/动画设置在桌面与网页对应项一致或明确仅桌面。
  - `rubric` TR-25.4: 视觉与可访问性；scale 1-5；1=明显错位/对比度不足/键盘不可用，3=主要页面可用但窄屏与焦点状态不全，5=双端视觉统一、焦点/对比度/触屏/窄屏均完善；threshold >= 4；证据为走查与截图。

## Task 26: 四期全量验证、三平台构建、压力与安全复核
- **Status**: `pending`
- **Priority**: high
- **Depends On**: Task 20、Task 21、Task 22、Task 23、Task 24、Task 25
- **Description**:
  - 完成覆盖矩阵所有行状态与证据；运行全量测试、Windows 构建、浏览器全功能回归、既有资源管理器回归。
  - 在可用的 Linux/macOS 环境或 CI 做三平台编译与通用功能验证；不可用则记录 blocked 项与待验证环境，不伪造结果。
  - 执行 1000+ 进程/10000+ 连接构造数据压力、历史长稳、失败注入、日志检查、IPC/网页/MCP 安全检查、许可证与敏感信息终扫。
  - 整理未实测的高风险系统路径与用户手动验证清单；不提交/推送/发布，除非用户另行明确要求。
- **Acceptance Criteria Addressed**: AC-1～AC-10
- **Test Requirements**:
  - `rule` TR-26.1: 所有规则型 AC 都有可定位的通过证据；全量测试与 build 成功；矩阵无“待评估”，取消项均有用户批准。
  - `rule` TR-26.2: 三平台编译/能力矩阵完成；不能执行的平台有明确环境阻塞记录，而非标记通过。
  - `rule` TR-26.3: 安全复核确认网页/IPC/MCP 鉴权、危险操作确认、日志脱敏、CSV 防护与许可证声明无高危遗留。
  - `rubric` TR-26.4: 整体质量；scale 1-5；按功能完整性、稳定性、双端一致性、性能、可维护性五项各评 1-5，均须 >= 4；证据为压力基准、Review 记录与走查报告。

## 覆盖关系索引

| 需求 | 主要实现任务 | 最终验证 |
|---|---|---|
| FR-1 进程视图与选择 | 2、3、4 | 4、7、26 |
| FR-2 进程操作与详情 | 3、4、5、17 | 5、7、26 |
| FR-3 连接与端口 | 6、19 | 6、7、26 |
| FR-4 服务与启动项 | 15、19 | 15、19、26 |
| FR-5 性能与硬件 | 8、9、10、21 | 9、10、14、26 |
| FR-6 历史与观察 | 11、12、13 | 12、13、14、26 |
| FR-7 文件占用与系统工具 | 16、17、19 | 16、17、19、26 |
| FR-8 自动规则 | 18 | 18、19、26 |
| FR-9 常驻与桌面组件 | 22、25 | 22、26 |
| FR-10 权限/服务/驱动/替换 | 20、21、23 | 20～23、26 |
| FR-11 MCP/更新/诊断/外观 | 24、25 | 24、25、26 |
| FR-12 网页端对等 | 2、4、6、7、9、12、14、15～19、24 边界 | 7、14、19、26 |
| NFR-1～NFR-7 | 1、2、3、8、11、20、24、25、26 | 26 与独立 Review |
