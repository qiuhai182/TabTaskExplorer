# 内置浏览器（WebView2）实施方案

状态：已实施（2026-12-16 落地，Windows WebView2 路线；手工验收项见 12.2）  
范围：Windows 内置网页标签、跟随主题、阅读模式、显示开关、Edge/Chrome 书签导入  
本文只描述实施方案，不代表代码已经落地。

## 1. 结论先行

1. **复用现有标签槽位，不另起一套浏览器标签栏。** 在现有 `Tabs` 集合上增加“位置标签”能力：同一个标签可以在本地目录与网页之间切换，保留标签位置、固定状态和文件上下文。建议新增 `LocationTabViewModel`，以现有 `FileTabViewModel` 为兼容基类，内部组合独立的 `BrowserTabViewModel`，避免一次性改写大量 `tab is FileTabViewModel`、`SelectedFileTab` 和拖拽代码。
2. **网页渲染使用系统 WebView2 Evergreen，不打包 Chromium。** 首选 Avalonia 12 已开源且为 MIT 许可的 `Avalonia.Controls.WebView`（核实时最新版为 12.1.2，支持 `net10.0`），并通过其 Windows 平台句柄访问底层 WebView2 能力。若实测无法稳定取得 `CoreWebView2` 请求拦截接口，则回退为官方 `Microsoft.Web.WebView2.Core` 控制器直挂 `NativeControlHost`；ViewModel、书签模型和设置接口不变。
3. **主题注入采用 DarkReader 动态主题路线。** 使用本地 `D:\darkreader`（当前为 4.9.130 衍生版）构建一次的 `darkreader.js`，作为预编译资源提交，不要求日常构建安装 Node。深色模式强制使用程序的背景/文字/强调色；浅色模式需要单独验证“强制把深色站点翻成浅色”，不能简单关闭 DarkReader。
4. **阅读模式在当前网页上覆盖 Shadow DOM 阅读层。** 使用 Mozilla `Readability.js` 提取正文，再由程序自己的阅读样式渲染；不跳转到第三方阅读服务，不替换原页面历史，退出后保留滚动位置和表单状态。
5. **禁图和广告拦截放在请求层，CSS 只负责补位。** 禁图拦截 Image 资源；广告使用“请求规则 + 元素隐藏规则”，首版支持明确的常见规则子集，不承诺完整兼容全部 Adblock/EasyList 语法，也不承诺所有站点零广告。
6. **本地书签与网页书签分库存储。** 现有 `PinnedPaths`、左侧快捷访问和目录书签行为保持不变；新增 `browser-bookmarks.json` 保存网址、文件夹和来源。Edge/Chrome 只读取本机 `Bookmarks` JSON，绝不读取 `Login Data`、Cookies、密钥库，也不读取或导入浏览器密码。
7. **非 Windows 明确不可用。** macOS/Linux 本期不实现 WKWebView/WebKitGTK；网页地址和网页书签可展示，但打开时提示“内置浏览器仅支持 Windows WebView2”，并可交给系统默认浏览器。

## 2. 现状与接入点

| 现状 | 位置 | 对本方案的影响 |
| --- | --- | --- |
| `ObservableCollection<object> Tabs`、`SelectedTab` | `MainWindowViewModel.cs:129-209` | 标签栏继续绑定 `Tabs`；选中变化时通知地址栏和浏览器显示状态 |
| 文件标签创建、加入集合并选中 | `MainWindowViewModel.cs:389-407`、`:519-533` | 把 `CreateFileTab` 的实际类型换成兼容的 `LocationTabViewModel` |
| 关闭、拖出、移入、固定标签 | `MainWindowViewModel.cs:1643-1761`、`:1813-1824` | 因新类型仍可识别为 `FileTabViewModel`，大部分流程可复用；关闭时需释放网页会话 |
| 文件地址、标题、前进/后退 | `FileTabViewModel.cs:402-440`、`:711-750` | 保留目录历史；新增“当前位置文本”和网页模式转发，不改变原目录枚举逻辑 |
| 标签条与右键菜单 | `MainWindow.axaml:32-87`、`:51-63` | 只增加“新建网页标签”等少量入口，不重做标签条 |
| 顶部书签栏 | `MainWindow.axaml:170-211` | 当前只显示 `QuickAccessItems`，且行可见性未真正绑定 `ShowBookmarkBar`；需要扩展为本地书签 + 网页书签 |
| 共享地址栏 | `MainWindow.axaml:340-393` | 面包屑、编辑框、最近访问、刷新、收藏均在这里；网页模式显示 URL，并隐藏“上一级”和目录搜索 |
| 内容区 DataTemplate | `MainWindow.axaml:576-625` | 增加网页内容宿主；浏览器面板不能被当作普通无状态控件反复销毁 |
| 主题切换 | `MainWindowViewModel.cs:4964-4977` | 在 `RequestedThemeVariant` 切换后发布主题变更，现有网页会话立即更新，不重新加载页面 |
| 深浅色 token | `Themes/Tokens.axaml:73-129` | 网页配色取自 `ContentBrush`、`TextPrimaryBrush`、`AccentGlyphBrush` 对应值 |
| `ShowBookmarkBar`、`OpenTabPaths`、`PinnedPaths` | `AppSettingsStore.cs:42-55`、`:96-100`、`:294-295` | 书签栏开关继续用旧字段；会话恢复新增结构化位置；本地固定路径不迁移 |
| 设置读写 | `AppSettingsStore.cs:367-472` | 新增嵌套浏览器设置，并在 `Load` 时补齐默认值；保存仍使用临时文件原子替换 |
| 平台服务注册 | `CompositionRoot.cs:37-145` | 按 Windows/非 Windows 注册浏览器平台服务与空实现；Kernel 不引用 WebView2 或 Avalonia |
| 标签镜像契约 | `TabContract.cs:24-115` | 网页标签只向现有 Web 镜像提供标题、URL 和“桌面专用”状态，不把网页内容暴露到本机 Web 镜像 |

需要特别处理：`MainWindow.axaml.cs` 中有大量 `SelectedFileTab` 用途。实施时要逐项区分“位置/导航操作”和“文件专用操作”。前者必须支持网页模式，例如后退、刷新、收藏、地址输入；后者在网页模式下应禁用或隐藏，例如剪切、新建文件夹、批量改名、目录搜索、IDE 根目录解析、拖放复制。

标签本身也要按模式更新：

- 标签图标在网页模式使用 globe/站点图标，目录模式继续使用 `FileTypeIcon`；标题绑定统一的 `DisplayTitle`。
- 标签右键“添加到书签”在网页模式必须收藏当前 URL，不能调用 `PinPath(底层目录)`；“复制标签”在网页模式应复制 URL 和显示状态，而不是复制底层目录。
- `ResolveIdeWorkspaceRoot`、左侧导航选中同步、目录拖放命中和 `SaveOpenTabs` 都必须先判断 `IsWebMode`，不能读取继承自基类的上一次目录。
- `LocationTabViewModel.FillSnapshot` 在网页模式只输出 `kind=browser`、标题、当前 URL、加载/阅读状态，**不得调用 `TabSnapshotFiller.FillFile`**，否则会把底层本地路径和文件行继续暴露给 Web 镜像。

## 3. 目标结构

### 3.1 分层职责

**Kernel 层（跨平台、无 UI 依赖）**

新增或归入 `Models/BrowserModels.cs`：

- `BrowserBookmark`：`Id`、`Title`、`Url`、`FolderId`、`Source`、`SourceProfile`、`DateAdded`。
- `BrowserBookmarkFolder`：`Id`、`Title`、`ParentId`、`Source`、排序。
- `BrowserSessionLocation`：`Kind`（Path/Url）、`Value`、`Title`。
- `BrowserImportResult`、`BrowserProfileInfo`、`BrowserRuntimeInfo`。

`BrowserPreferences` 作为 `AppSettings` 的嵌套配置类型留在 App 层；Kernel 只放跨平台书签、会话和导入结果模型，不反向依赖应用设置。

新增抽象：

- `IBrowserBookmarkImporter`：枚举 Edge/Chrome 配置文件、解析指定 `Bookmarks` 文件。
- `IBrowserBookmarkStore`：加载、保存、去重、增删网页书签。
- `IBrowserPlatformService`：是否支持、运行时版本/不可用原因、浏览器配置文件发现、外部打开 URL。
- `IAdBlockRuleMatcher`：URL 是否命中请求拦截规则，以及当前页面需要的元素隐藏选择器。

新增纯托管服务：

- `ChromiumBookmarksParser`：解析 Chromium 的 `roots.bookmark_bar/other/synced` 树。
- `JsonBrowserBookmarkStore`：写入 `%AppData%\TabTaskExplorer\browser-bookmarks.json`。
- `BrowserAddressClassifier`：区分 Windows 路径、UNC、`file://`、HTTP(S)、域名和搜索词。
- `AdBlockRuleMatcher` 与轻量规则解析器。
- `UnsupportedBrowserPlatformService`：非 Windows 的明确空实现。

**App 层（界面与会话）**

- `ViewModels/LocationTabViewModel.cs`：一个标签槽位的目录/网页双模式协调器。
- `ViewModels/BrowserTabViewModel.cs`：单个网页会话的 URL、标题、加载状态、前进后退、阅读状态、显示开关和消息桥。
- `Views/BrowserPanel.axaml(.cs)`：地址栏下方的网页表面、加载/运行时错误状态、阅读层宿主。
- `Views/BrowserBookmarkImportDialog.axaml(.cs)`：选择 Edge/Chrome 与配置文件、显示导入数量和错误。
- `Services/Browser/BrowserThemeBroker.cs`：把程序主题和 token 颜色传给所有网页会话。
- `Services/Browser/BrowserScriptBridge.cs`：校验来源并处理阅读模式、主题回执等有限消息。
- `Services/Browser/WindowsWebView2*`：仅 Windows 使用的控件适配和原生能力访问。
- `Assets/browser/`：预编译 DarkReader、Readability、启动脚本、阅读样式和必要的规则文件。

**Platform.Windows 层**

- 可把运行时注册表检测、Edge/Chrome 用户目录发现等纯 Windows 服务放在 `TabTaskExplorer.Platform.Windows`。
- WebView2 是 UI 控件，其 Avalonia 宿主和 JS 互操作留在 App 的视图适配层；Kernel 不出现任何 WebView2 类型。
- 如果后续改为原生控制器直挂 HWND，则控制器创建、导航、请求拦截可整体下沉到 Windows 平台工程，App 只传父窗口句柄和尺寸。

### 3.2 同一个标签如何承载两种内容

建议采用“兼容型位置标签”，而不是让 `FileTabViewModel` 直接引用 WebView2：

```text
Tabs[i] = LocationTabViewModel : FileTabViewModel
            ├─ 基类职责：目录、历史、排序、搜索（原逻辑保留）
            └─ WebContent: BrowserTabViewModel?（首次输入网址时懒创建）
```

`LocationTabViewModel` 继承 `FileTabViewModel` 只是为了兼容现有 `Tabs`、`SelectedFileTab`、拖拽和固定逻辑。新增的浏览器状态放在派生类和 `BrowserTabViewModel`，不要把 WebView2 或网页字段塞进目录枚举代码。

这需要对 `FileTabViewModel` 做小范围可继承性整理：把 `Title`、`CurrentPath`、`CanGoBack/Forward`、`Kind`、`FillSnapshot` 等需要随模式变化的成员改为 `virtual`，必要的 setter 改为 `protected`，并避免构造函数中的目录加载在派生类尚未初始化时读取网页状态。若评审认为继承会让文件语义更混乱，则改为独立 `LocationTabViewModel` + `IFileTabHost`，同时更新所有 `SelectedFileTab` 和 `is FileTabViewModel` 分支；不能让网页模式继续伪装成一个普通目录标签执行文件命令。

建议统一暴露：

- `IsWebMode` / `IsFileMode`。
- `DisplayTitle`：网页标题或原目录标题。
- `LocationText`：网页 URL 或当前目录路径。
- `CanGoBack`、`CanGoForward`、`Reload()`、`GoBack()`、`GoForward()`。
- `NavigateInput(string text)`：按地址分类结果进入目录或网页。
- `CurrentSessionLocation`：网页模式返回 URL，目录模式返回路径。

行为约定：

- 在目录标签输入 URL：**不替换标签、不改变标签序号**，切换到网页模式并创建/复用该标签的网页会话。
- 在网页标签输入本机目录、点击左侧导航或本地书签：同一标签切回目录模式，原文件列表和滚动状态仍在。
- 新建网页标签：创建一个空的位置标签并进入网页模式；`Ctrl+T` 和单击“+”的原有行为仍是新建目录标签。在“+”旁增加下拉入口，或在“+”的右键菜单与命令面板中提供“新建网页标签”，避免改变老用户的单击习惯。
- 网页内部前进/后退优先使用 WebView2 历史；目录内部仍使用现有 `backStack/forwardStack`。跨“目录 ↔ 网页”的边界由位置标签维护一个轻量模式历史，使“目录 → 网页 → 后退”能够回到原目录，再前进能够恢复网页。重定向和 SPA 内部导航不重复写入跨类型历史。
- 标签关闭时先取消挂起脚本和事件订阅，再释放 WebView2 控制器；目录扫描沿用现有 `Close()`。

### 3.3 标签切换、保活与原生空域

WebView2 是原生子窗口，不能按普通 Avalonia 控件处理。实施时必须满足：

1. 每个网页标签有独立会话；切换标签后返回，页面滚动、表单和网页历史仍存在。
2. 不为所有标签同时创建 WebView2。首次进入网页模式时创建，后台标签隐藏而不是销毁；内存压力下的休眠/丢弃放到后续加固阶段。
3. 含网页的视图不能在 `ContentControl` 切换 `SelectedTab` 时被直接销毁。优先使用按位置标签缓存的 `BrowserPanel` 宿主：已创建的面板保留在视觉树中，通过 `IsVisible` 和平台 `SetVisible` 切换；未访问过的标签只显示占位。
4. 网页区域上方不放置 Avalonia 浮层。地址栏、阅读工具条、菜单和导入对话框都位于原生区域之外，或使用独立顶级窗口；必须验证 MenuFlyout、ToolTip、ComboBox 和对话框不会被 WebView2 盖住。
5. 窗口缩放、DPI 变化、最大化/还原、多显示器和拖出标签时同步原生表面 bounds。拖出/拖入若无法可靠重parent，首版可退化为“在新窗口按当前 URL 重建”，但需明确记录，不能导致原窗口页面失联。

P0 必须先验证第 3、4 点，再展开业务界面。

## 4. 地址栏、工具栏与书签栏交互

### 4.1 地址解析

`BrowserAddressClassifier` 按以下顺序判断：

1. 显式 `http://`、`https://`：直接作为网页 URL。
2. 盘符路径、UNC 路径、以 `\` 或 `/` 开头且明显是文件系统的路径、已存在的本地路径：交给 `FileTabViewModel`。
3. `file://` 指向本地目录：转换成目录路径；本地文件按现有文件打开策略处理，不把任意本地文件直接交给网页内核。
4. 域名、`localhost:port`、带端口的主机地址：补全为 `https://`；本地开发地址可对 `localhost` 使用 `http://`。
5. 其余文本：使用可配置搜索引擎，默认 Bing，例如 `https://www.bing.com/search?q=...`。

地址栏复用现有 `AddressBox`。文件模式继续显示面包屑；网页模式显示完整 URL，点击即可全选编辑。按 Enter 后由 `MainWindowViewModel` 调用当前位置标签的统一导航入口，不再直接假定 `SelectedFileTab.OpenPath`。

网页模式下：

- 显示后退、前进、刷新；隐藏“上一级”和目录搜索框。
- 收藏按钮切换当前 URL 是否在网页书签库中。
- “最近访问”可以继续显示本地路径；网页历史首版不与浏览器历史合并，避免读取 Edge/Chrome History。
- 状态栏显示加载状态、URL 安全提示或“网页内容仅在桌面端显示”等摘要，不显示文件项目数。

### 4.2 显示模式入口

在地址栏右侧增加一个“网页显示”按钮（沿用现有 `sliders`/`eye`/`bookmark` 线性图标风格，必要时在 `VectorIconPaths.cs` 增加 globe、reader、image、ad 等路径），打开 `MenuFlyout`：

- **网页模式**：退出阅读覆盖层，恢复原网页。
- **阅读模式**：对当前文章页启用阅读层；与“网页模式”互斥。
- 分隔线。
- **不显示图片**：勾选后对所有网页标签生效。
- **拦截广告**：勾选后对所有网页标签生效，默认开启。
- **显示书签栏**：复用现有 `AppSettings.ShowBookmarkBar`，控制顶部本地/网页混合书签栏。
- 分隔线。
- **导入 Edge/Chrome 书签…**。

阅读模式是当前页面状态；图片、广告和书签栏是全局偏好，修改后持久化并广播到所有已打开网页。这样无需为每个标签维护一套容易混淆的默认值。后续若需要“仅此站点允许图片/广告”，再增加站点例外表。

### 4.3 书签栏合并展示

- 顶部书签栏改为 `BookmarkBarItems`：本地目录项仍来自 `QuickAccessItems`，网页项来自 `IBrowserBookmarkStore`。
- 左侧“快捷访问”和“此电脑”继续只显示本地位置，不混入大量网页书签。
- 网页根书签直接显示为按钮；导入的文件夹使用 `MenuFlyout`/嵌套菜单展示。点击 HTTP(S) 书签在当前位置标签打开；本地书签仍走 `OpenInFileTab`。
- `HasNoBookmarks` 同时考虑本地和网页项；提示文案在只有网页书签时不再显示“拖动文件到此”。
- 修正顶部栏可见性：应由 `ShowBookmarkBar` 与 `IsExplorerMode`/当前窗口模式共同决定，并在设置窗口修改后立即刷新。可增加 `IsBookmarkBarVisible` 属性统一通知。

## 5. 网页配色跟随程序主题

### 5.1 主题输入

程序只有 `Dark` 和 `Light` 两种设置。颜色从 `Themes/Tokens.axaml` 读取或在主题代理中维护一份对应值：

| 用途 | Dark | Light |
| --- | --- | --- |
| 网页背景 pole | `#191919`（ContentBrush） | `#FFFFFF`（ContentBrush） |
| 网页正文 pole | `#E8E8E8`（TextPrimaryBrush） | `#1C1C1C`（TextPrimaryBrush） |
| 强调色/选区 | `#4CC2FF` | `#4A8FD0` |
| 滚动条/边框参考 | `#515151` | `#DCDDDE` |

`MainWindowViewModel.ApplyThemeValue` 切换 `RequestedThemeVariant` 后调用主题代理发布 `ThemeChanged`。代理把新配置发送给所有网页会话；不需要刷新页面。WebView2 Profile 的 `PreferredColorScheme` 同步设为 Dark/Light，使 `prefers-color-scheme`、原生滚动条和对话框与程序一致。

### 5.2 DarkReader 注入方式

使用 `D:\darkreader` 的 API 构建产物：

```powershell
# 仅更新第三方脚本时需要 Node；日常 Visual Studio/dotnet 构建不需要。
npm ci
npm run api
# 产物：darkreader.js / darkreader.mjs
```

将 UMD 版本以固定文件名和版本信息放入 `Assets/browser/vendor/darkreader.js`，通过 `EmbeddedResource` 打包。应用启动或网页控件创建时：

1. 注册文档启动脚本 `browser-bootstrap.js`，在 `<head>` 出现前设置 `color-scheme`、根背景色，降低白闪。
2. 在每次文档创建时注入 `darkreader.js`，或在 `NavigationCompleted` 后注入并立即启用。优先使用 `AddScriptToExecuteOnDocumentCreatedAsync`，并验证对 SPA、iframe 和严格 CSP 页面的行为。
3. 调用 `DarkReader.enable(theme, fixes)`。深色配置示例：

```js
DarkReader.enable({
    mode: 1,
    brightness: 100,
    contrast: 100,
    grayscale: 0,
    sepia: 0,
    darkSchemeBackgroundColor: '#191919',
    darkSchemeTextColor: '#E8E8E8',
    lightSchemeBackgroundColor: '#FFFFFF',
    lightSchemeTextColor: '#1C1C1C',
    selectionColor: '#4CC2FF',
    scrollbarColor: '#515151',
    styleSystemControls: true
});
```

4. 主题变化时重新 `enable` 新配置或先 `disable` 再启用；阅读模式使用同一组 token，不读取原网站 CSS 变量。
5. 对少量兼容站点提供本地 `fixes`（`invert`、`css`、`ignoreImageAnalysis` 等）。DarkReader API 不会自动带上扩展的全部站点规则；首版只维护实际测试需要的覆盖项。若后续要完整复用 `dynamic-theme-fixes.config`，需另做按域名选择/打包，不能假设 `enable()` 自动读取该文件。

### 5.3 浅色主题的关键限制与验证

DarkReader 的 `mode: 0` 是 dimmed/浅色变换路径，其颜色映射仍保留原背景明暗方向，**不能保证把网站自带的深色背景强制翻成白色**。因此不能写成“浅色时调用 `mode: 0` 即可让所有网站变浅色”，也不能在浅色时简单 `disable()`，否则网站会恢复各自配色。

P0 必须用“原生浅色页、原生深色页、CSS 变量页、图片较多页”验证浅色强制策略：

- 首选：参考 `D:\darkreader\src\inject\dynamic-theme\modify-colors.ts` 的背景/文字/边框映射，增加程序自有的 `forceLight` 变换分支或后处理规则，把背景亮度统一映射到浅色区间、文字映射到深色区间，同时保留层级和品牌强调色。
- 次选：对检测为深色的页面使用反色/色相旋转组合，并对图片、视频、Canvas 做反向处理；该方式只作为兼容回退，因为颜色准确度较差。
- 无论采用哪种方式，都要提供“此页临时还原网页原色”的兼容入口，避免银行、文档编辑器、视频站点因强制换色不可用。该入口默认不改变“跟随程序主题”的全局策略。

### 5.4 CSP 与跨域 CSS

- 不全局关闭页面 CSP，不开放远程调试端口。
- 先验证 DarkReader 对严格 CSP、cross-origin stylesheet 和 CSSOM 的处理。若注入样式被 CSP 阻止，只针对样式响应做最小范围兼容，不放开脚本执行。
- 若跨域 CSS 无法读取，优先使用 DarkReader 的 fetch 桥接并限制为当前页面声明的样式表 URL；不要让任意网页通过本机代理请求内网地址。无法安全取得 CSS 时，对该页回退到简单滤镜或保留可读的高对比样式，并记录诊断。

## 6. 阅读模式

### 6.1 正文提取

使用 Mozilla `@mozilla/readability` 的预编译浏览器版本（Apache-2.0），与应用自带的 `reader.js` 一起打包。流程：

1. 在当前顶层文档注入 Readability；不把页面正文发送到任何外部服务。
2. 克隆 DOM 后解析，避免提取过程破坏原页面。
3. 取得 `title`、`byline`、`siteName`、`content`、`textContent` 和阅读时长所需信息。
4. 将正文中的相对链接、图片地址转换为基于当前页面 URL 的绝对地址；`javascript:` 等危险 URL 在渲染前移除。
5. 通过 `ExecuteScriptAsync` 返回 JSON，或由有限消息桥发送给 C#。消息必须校验当前顶层页面来源和消息类型。

### 6.2 阅读覆盖层

不调用 `NavigateToString` 替换原页面，而是在当前页面插入：

```html
<div id="tte-reader-host" style="all: initial; position: fixed; inset: 0; z-index: 2147483647;">
  <!-- Shadow DOM 内包含工具条与 article -->
</div>
```

- Shadow DOM 隔离原站点样式；宿主使用固定定位、全屏背景和程序 token。
- 工具条提供“返回网页”、字号减小/增大、正文宽度（可选）；主题始终跟随程序。
- 显示标题、来源、作者和正文；链接点击仍交给统一的新窗口/导航策略。
- 退出时直接移除覆盖层，原 DOM、滚动位置、视频/表单状态保留。
- SPA 导航、页面刷新或 WebView2 进程崩溃时自动清除“阅读中”状态，并同步地址栏和菜单勾选。
- 提取失败、正文过短或页面本身是应用界面时，不覆盖原页，只提示“此页面暂不适合阅读模式”。

## 7. 显示模式的具体实现

| 开关 | 作用范围 | 实现方式 | 生效/恢复 |
| --- | --- | --- | --- |
| 网页模式 | 当前标签 | 移除阅读覆盖层，恢复原网页 | 立即 |
| 阅读模式 | 当前标签 | Readability + Shadow DOM 阅读层 | 立即；失败时保留网页 |
| 不显示图片 | 全局网页偏好 | WebView2 `WebResourceRequested` 拦截 IMAGE 上下文；注入 `img/picture { visibility:hidden }` 处理已加载和 `data:` 图片 | 开启立即隐藏并阻止后续请求；关闭后刷新页面恢复图片 |
| 不显示广告/拦截广告 | 全局网页偏好 | 请求层拦截广告域名/URL；CSS 隐藏常见广告容器；允许例外规则 | 元素隐藏立即生效；已加载资源在刷新后彻底消失；误杀时可加例外 |
| 显示书签栏 | 全局外壳设置 | 复用 `ShowBookmarkBar`，同时驱动本地和网页书签区域 | 立即并持久化 |

请求拦截要点：

- 使用 `AddWebResourceRequestedFilter` 注册 `*` 和 IMAGE、SCRIPT、STYLESHEET、XMLHTTPREQUEST、SUB_FRAME、MEDIA 等需要的资源上下文；广告规则若使用 ALL，要避免误拦主文档和下载。
- 在事件处理器中只做快速、内存中的匹配，不进行磁盘 I/O 或网络等待。命中后返回空响应/204 或 WebView2 支持的拦截响应。
- 广告匹配器至少支持：域名精确/后缀、`||domain^`、普通 URL 子串、通配符、`@@` 例外和 `##selector` 元素隐藏。带复杂 `$options` 的规则首版可忽略不支持部分并记录，不宣称完整 ABP 兼容。
- 规则来源：首版随程序提供经过许可证审查的精简规则/自建常见规则；用户可导入自己的规则文件。若后续增加 EasyList 订阅或在线更新，必须先确认许可证、更新频率和隐私影响，不能在未评审时自动下载。
- 不读取本机 Edge/Chrome 的广告过滤扩展数据。

## 8. Edge/Chrome 书签导入

### 8.1 文件发现

只读取 Chromium 书签 JSON，典型位置：

```text
%LOCALAPPDATA%\Microsoft\Edge\User Data\Default\Bookmarks
%LOCALAPPDATA%\Microsoft\Edge\User Data\Profile 1\Bookmarks
%LOCALAPPDATA%\Google\Chrome\User Data\Default\Bookmarks
%LOCALAPPDATA%\Google\Chrome\User Data\Profile 1\Bookmarks
```

同时枚举 `User Data` 下的 `Default`、`Profile *`，并显示配置文件目录名；如能从同目录偏好设置中取得账户显示名，可作为辅助信息，但不依赖它。

读取要求：

- 以 `FileShare.ReadWrite | FileShare.Delete` 打开，避免浏览器运行时文件被占用。
- 主 `Bookmarks` 解析失败时尝试同目录 `Bookmarks.bak`，并在导入结果中说明使用了备份。
- 只读，不写回源文件，不要求关闭 Edge/Chrome。
- 不扫描、不打开 `Login Data`、`Network/Cookies`、`Local State` 中的密钥、History 或密码数据库。

### 8.2 JSON 映射

Chromium 文件核心结构：

```text
roots.bookmark_bar.children[]
roots.other.children[]
roots.synced.children[]
节点 type=url    -> name + url
节点 type=folder -> name + children[]
```

映射规则：

- `bookmark_bar`、`other`、`synced` 分别映射为“书签栏”“其他书签”“移动设备书签”；保留其下的文件夹层级。
- 忽略无法识别的节点和空 URL；仅接受 HTTP(S) 等允许的网页 scheme。`javascript:` 书签不导入。
- 可解析 `date_added` 时保留排序/时间；无法转换时使用原数组顺序，不阻断导入。
- 每次导入在程序书签库中建立 `Edge 导入（yyyy-MM-dd）` 或 `Chrome 导入（yyyy-MM-dd）` 根文件夹，避免直接覆盖现有布局。
- 去重键建议为 `Source + SourceProfileId + 规范化 Url + 目标文件夹`。重复导入同一文件时跳过或更新标题；用户已删除的导入项不应在下次启动时自动复活，只有再次明确导入才处理。
- 导入完成后报告：新增、跳过、失败、使用备份的数量；单个坏节点不应导致整批失败。

### 8.3 自有书签库

使用独立文件：

```text
%APPDATA%\TabTaskExplorer\browser-bookmarks.json
```

建议结构包含 `schemaVersion`、文件夹列表、书签列表和导入批次。保存采用与 `AppSettingsStore` 相同的临时文件 + 原子替换策略。网页收藏星标直接读写该库，不修改 `PinnedPaths`，也不把大量网址塞进 `settings.json`。

## 9. WebView2 体积、数据与跨平台策略

### 9.1 依赖与体积

- 使用系统 **WebView2 Evergreen Runtime**，不下载、不打包 Fixed Version，不携带 `msedgewebview2.exe` 或 Chromium 运行时。
- 新增体积仅为托管程序集、WebView2 loader/interop 和预编译 JS/CSS；具体大小以 Release 产物测量后写入发布说明。
- 微软官方文档给出的在线引导程序约 2 MB，但它只是安装器，不代表程序需要内置该大小的运行时；首版可不捆绑引导程序，只在检测不到运行时时提供官方下载入口。
- 不把 Edge 浏览器安装目录当作 WebView2 运行时路径，不使用用户的 Edge 配置目录。

### 9.2 用户数据目录

WebView2 数据放在可写的本地应用数据目录，例如：

```text
%LOCALAPPDATA%\TabTaskExplorer\WebView2\Default
```

多个标签共享同一 Environment/Profile，但各自拥有 Controller 和会话。不要指向：

- Edge/Chrome 的 `User Data`；
- `Program Files` 等受保护安装目录；
- 程序包内的只读目录。

WebView2 的自动填充、密码、Cookie 和表单数据属于本程序自己的 WebView2 Profile。本方案不迁移、不解密、不展示 Edge/Chrome 密码，也不读取其 Cookie。是否允许 WebView2 提示保存密码可保持其默认行为或后续在设置中单独控制，但与书签导入完全无关。

### 9.3 运行时不可用与非 Windows

Windows 上检测不到运行时时：

- 网页标签显示统一错误页：“缺少 WebView2 运行时”，提供“下载运行时”“用默认浏览器打开当前地址”“重试”。
- 目录标签和其他功能不受影响，不阻止程序启动。
- 运行时初始化失败、用户数据目录被占用或 WebView2 进程崩溃时，只影响网页会话；提供“重新创建网页会话”，必要时降级为外部浏览器。

macOS/Linux：

- `IBrowserPlatformService.IsSupported=false`，注册 `UnsupportedBrowserPlatformService`。
- 不创建 WebView2 控制器，不加载 Windows 专用互操作类型。
- 地址栏仍可识别 URL，但提示“当前平台不支持内置浏览器”，可调用现有外壳启动逻辑交给系统浏览器。
- 本期不实现 WKWebView/WebKitGTK，也不承诺网页书签导入在非 Windows 可用。

## 10. 设置与会话恢复

在 `AppSettings` 增加可空/可默认初始化的 `BrowserPreferences`，避免旧 `settings.json` 反序列化得到 null：

- `SearchEngineUrl`，默认 Bing。
- `BlockImages`，默认 false。
- `BlockAds`，默认 true。
- `EnableForWeb` 或后续站点例外表，首版可不加。
- `ReaderFontScale`，默认 1.0。
- 规则文件路径/订阅信息，首版可为空。

`ShowBookmarkBar` 继续留在根设置；不要新增同义字段。加载时由 `AppSettingsStore.EnsureBrowserSettings` 补齐缺失项并修正非法值。

现有 `OpenTabPaths` 只保存目录，无法恢复网页。新增结构化 `OpenTabLocations`：

```json
[
  { "kind": "path", "value": "D:\\Projects" },
  { "kind": "url", "value": "https://example.com" }
]
```

兼容策略：

- 新字段非空时优先使用；为空时回退旧 `OpenTabPaths`。
- 保存时遍历所有窗口，目录标签写最后浏览目录，网页标签写当前 URL；跨窗口仍取并集，沿用 `SaveOpenTabs` 的思路。
- 首版只恢复 URL 和目录，不恢复 WebView2 前进/后退栈、表单、滚动位置和阅读状态。
- `RestoreLastTabs` 默认值不变；不因为新增浏览器而自动开启会话恢复。

## 11. 预计改动文件

**新增**

```text
src/TabTaskExplorer.Kernel/Models/BrowserModels.cs
src/TabTaskExplorer.Kernel/Abstractions/IBrowserBookmarkImporter.cs
src/TabTaskExplorer.Kernel/Abstractions/IBrowserBookmarkStore.cs
src/TabTaskExplorer.Kernel/Abstractions/IBrowserPlatformService.cs
src/TabTaskExplorer.Kernel/Services/BrowserAddressClassifier.cs
src/TabTaskExplorer.Kernel/Services/ChromiumBookmarksParser.cs
src/TabTaskExplorer.Kernel/Services/JsonBrowserBookmarkStore.cs
src/TabTaskExplorer.Kernel/Services/AdBlockRuleMatcher.cs
src/TabTaskExplorer.Kernel/Services/UnsupportedBrowserPlatformService.cs

src/TabTaskExplorer.App/ViewModels/LocationTabViewModel.cs
src/TabTaskExplorer.App/ViewModels/BrowserTabViewModel.cs
src/TabTaskExplorer.App/ViewModels/BrowserBookmarkItemViewModel.cs
src/TabTaskExplorer.App/Views/BrowserPanel.axaml
src/TabTaskExplorer.App/Views/BrowserPanel.axaml.cs
src/TabTaskExplorer.App/Views/BrowserBookmarkImportDialog.axaml
src/TabTaskExplorer.App/Views/BrowserBookmarkImportDialog.axaml.cs
src/TabTaskExplorer.App/Services/Browser/BrowserThemeBroker.cs
src/TabTaskExplorer.App/Services/Browser/BrowserScriptBridge.cs
src/TabTaskExplorer.App/Services/Browser/BrowserPreferencesService.cs
src/TabTaskExplorer.App/Assets/browser/vendor/darkreader.js
src/TabTaskExplorer.App/Assets/browser/vendor/readability.js
src/TabTaskExplorer.App/Assets/browser/browser-bootstrap.js
src/TabTaskExplorer.App/Assets/browser/reader.css
```

**修改**

- `MainWindowViewModel.cs`：创建位置标签、统一地址导航、选中状态通知、书签集合、主题代理、关闭/会话保存。
- `MainWindow.axaml` / `MainWindow.axaml.cs`：标签标题、地址栏模式切换、浏览器工具条、混合书签栏、网页宿主和快捷键。
- `FileTabViewModel.cs`：仅增加必要的可重写标题/位置/导航钩子或接口实现；目录枚举逻辑尽量不动。
- `AppSettingsStore.cs`：浏览器偏好、结构化会话位置及默认值迁移。
- `TabContract.cs`：增加 Browser 内容类型或标记为 unsupported 的桌面专用镜像，不镜像网页正文。
- `CompositionRoot.cs`：注册书签存储、导入器、规则匹配器、主题/偏好服务和平台实现。
- `TabTaskExplorer.App.csproj`：添加 `Avalonia.Controls.WebView`（首选 12.1.2）及 JS/CSS EmbeddedResource；如走原生回退，再加对齐版本的 `Microsoft.Web.WebView2`。
- `THIRD-PARTY-NOTICES.md`：补充 DarkReader（MIT）、Readability（Apache-2.0）、Avalonia WebView（MIT）及规则文件许可；若修改 DarkReader，保留修改说明。
- `src/TabTaskExplorer.Tests/`：地址分类、Chromium JSON、书签去重、规则匹配、设置迁移测试。

## 12. 测试与验收

### 12.1 自动化测试

在现有 xUnit 工程增加：

1. **地址分类**：Windows 路径、UNC、已存在目录、`file://`、域名、localhost、带空格搜索词、危险 `javascript:` 地址。
2. **Chromium 书签解析**：三层 roots、多层文件夹、URL/ folder 混合、空节点、损坏 JSON、`Bookmarks.bak` 回退、重复导入。
3. **书签存储**：旧设置无浏览器节点、原子保存、重复 URL、非法 scheme、删除后不自动复活。
4. **广告匹配**：`||doubleclick.net^`、URL 通配、例外规则、元素选择器、不支持选项的安全忽略。
5. **会话兼容**：旧 `OpenTabPaths` 仍能恢复；新旧字段同时存在时优先级正确。

JS 阅读提取和主题效果不引入 npm 测试链，使用固定本地 HTML 样本做手工/浏览器 QA；若后续已有 Node 环境，再增加独立脚本测试，不阻塞主构建。

### 12.2 手工验收矩阵

| 场景 | 通过标准 |
| --- | --- |
| 目录 ↔ 网页同标签 | 地址栏输入 URL 后标签序号不变；输入目录路径可回文件列表；目录状态不丢失 |
| 前进/后退 | 网页内部历史正确；网页 history 到边界后可按约定回到原目录；前进可恢复网页 |
| 标签切换 | 切走再回来，页面、滚动位置、输入内容和前进后退历史保留 |
| 多窗口/缩放 | WebView2 不遮挡工具栏和菜单；调整窗口大小无错位、黑屏或残留 |
| 深浅色切换 | 不刷新页面即可变化；导航时无明显白闪；背景、正文、滚动条和阅读层均跟随 token |
| 强制浅色 | 原生深色页面也按评审通过的策略变浅；记录仍异常的站点并建立兼容列表 |
| 阅读模式 | 文章正文可读，原页面不跳转；退出后滚动位置和表单状态保留；失败时有明确提示 |
| 禁图 | 开启后新图片请求被拦截，已显示图片隐藏；关闭并刷新后恢复 |
| 广告 | 测试页中的常见广告请求被拦截、广告容器被隐藏；正常内容和例外规则不被误伤 |
| 书签栏 | 本地目录书签和网页书签可同时显示；开关立即生效；网页收藏可增删 |
| Edge/Chrome 导入 | 浏览器运行中也可读取；嵌套文件夹、重复项、坏文件有正确结果；源文件修改时间和内容不变 |
| 隐私边界 | 进程行为和文件访问不涉及密码库/Cookie 数据库；不使用 Edge 用户数据目录 |
| 运行时缺失 | 主程序和目录功能正常，网页标签给出可操作提示，不崩溃 |
| 非 Windows | 明确不可用，可外部打开；不加载 Windows 专用控件 |
| Web 镜像 | 其他浏览器访问本程序 Web 镜像时只看到标题/URL/状态，不被当作代理读取当前网页 |

## 13. 分阶段落地顺序

### P0：技术探针与边界冻结（先做，不铺业务）

- 接入 `Avalonia.Controls.WebView`，验证 Runtime 检测、用户数据目录、导航和 JS 执行。
- 确认 `IWindowsWebView2PlatformHandle` 能取得 `CoreWebView2`/COM 指针，并注册 IMAGE 与广告请求拦截。
- 验证缓存面板/可见性切换、MenuFlyout/对话框空域、窗口 resize 和标签拖出。
- 用 4 个本地样本验证 DarkReader 深色、浅色强制、CSP、跨域 CSS 和启动白闪。
- 若原生能力不足，立即切换到 WebView2 控制器 + `NativeControlHost` 回退方案。

**出口条件**：上述关键点有可运行 demo 和结论，再确定是否保留 Avalonia 封装；不通过则不进入大规模 UI 改动。

### P1：同标签导航纵切

- Kernel 地址分类与平台不可用实现。
- `LocationTabViewModel`、`BrowserTabViewModel`、最简 `BrowserPanel`。
- 地址栏、前进/后退/刷新、标题、加载状态、运行时缺失页。
- 关闭释放、标签切换保活、会话 URL 恢复。
- 先只允许 HTTP(S) 网页与本地目录两类目标。

**出口条件**：可以在现有标签栏和地址栏流畅地完成目录与网页互转，不影响原有文件操作。

### P2：主题注入

- 主题代理、token 颜色映射、DarkReader 预编译资源和启动脚本。
- 深色完整接入，完成浅色强制策略及兼容站点列表。
- PreferredColorScheme、白闪、CSP/跨域 CSS 处理。
- 主题切换广播到所有后台网页。

**出口条件**：验收页和选定真实站点在深浅色下均可用，主题切换无需刷新。

### P3：阅读模式与显示开关

- Readability 资源、正文提取、Shadow DOM 阅读层。
- 网页/阅读模式切换、字号和主题跟随。
- 禁图、基础广告拦截、显示菜单和全局偏好持久化。
- 书签栏开关与混合展示的前置改造。

**出口条件**：阅读、禁图、广告、书签栏四项可独立开关且互不干扰。

### P4：Edge/Chrome 书签导入与收藏

- 网页书签模型、JSON 存储、导入器和去重。
- 导入对话框、配置文件枚举、错误/备份报告。
- 地址栏星标、书签栏文件夹和网页书签点击。
- 补充第三方许可。

**出口条件**：真实 Edge/Chrome `Bookmarks` 可安全导入，重复导入和浏览器运行场景通过。

### P5：加固与发布

- 多窗口、拖拽、DPI、WebView2 崩溃恢复和内存/休眠策略。
- 结构化会话恢复、日志脱敏和诊断信息（不记录页面中的敏感表单内容）。
- Release 体积测量、安装/绿色版用户数据目录验证。
- 完整回归：文件操作、远程标签、媒体、终端、IDE、Web 镜像。
- 更新 `docs/modern-design/tab-shell-browser-kernel.md` 中“内嵌网页暂无”的旧状态。

## 14. 主要风险与待确认决策

1. **浅色“强制统一”的范围**：DarkReader 现成能力更适合深色；若要求所有站点（尤其原生深色应用页）都严格变成浅色，需要维护自有变换分支或接受反色兼容模式。建议按“普通内容页强制统一，复杂应用页可临时还原”的验收口径推进。
2. **原生控件空域与标签保活**：这是比导航本身更容易返工的部分，必须放在 P0，而不是等全部 ViewModel 完成后处理。
3. **广告拦截覆盖率**：首版应定义为“常见广告请求与容器过滤”，不应承诺与 uBlock Origin 同等能力。完整 EasyList/ABP 兼容可作为后续独立迭代。
4. **DarkReader 站点规则**：API 不自动获得扩展的全部修复规则；初期只带实测覆盖项，避免把完整配置解析误判为零成本。
5. **同槽位跨类型历史**：需要产品确认“网页历史到第一条后是否返回上一个目录”。本方案建议返回，因为它符合同一位置标签的直觉；若不希望离开网页，可改为只在地址栏显式输入目录时返回。
6. **网页书签是否与本地快捷访问完全合并**：本方案只合并顶部展示，不合并左侧导航和底层存储，以降低对现有文件拖拽、粘贴和路径匹配逻辑的影响。

## 15. 参考资料（核实于 2026-12-16）

- Avalonia NativeWebView API：<https://docs.avaloniaui.net/controls/web/nativewebview/>
- Avalonia WebView 环境选项：<https://docs.avaloniaui.net/controls/web/webview-environment>
- `Avalonia.Controls.WebView` 12.1.2：<https://www.nuget.org/packages/Avalonia.Controls.WebView/12.1.2>（包元数据为 MIT，支持 `net10.0`）
- Avalonia WebView 开源说明：<https://avaloniaui.net/blog/the-avalonia-webview-is-going-open-source>
- WebView2 运行时分发：<https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution>
- WebView2 用户数据目录：<https://learn.microsoft.com/microsoft-edge/webview2/concepts/user-data-folder>
- WebView2 请求拦截：<https://learn.microsoft.com/microsoft-edge/webview2/how-to/webresourcerequested>
- WebView2 PreferredColorScheme：<https://learn.microsoft.com/microsoft-edge/webview2/reference/win32/icorewebview2profile>
- DarkReader 网站接入 API：`D:\darkreader\README.md`、`D:\darkreader\index.d.ts`、`D:\darkreader\src\api\index.ts`
- DarkReader 颜色映射：`D:\darkreader\src\inject\dynamic-theme\modify-colors.ts`
- Mozilla Readability：<https://github.com/mozilla/readability>（Apache-2.0）
