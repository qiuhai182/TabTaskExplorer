using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Web.WebView2.Core;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.Services.Browser;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// 内置浏览器面板：在 Windows 上以官方 WebView2 控制器直挂原生子窗口（NativeControlHost 同思路），
/// 支持请求层拦截（禁图 / 广告）、脚本注入（DarkReader / Readability）、消息桥与主题实时切换；
/// 非 Windows 或缺少运行时只显示可操作提示，不影响目录标签与其他功能。
/// </summary>
public partial class BrowserPanel : UserControl, IBrowserHost
{
    private static readonly object EnvironmentLock = new object();
    private const string DefaultBackgroundEnvironmentVariable = "WEBVIEW2_DEFAULT_BACKGROUND_COLOR";
    private static readonly Dictionary<string, Task<CoreWebView2Environment>> EnvironmentTasks =
        new Dictionary<string, Task<CoreWebView2Environment>>(StringComparer.OrdinalIgnoreCase);

    private readonly BrowserNativeWindow nativeWindow = new BrowserNativeWindow();
    private BrowserTabViewModel? viewModel;
    private CoreWebView2Environment? environment;
    private CoreWebView2Controller? controller;
    private CoreWebView2? webView;
    private AdBlockRuleMatcher adBlockMatcher = AdBlockRuleMatcher.CreateDefault();
    private BrowserPreferences currentPreferences = new BrowserPreferences();
    private BrowserThemeConfig currentTheme = BrowserThemeConfig.Dark;
    private BrowserThemeConfig documentTheme = BrowserThemeConfig.Dark;
    private string themeOverrideScriptId = string.Empty;
    private bool documentScriptsReady;
    private bool syncingThemeScript;
    private bool surfaceReady;
    private string loadedRuleFilePath = string.Empty;
    private bool initializing;
    private bool initialized;
    private bool disposed;
    private bool panelActive = true;
    private int lastX = int.MinValue;
    private int lastY = int.MinValue;
    private int lastWidth = int.MinValue;
    private int lastHeight = int.MinValue;
    private bool lastNativeVisible;
    private string pendingNavigateUrl = string.Empty;
    private int navigationGeneration;
    private int autoReaderAttemptedGeneration = -1;

    public BrowserPanel()
    {
        this.InitializeComponent();
        this.DataContextChanged += this.OnPanelDataContextChanged;
        this.AttachedToVisualTree += this.OnPanelAttachedToVisualTree;
        this.DetachedFromVisualTree += this.OnPanelDetachedFromVisualTree;
        this.LayoutUpdated += this.OnPanelLayoutUpdated;
        this.SizeChanged += this.OnPanelSizeChanged;
    }

    /// <summary>面板是否处于当前可见标签（由主窗口在标签切换时调用）。</summary>
    public void SetActive(bool active)
    {
        this.panelActive = active;
        this.IsVisible = active;
        if (!active)
        {
            this.nativeWindow.Hide();
            if (this.controller != null)
            {
                try
                {
                    this.controller.IsVisible = false;
                }
                catch
                {
                    // 忽略已释放控制器的异常
                }
            }
        }
        else
        {
            this.UpdateNativeBounds(true);
        }
    }

    private void OnPanelDataContextChanged(object? sender, EventArgs e)
    {
        if (this.viewModel != null)
        {
            this.viewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        }
        this.viewModel = this.DataContext as BrowserTabViewModel;
        if (this.viewModel != null)
        {
            this.viewModel.PropertyChanged += this.OnViewModelPropertyChanged;
        }
    }

    private void OnPanelAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _ = this.InitializeWebViewAsync();
    }

    private void OnPanelDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // 面板从视觉树移除（关闭标签或窗口关闭）时释放原生会话
        this.Dispose();
    }

    private void OnPanelSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        this.UpdateNativeBounds(true);
    }

    private void OnPanelLayoutUpdated(object? sender, EventArgs e)
    {
        this.UpdateNativeBounds(false);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BrowserTabViewModel.HasError) && this.viewModel != null)
        {
            if (this.viewModel.HasError)
            {
                // 错误状态页显示在 Avalonia 层；隐藏原生子窗口避免遮挡
                this.nativeWindow.Hide();
                if (this.controller != null)
                {
                    try
                    {
                        this.controller.IsVisible = false;
                    }
                    catch
                    {
                        // 忽略已释放控制器
                    }
                }
            }
            else
            {
                // 错误解除（例如点击重试）后按当前就绪状态恢复显示
                this.UpdateNativeBounds(true);
            }
        }
    }

    private async Task InitializeWebViewAsync()
    {
        if (this.disposed || this.initializing || this.initialized || this.viewModel == null)
        {
            return;
        }
        this.initializing = true;
        try
        {
            if (!OperatingSystem.IsWindows() || !this.viewModel.PlatformSupported)
            {
                this.viewModel.ReportError("内置浏览器仅支持 Windows WebView2，可用默认浏览器打开当前地址", false);
                return;
            }
            // 每次初始化重新检测运行时，避免启动时检测失败后永远不可用
            BrowserRuntimeInfo runtime = this.viewModel.RuntimeInfo;
            if (!runtime.IsAvailable)
            {
                this.viewModel.ReportError(string.IsNullOrEmpty(runtime.UnavailableReason) ? "缺少 WebView2 运行时" : runtime.UnavailableReason, true);
                return;
            }

            IntPtr parentHandle = this.ResolveTopLevelHandle();
            if (parentHandle == IntPtr.Zero)
            {
                // 窗口句柄尚未就绪，稍后重试
                Dispatcher.UIThread.Post(() => _ = this.InitializeWebViewAsync(), DispatcherPriority.Background);
                return;
            }
            // 主题配置必须在创建环境和控制器之前确定：通过环境变量与原生子窗口背景色把程序背景色交给启动阶段，
            // 避免控制器属性生效前或首帧绘制前出现默认白底闪烁
            this.currentTheme = this.viewModel.ThemeBroker.Current;
            this.currentPreferences = this.viewModel.Preferences.Clone();
            ApplyEnvironmentBackgroundColor(this.currentTheme);
            BrowserNativeWindow.SetBackgroundColor(ParseBackgroundColor(this.currentTheme.Background));
            if (!this.nativeWindow.Create(parentHandle))
            {
                this.viewModel.ReportError("无法创建网页渲染窗口", false);
                return;
            }

            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TabTaskExplorer", "WebView2", "Default");
            Directory.CreateDirectory(userDataFolder);
            this.environment = await GetOrCreateEnvironmentAsync(userDataFolder);
            if (this.disposed)
            {
                return;
            }
            CoreWebView2Controller createdController = await this.environment.CreateCoreWebView2ControllerAsync(this.nativeWindow.Handle);
            if (this.disposed)
            {
                createdController.Close();
                return;
            }
            this.controller = createdController;
            try
            {
                this.controller.IsVisible = false;
            }
            catch
            {
                // 忽略初始隐藏异常
            }
            this.webView = createdController.CoreWebView2;
            try
            {
                // 禁用 WebView2 默认错误页，避免导航失败时闪现默认白底错误页
                this.webView.Settings.IsBuiltInErrorPageEnabled = false;
            }
            catch
            {
                // 忽略设置异常
            }
            this.currentTheme = this.viewModel.ThemeBroker.Current;
            this.currentPreferences = this.viewModel.Preferences.Clone();
            this.viewModel.ThemeBroker.Changed -= this.OnThemeBrokerChanged;
            this.viewModel.ThemeBroker.Changed += this.OnThemeBrokerChanged;
            this.ReloadRules();
            this.WireWebViewEvents();
            // 先应用控制器默认背景与配色方案（此时尚未注册文档脚本，不执行页面脚本）
            this.ApplyControllerTheme();

            // 文档创建脚本顺序：必须先注册 DarkReader，再注册主题配置 + 启动脚本，
            // 启动脚本才能在文档创建阶段同步启用 DarkReader 并铺设主题遮罩
            await this.webView.AddScriptToExecuteOnDocumentCreatedAsync(BrowserAssetLoader.DarkReaderScript);
            if (this.disposed)
            {
                return;
            }
            BrowserThemeConfig initialTheme = this.currentTheme;
            await this.webView.AddScriptToExecuteOnDocumentCreatedAsync(BrowserAssetLoader.BuildDocumentThemeScript(initialTheme));
            if (this.disposed)
            {
                return;
            }
            this.documentTheme = initialTheme;
            this.documentScriptsReady = true;
            // 注册期间主题可能已经变化，先补齐面向后续文档的主题覆盖脚本
            await this.SyncThemeOverrideScriptAsync();
            if (this.disposed)
            {
                return;
            }

            // 控制器创建时已有的起始 about:blank 文档未经过文档创建脚本，需要在显示前手动注入启动脚本，
            // 让初始空白页也带程序主题背景；后续导航与子框架由已注册的文档创建脚本自动处理
            this.currentTheme = this.viewModel.ThemeBroker.Current;
            this.ApplyControllerTheme();
            await this.ExecuteScriptAsync(BrowserAssetLoader.BuildDocumentThemeScript(this.currentTheme));
            if (this.disposed)
            {
                return;
            }
            this.currentTheme = this.viewModel.ThemeBroker.Current;
            await this.ExecuteScriptAsync(BrowserThemeBroker.BuildApplyScript(this.currentTheme));
            if (this.disposed)
            {
                return;
            }
            this.surfaceReady = true;
            this.initialized = true;
            this.UpdateNativeBounds(true);
            this.viewModel.AttachHost(this);
            if (!string.IsNullOrWhiteSpace(this.pendingNavigateUrl))
            {
                string pending = this.pendingNavigateUrl;
                this.pendingNavigateUrl = string.Empty;
                this.Navigate(pending);
            }
        }
        catch (WebView2RuntimeNotFoundException)
        {
            this.ReleaseWebViewResources();
            this.viewModel?.ReportError("缺少 WebView2 运行时", true);
        }
        catch (Exception error)
        {
            UiLogger.Log("内置浏览器", "初始化 WebView2 失败：" + error.Message);
            this.ReleaseWebViewResources();
            this.viewModel?.ReportError("初始化内置浏览器失败：" + error.Message, false);
        }
        finally
        {
            this.initializing = false;
        }
    }

    private IntPtr ResolveTopLevelHandle()
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        return topLevel?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
    }

    private static Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync(string userDataFolder)
    {
        lock (EnvironmentLock)
        {
            if (EnvironmentTasks.TryGetValue(userDataFolder, out Task<CoreWebView2Environment>? existing)
                && !existing.IsFaulted && !existing.IsCanceled)
            {
                return existing;
            }
            var options = new CoreWebView2EnvironmentOptions
            {
                // --disable-web-security：允许 DarkReader 在嵌入式环境中 fetch 跨域 CSS（CDN 主样式表、
                // 第三方组件皮肤等），否则 DarkReader 只能访问同源样式表，生成的动态换色覆盖不到页面核心结构，
                // 导致"启用但实际不生效"。桌面嵌入式浏览器常见做法（VS Code/Electron 均默认开启）。
                AdditionalBrowserArguments = "--remote-debugging-port=9222 --disable-web-security"
            };
            Task<CoreWebView2Environment> created = CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
            EnvironmentTasks[userDataFolder] = created;
            return created;
        }
    }

    private void WireWebViewEvents()
    {
        CoreWebView2 view = this.webView!;
        view.NavigationStarting += this.OnNavigationStarting;
        view.NavigationCompleted += this.OnNavigationCompleted;
        view.SourceChanged += this.OnSourceChanged;
        view.DocumentTitleChanged += this.OnDocumentTitleChanged;
        view.HistoryChanged += this.OnHistoryChanged;
        view.NewWindowRequested += this.OnNewWindowRequested;
        view.WebMessageReceived += this.OnWebMessageReceived;
        view.ProcessFailed += this.OnProcessFailed;
        view.WebResourceRequested += this.OnWebResourceRequested;
        foreach (CoreWebView2WebResourceContext context in new[]
        {
            CoreWebView2WebResourceContext.Image,
            CoreWebView2WebResourceContext.Script,
            CoreWebView2WebResourceContext.Stylesheet,
            CoreWebView2WebResourceContext.XmlHttpRequest,
            CoreWebView2WebResourceContext.Fetch,
            CoreWebView2WebResourceContext.Media,
            CoreWebView2WebResourceContext.Font,
            // 安全约束：永不拦截主文档导航。
            // WebView2 的 WebResourceContext.Document 同时覆盖主框架和 iframe 文档请求，
            // CoreWebView2WebResourceRequestedEventArgs 未暴露 FrameId/FrameKind 区分两者
            // （已确认最新稳定版 1.0.4370.26 仍无此能力），因此不注册 Document 上下文。
            // iframe 文档本身无法在请求层拦截，但 iframe 内部子资源（script/img/xhr/fetch/font/media/stylesheet）
            // 会被下列上下文捕获。
            CoreWebView2WebResourceContext.Other,
        })
        {
            // 使用三参数重载 + RequestSourceKinds.All：让事件对所有来源（含跨域 iframe、
            // ServiceWorker）都触发。两参数重载只对主框架及其同源 iframe 触发，跨域 iframe
            // 的 script/img/xhr 等会完全漏掉。
            view.AddWebResourceRequestedFilter("*", context, CoreWebView2WebResourceRequestSourceKinds.All);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (this.viewModel == null)
        {
            return;
        }
        // 只允许 HTTP/HTTPS 与 about:blank；阻止其他协议（javascript: / file: 等）进入网页会话
        if (!IsAllowedNavigation(e.Uri))
        {
            e.Cancel = true;
            this.viewModel.ReportError("已阻止不支持的地址：" + e.Uri, false);
            return;
        }
        // 每次新导航递增代次：用于让「默认阅读模式」在同一次页面加载中最多自动进入一次
        this.navigationGeneration++;
        this.ApplyControllerTheme();
        if (this.documentScriptsReady)
        {
            // 导航开始瞬间兜底同步主题覆盖脚本，确保已切换的主题能作用到即将创建的文档
            _ = this.SyncThemeOverrideScriptAsync();
        }
        this.viewModel.UpdateLoading(true);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (this.viewModel == null || this.webView == null)
        {
            return;
        }
        if (e.IsSuccess)
        {
            this.viewModel.ReportNavigationSuccess(this.webView.Source, this.webView.DocumentTitle);
            this.viewModel.UpdateHistory(this.webView.CanGoBack, this.webView.CanGoForward);
            this.ApplyAdblockAndImagesToCurrentDocument();
            this.ApplyThemeToWebView();
            _ = this.ProbeReaderAvailabilityAsync();
        }
        else
        {
            this.viewModel.ReportError("页面加载失败：" + e.WebErrorStatus, false);
        }
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (this.viewModel == null || this.webView == null)
        {
            return;
        }
        this.viewModel.UpdateNavigation(this.webView.Source, null, this.webView.CanGoBack, this.webView.CanGoForward, this.viewModel.IsLoading);
    }

    private void OnDocumentTitleChanged(object? sender, object e)
    {
        if (this.viewModel == null || this.webView == null)
        {
            return;
        }
        this.viewModel.UpdateNavigation(null, this.webView.DocumentTitle, this.webView.CanGoBack, this.webView.CanGoForward, this.viewModel.IsLoading);
    }

    private void OnHistoryChanged(object? sender, object e)
    {
        if (this.viewModel == null || this.webView == null)
        {
            return;
        }
        this.viewModel.UpdateHistory(this.webView.CanGoBack, this.webView.CanGoForward);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // 与主流浏览器一致：新窗口请求改为新标签打开，不再替换当前网页会话。
        // 普通链接点击已由启动脚本捕获并按左键/中键区分前后台；此处兜底 window.open、
        // target="_blank" 动态创建等未经过脚本的弹窗请求。
        e.Handled = true;
        if (this.webView == null || !IsAllowedNavigation(e.Uri))
        {
            return;
        }
        this.viewModel?.RequestOpenWebTab(e.Uri, !e.IsUserInitiated);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (this.viewModel == null || this.webView == null)
        {
            return;
        }
        if (!BrowserScriptBridge.IsAllowedSource(e.Source, this.webView.Source))
        {
            return;
        }
        string body;
        try
        {
            body = e.TryGetWebMessageAsString();
        }
        catch
        {
            body = e.WebMessageAsJson;
        }
        if (!BrowserScriptBridge.TryParse(body, out BrowserScriptMessage message))
        {
            return;
        }
        switch (message.Type)
        {
            case BrowserScriptMessageType.ReaderState:
                this.viewModel.ReportReaderState(message.Active);
                break;
            case BrowserScriptMessageType.ReaderFailed:
                this.viewModel.ReportReaderFailed(message.Reason);
                break;
            case BrowserScriptMessageType.ReaderFontScale:
                this.viewModel.ReportReaderFontScale(message.Scale);
                break;
            case BrowserScriptMessageType.ReaderNavigate:
                if (IsAllowedNavigation(message.Url))
                {
                    _ = this.ExitReaderAndNavigateAsync(message.Url);
                }
                break;
            case BrowserScriptMessageType.OpenLink:
                if (IsAllowedNavigation(message.Url))
                {
                    this.viewModel?.RequestOpenWebTab(message.Url, message.Background);
                }
                break;
        }
    }

    private async Task ExitReaderAndNavigateAsync(string url)
    {
        try
        {
            await this.ExecuteScriptAsync(BrowserAssetLoader.BuildExitReaderScript());
        }
        catch
        {
            // 忽略脚本异常
        }
        this.viewModel?.ReportReaderState(false);
        this.viewModel?.Navigate(url);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        UiLogger.Log("内置浏览器", "WebView2 进程异常：" + e.ProcessFailedKind);
        this.viewModel?.ReportError("网页渲染进程异常退出，可点击「重试」重新创建网页会话", false);
    }

    /// <summary>
    /// 页面加载完成后用 Readability 在 DOM 克隆上探测正文可提取性，
    /// 用于进入阅读模式前更新菜单可用性；探测脚本自身在 Readability 不可用、
    /// 页面正文过短或解析异常时都返回 false，此处如实透传，不再乐观兜底为 true。
    /// 当偏好「默认启用阅读模式」开启且页面可读时，自动进入阅读模式（每次导航只自动尝试一次，
    /// 用户手动切回网页模式后不会被同一次加载的探测再次拉回阅读模式）。
    /// </summary>
    private async Task ProbeReaderAvailabilityAsync()
    {
        if (this.webView == null || this.viewModel == null || this.disposed)
        {
            return;
        }
        string source = this.webView.Source ?? string.Empty;
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }
        try
        {
            string result = await this.webView.ExecuteScriptAsync(BrowserAssetLoader.BuildReaderProbeScript());
            // 探测期间可能已导航到新页面，避免旧页面结果覆盖新页面的可用性状态
            if (this.disposed || this.viewModel == null || this.webView == null
                || !string.Equals(this.webView.Source, source, StringComparison.Ordinal))
            {
                return;
            }
            // 探测脚本在 Readability 不可用、正文过短、解析异常时均返回 false；
            // 这里遇到空或不可解析结果也如实当作不可读，不再乐观兜底。
            bool available = false;
            if (!string.IsNullOrWhiteSpace(result))
            {
                try
                {
                    available = System.Text.Json.JsonSerializer.Deserialize<bool>(result);
                }
                catch (System.Text.Json.JsonException)
                {
                    available = string.Equals(result.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                }
            }
            this.viewModel.ReportReaderAvailability(available);
            if (available
                && this.currentPreferences.ReaderModeByDefault
                && !this.viewModel.IsReaderMode
                && this.autoReaderAttemptedGeneration != this.navigationGeneration)
            {
                this.autoReaderAttemptedGeneration = this.navigationGeneration;
                UiLogger.Log("内置浏览器", "默认阅读模式：页面可读，自动进入阅读模式 地址=" + source);
                this.EnterReader();
            }
        }
        catch
        {
            // 探测失败不影响浏览；用户点击阅读模式时仍会执行完整提取并回报失败原因
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (this.environment == null || this.webView == null || this.disposed)
        {
            return;
        }
        try
        {
            string url = e.Request.Uri;
            if (string.IsNullOrEmpty(url))
            {
                return;
            }
            string resourceType = MapResourceType(e.ResourceContext);
            // 禁图：拦截图片资源请求
            if (this.currentPreferences.BlockImages && e.ResourceContext == CoreWebView2WebResourceContext.Image)
            {
                using MemoryStream empty = new MemoryStream();
                e.Response = this.environment.CreateWebResourceResponse(empty, 204, "No Content", "Content-Type: image/png");
                return;
            }
            // 广告：请求层规则匹配
            if (this.currentPreferences.BlockAds && this.adBlockMatcher.IsBlocked(url, resourceType))
            {
                using MemoryStream empty = new MemoryStream();
                e.Response = this.environment.CreateWebResourceResponse(empty, 403, "Blocked", "Content-Type: text/plain");
            }
        }
        catch
        {
            // 拦截处理器内任何异常都不能影响页面加载
        }
    }

    private static string MapResourceType(CoreWebView2WebResourceContext context)
    {
        switch (context)
        {
            case CoreWebView2WebResourceContext.Image:
                return "image";
            case CoreWebView2WebResourceContext.Script:
                return "script";
            case CoreWebView2WebResourceContext.Stylesheet:
                return "stylesheet";
            case CoreWebView2WebResourceContext.XmlHttpRequest:
            case CoreWebView2WebResourceContext.Fetch:
                return "xhr";
            case CoreWebView2WebResourceContext.Media:
                return "media";
            case CoreWebView2WebResourceContext.Font:
                return "font";
            default:
                return "other";
        }
    }

    private static bool IsAllowedNavigation(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    // ======== IBrowserHost 实现 ========

    public void Navigate(string url)
    {
        if (this.disposed || string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        if (!IsAllowedNavigation(url))
        {
            this.viewModel?.ReportError("已阻止不支持的地址：" + url, false);
            return;
        }
        if (this.webView == null)
        {
            this.pendingNavigateUrl = url;
            return;
        }
        try
        {
            this.webView.Navigate(url);
        }
        catch (Exception error)
        {
            this.viewModel?.ReportError("导航失败：" + error.Message, false);
        }
    }

    public void GoBack()
    {
        try
        {
            if (this.webView != null && this.webView.CanGoBack)
            {
                this.webView.GoBack();
            }
        }
        catch
        {
            // 忽略历史导航异常
        }
    }

    public void GoForward()
    {
        try
        {
            if (this.webView != null && this.webView.CanGoForward)
            {
                this.webView.GoForward();
            }
        }
        catch
        {
            // 忽略历史导航异常
        }
    }

    public void Reload()
    {
        try
        {
            this.webView?.Reload();
        }
        catch
        {
            // 忽略刷新异常
        }
    }

    public void EnterReader()
    {
        BrowserThemeConfig theme = this.currentTheme;
        _ = this.ExecuteScriptAsync(BrowserAssetLoader.BuildEnterReaderScript(theme));
    }

    public void ExitReader()
    {
        _ = this.ExecuteScriptAsync(BrowserAssetLoader.BuildExitReaderScript());
    }

    public void SetRestoreOriginalColors(bool restore)
    {
        string script = "if (window.__tteTheme) { window.__tteTheme.setRestoreOriginal(" + (restore ? "true" : "false") + "); }";
        _ = this.ExecuteScriptAsync(script);
    }

    public void ApplyPreferences(BrowserPreferences preferences)
    {
        bool previousReaderDefault = this.currentPreferences.ReaderModeByDefault;
        this.currentPreferences = preferences.Clone();
        this.ReloadRules();
        this.ApplyAdblockAndImagesToCurrentDocument();
        if (this.webView != null)
        {
            string scaleScript = BrowserAssetLoader.BuildReaderFontScaleScript(this.currentPreferences.ReaderFontScale);
            _ = this.ExecuteScriptAsync(scaleScript);
            // 设置里保存默认显示模式后，立即对当前已打开的网页生效
            if (previousReaderDefault != this.currentPreferences.ReaderModeByDefault)
            {
                if (this.currentPreferences.ReaderModeByDefault)
                {
                    this.autoReaderAttemptedGeneration = -1;
                    _ = this.ProbeReaderAvailabilityAsync();
                }
                else if (this.viewModel != null && this.viewModel.IsReaderMode)
                {
                    this.ExitReader();
                    this.viewModel.ReportReaderState(false);
                }
            }
        }
    }

    public async Task<string> ExecuteScriptAsync(string script)
    {
        if (this.disposed || this.webView == null || string.IsNullOrEmpty(script))
        {
            return string.Empty;
        }
        try
        {
            return await this.webView.ExecuteScriptAsync(script);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }
        this.disposed = true;
        if (this.viewModel != null)
        {
            this.viewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        }
        this.ReleaseWebViewResources();
    }

    /// <summary>释放 WebView2 控制器、原生子窗口与事件订阅（不改变 disposed 标记，可供初始化失败重试复用）。</summary>
    private void ReleaseWebViewResources()
    {
        this.documentScriptsReady = false;
        this.themeOverrideScriptId = string.Empty;
        this.documentTheme = BrowserThemeConfig.Dark;
        this.surfaceReady = false;
        if (this.viewModel != null)
        {
            this.viewModel.ThemeBroker.Changed -= this.OnThemeBrokerChanged;
            this.viewModel.DetachHost(this);
        }
        if (this.webView != null)
        {
            try
            {
                this.webView.NavigationStarting -= this.OnNavigationStarting;
                this.webView.NavigationCompleted -= this.OnNavigationCompleted;
                this.webView.SourceChanged -= this.OnSourceChanged;
                this.webView.DocumentTitleChanged -= this.OnDocumentTitleChanged;
                this.webView.HistoryChanged -= this.OnHistoryChanged;
                this.webView.NewWindowRequested -= this.OnNewWindowRequested;
                this.webView.WebMessageReceived -= this.OnWebMessageReceived;
                this.webView.ProcessFailed -= this.OnProcessFailed;
                this.webView.WebResourceRequested -= this.OnWebResourceRequested;
            }
            catch
            {
                // 忽略释放期异常
            }
            this.webView = null;
        }
        if (this.controller != null)
        {
            try
            {
                this.controller.Close();
            }
            catch
            {
                // 忽略释放期异常
            }
            this.controller = null;
        }
        this.nativeWindow.Destroy();
    }

    // ======== 偏好、主题与规则 ========

    private void ReloadRules()
    {
        AdBlockRuleMatcher matcher = AdBlockRuleMatcher.CreateDefault();
        string rulePath = this.currentPreferences.RuleFilePath;
        if (!string.IsNullOrWhiteSpace(rulePath) && File.Exists(rulePath))
        {
            try
            {
                matcher.AddRules(File.ReadAllText(rulePath));
            }
            catch (Exception error)
            {
                UiLogger.Log("内置浏览器", "读取自定义广告规则失败：" + error.Message);
            }
        }
        this.adBlockMatcher = matcher;
        this.loadedRuleFilePath = rulePath ?? string.Empty;
    }

    private void ApplyAdblockAndImagesToCurrentDocument()
    {
        if (this.webView == null)
        {
            return;
        }
        string pageUrl = this.webView.Source ?? string.Empty;
        IReadOnlyList<string> selectors = this.currentPreferences.BlockAds
            ? this.adBlockMatcher.GetElementHideSelectors(pageUrl)
            : Array.Empty<string>();
        string script = BrowserAssetLoader.BuildAdblockScript(selectors, this.currentPreferences.BlockImages);
        _ = this.ExecuteScriptAsync(script);
    }

    private void ApplyControllerTheme()
    {
        BrowserNativeWindow.SetBackgroundColor(ParseBackgroundColor(this.currentTheme.Background));
        if (this.webView == null || this.controller == null)
        {
            return;
        }
        try
        {
            this.webView.Profile.PreferredColorScheme = this.currentTheme.IsDark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
            this.controller.DefaultBackgroundColor = ParseBackgroundColor(this.currentTheme.Background);
        }
        catch
        {
            // 主题设置失败不影响浏览
        }
    }

    private void ApplyThemeToWebView()
    {
        this.ApplyControllerTheme();
        if (this.webView == null || this.controller == null)
        {
            return;
        }
        _ = this.ExecuteScriptAsync(BrowserThemeBroker.BuildApplyScript(this.currentTheme));
    }

    /// <summary>
    /// 把当前主题同步为面向后续文档创建的持久覆盖脚本：先追加新覆盖脚本，再移除旧覆盖脚本，
    /// 保证任意时刻都有且仅有一份最新主题配置作用于后续导航与子框架。
    /// </summary>
    private async Task SyncThemeOverrideScriptAsync()
    {
        if (this.syncingThemeScript || !this.documentScriptsReady || this.webView == null || this.disposed)
        {
            return;
        }
        this.syncingThemeScript = true;
        try
        {
            while (!this.disposed && this.webView != null)
            {
                BrowserThemeConfig target = this.currentTheme;
                if (string.Equals(target.ToJsonLiteral(), this.documentTheme.ToJsonLiteral(), StringComparison.Ordinal))
                {
                    break;
                }
                string newId;
                try
                {
                    newId = await this.webView.AddScriptToExecuteOnDocumentCreatedAsync(
                        BrowserThemeBroker.BuildApplyScript(target));
                }
                catch
                {
                    break;
                }
                if (this.disposed || this.webView == null)
                {
                    break;
                }
                string oldId = this.themeOverrideScriptId;
                this.themeOverrideScriptId = newId;
                this.documentTheme = target;
                if (!string.IsNullOrEmpty(oldId))
                {
                    try
                    {
                        this.webView.RemoveScriptToExecuteOnDocumentCreated(oldId);
                    }
                    catch
                    {
                        // 忽略移除旧脚本异常
                    }
                }
            }
        }
        finally
        {
            this.syncingThemeScript = false;
        }
    }

    private static void ApplyEnvironmentBackgroundColor(BrowserThemeConfig theme)
    {
        try
        {
            Environment.SetEnvironmentVariable(DefaultBackgroundEnvironmentVariable, theme.ToEnvironmentBackgroundColor());
        }
        catch
        {
            // 环境变量不可用时仍会在控制器创建后立即设置 DefaultBackgroundColor
        }
    }

    private static System.Drawing.Color ParseBackgroundColor(string hex)
    {
        try
        {
            string text = (hex ?? string.Empty).TrimStart('#');
            if (text.Length == 6)
            {
                int r = Convert.ToInt32(text.Substring(0, 2), 16);
                int g = Convert.ToInt32(text.Substring(2, 2), 16);
                int b = Convert.ToInt32(text.Substring(4, 2), 16);
                return System.Drawing.Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
            }
        }
        catch
        {
            // 回落默认背景
        }
        return System.Drawing.Color.FromArgb(255, 25, 25, 25);
    }

    private void OnThemeBrokerChanged(object? sender, BrowserThemeConfig config)
    {
        this.currentTheme = config;
        this.ApplyControllerTheme();
        _ = this.ExecuteScriptAsync(BrowserThemeBroker.BuildApplyScript(this.currentTheme));
        if (this.documentScriptsReady)
        {
            _ = this.SyncThemeOverrideScriptAsync();
        }
    }

    // ======== 原生窗口 bounds 同步 ========

    private void UpdateNativeBounds(bool force)
    {
        if (this.disposed || this.nativeWindow.Handle == IntPtr.Zero)
        {
            return;
        }
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            this.nativeWindow.Hide();
            return;
        }
        bool visible = this.panelActive && this.IsVisible && this.viewModel != null && !this.viewModel.HasError
            && this.surfaceReady && this.controller != null
            && this.Bounds.Width > 1 && this.Bounds.Height > 1;
        if (!visible)
        {
            if (this.lastNativeVisible || force)
            {
                this.lastNativeVisible = false;
                this.nativeWindow.SetBounds(0, 0, 0, 0, false);
                if (this.controller != null)
                {
                    try
                    {
                        this.controller.IsVisible = false;
                    }
                    catch
                    {
                        // 忽略已释放控制器
                    }
                }
            }
            return;
        }
        Point? position = this.TranslatePoint(new Point(0, 0), topLevel);
        if (position == null)
        {
            return;
        }
        double scale = topLevel.RenderScaling <= 0 ? 1.0 : topLevel.RenderScaling;
        int x = (int)Math.Round(position.Value.X * scale);
        int y = (int)Math.Round(position.Value.Y * scale);
        int width = (int)Math.Round(this.Bounds.Width * scale);
        int height = (int)Math.Round(this.Bounds.Height * scale);
        if (!force && this.lastNativeVisible && x == this.lastX && y == this.lastY && width == this.lastWidth && height == this.lastHeight)
        {
            return;
        }
        this.lastX = x;
        this.lastY = y;
        this.lastWidth = width;
        this.lastHeight = height;
        this.lastNativeVisible = true;
        if (this.controller != null)
        {
            try
            {
                // 先配置控制器尺寸与可见性，最后显示原生父窗口，避免暴露未就绪的空白子窗口
                this.controller.Bounds = new System.Drawing.Rectangle(0, 0, width, height);
                this.controller.IsVisible = true;
            }
            catch
            {
                // 忽略 bounds 设置异常
            }
        }
        this.nativeWindow.SetBounds(x, y, width, height, true);
    }

    // ======== 状态页按钮 ========

    private void OnDownloadRuntimeClick(object? sender, RoutedEventArgs e)
    {
        this.viewModel?.OpenExternalUrl(this.viewModel.RuntimeDownloadUrl);
    }

    private void OnOpenExternalClick(object? sender, RoutedEventArgs e)
    {
        if (this.viewModel != null && !this.viewModel.OpenExternal())
        {
            this.viewModel.ReportError("当前没有可打开的有效网页地址", false);
        }
    }

    private void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        if (this.viewModel == null)
        {
            return;
        }
        this.viewModel.ReportError(string.Empty, false);
        if (this.webView != null && this.initialized)
        {
            this.Reload();
            return;
        }
        this.initialized = false;
        _ = this.InitializeWebViewAsync();
    }
}
