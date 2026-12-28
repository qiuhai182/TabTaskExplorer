using System.ComponentModel;
using System.Runtime.CompilerServices;
using TabTaskExplorer.App.Services.Browser;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 网页会话宿主接口：由 BrowserPanel（WebView2 原生控件适配层）实现，
/// ViewModel 通过它驱动导航、脚本与偏好，不直接依赖 WebView2 类型。
/// </summary>
public interface IBrowserHost
{
    /// <summary>导航到指定 URL。</summary>
    void Navigate(string url);

    /// <summary>后退。</summary>
    void GoBack();

    /// <summary>前进。</summary>
    void GoForward();

    /// <summary>刷新。</summary>
    void Reload();

    /// <summary>进入阅读模式（注入 Readability 并显示覆盖层）。</summary>
    void EnterReader();

    /// <summary>退出阅读模式。</summary>
    void ExitReader();

    /// <summary>设置当前页面是否临时还原网页原色。</summary>
    void SetRestoreOriginalColors(bool restore);

    /// <summary>应用最新浏览器全局偏好（禁图、广告、字号等）。</summary>
    void ApplyPreferences(BrowserPreferences preferences);

    /// <summary>在当前顶层文档执行脚本并返回结果。</summary>
    Task<string> ExecuteScriptAsync(string script);

    /// <summary>销毁会话并释放原生资源。</summary>
    void Dispose();
}

/// <summary>
/// 单个网页标签会话状态：URL、标题、加载状态、前进后退、阅读模式、运行时错误与显示开关。
/// 实际渲染与网络请求由 <see cref="IBrowserHost"/> 承载。
/// </summary>
public sealed class BrowserTabViewModel : INotifyPropertyChanged
{
    private readonly BrowserPreferencesService preferencesService;
    private readonly BrowserThemeBroker themeBroker;
    private readonly IBrowserPlatformService platformService;

    private IBrowserHost? host;
    private string url = string.Empty;
    private string title = string.Empty;
    private bool isLoading;
    private bool canGoBack;
    private bool canGoForward;
    private bool isReaderMode;
    private bool readerAvailable = true;
    private string readerMessage = string.Empty;
    private bool restoreOriginalColors;
    private bool isBookmarked;
    private string errorMessage = string.Empty;
    private bool runtimeMissing;
    private double readerFontScale = 1.0;

    public BrowserTabViewModel(BrowserPreferencesService preferencesService, BrowserThemeBroker themeBroker,
        IBrowserPlatformService platformService)
    {
        this.preferencesService = preferencesService;
        this.themeBroker = themeBroker;
        this.platformService = platformService;
        BrowserRuntimeInfo runtime = platformService.GetRuntimeInfo();
        this.runtimeMissing = !runtime.IsAvailable;
        this.errorMessage = runtime.IsAvailable ? string.Empty : runtime.UnavailableReason;
        this.readerFontScale = preferencesService.Preferences.ReaderFontScale;
        this.preferencesService.Changed += this.OnPreferencesChanged;
        this.themeBroker.Changed += this.OnThemeChanged;
    }

    /// <summary>网页链接或新窗口请求需要另开标签时触发（参数：URL、是否后台打开）。</summary>
    public event Action<string, bool>? OpenWebTabRequested;

    /// <summary>请求主窗口在新标签打开网页链接；background 为 true 时保持当前标签不动。</summary>
    public void RequestOpenWebTab(string url, bool background)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        this.OpenWebTabRequested?.Invoke(url, background);
    }

    /// <summary>当前会话是否已挂接原生宿主。</summary>
    public bool IsHostAttached
    {
        get { return this.host != null; }
    }

    /// <summary>当前 URL。</summary>
    public string Url
    {
        get { return this.url; }
        private set
        {
            if (this.url != value)
            {
                this.url = value ?? string.Empty;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(DisplayTitle));
                this.OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>网页标题。</summary>
    public string Title
    {
        get { return this.title; }
        private set
        {
            if (this.title != value)
            {
                this.title = value ?? string.Empty;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(DisplayTitle));
                this.OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>标签显示标题：网页标题优先，其次 URL，最后「新标签页」。</summary>
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(this.title))
            {
                return this.title;
            }
            if (!string.IsNullOrWhiteSpace(this.url))
            {
                if (Uri.TryCreate(this.url, UriKind.Absolute, out Uri? uri))
                {
                    return uri.Host;
                }
                return this.url;
            }
            return "新标签页";
        }
    }

    /// <summary>是否正在加载。</summary>
    public bool IsLoading
    {
        get { return this.isLoading; }
        private set
        {
            if (this.isLoading != value)
            {
                this.isLoading = value;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>是否可以后退。</summary>
    public bool CanGoBack
    {
        get { return this.canGoBack; }
        private set
        {
            if (this.canGoBack != value)
            {
                this.canGoBack = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>是否可以前进。</summary>
    public bool CanGoForward
    {
        get { return this.canGoForward; }
        private set
        {
            if (this.canGoForward != value)
            {
                this.canGoForward = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>是否处于阅读模式。</summary>
    public bool IsReaderMode
    {
        get { return this.isReaderMode; }
        private set
        {
            if (this.isReaderMode != value)
            {
                this.isReaderMode = value;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(IsWebModeDisplay));
                this.OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>阅读模式当前是否可用（页面提取失败后置 false，导航后恢复）。</summary>
    public bool ReaderAvailable
    {
        get { return this.readerAvailable; }
        private set
        {
            if (this.readerAvailable != value)
            {
                this.readerAvailable = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>阅读模式提示信息（失败原因等）。</summary>
    public string ReaderMessage
    {
        get { return this.readerMessage; }
        private set
        {
            if (this.readerMessage != value)
            {
                this.readerMessage = value;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(HasReaderMessage));
            }
        }
    }

    /// <summary>是否存在阅读提示信息。</summary>
    public bool HasReaderMessage
    {
        get { return !string.IsNullOrEmpty(this.readerMessage); }
    }

    /// <summary>显示模式菜单：是否勾选「网页模式」（与阅读模式互斥）。</summary>
    public bool IsWebModeDisplay
    {
        get { return !this.isReaderMode; }
    }

    /// <summary>此页临时还原网页原色（兼容银行、文档编辑器等对换色敏感的站点）。</summary>
    public bool RestoreOriginalColors
    {
        get { return this.restoreOriginalColors; }
        private set
        {
            if (this.restoreOriginalColors != value)
            {
                this.restoreOriginalColors = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>当前 URL 是否已收藏到网页书签库。</summary>
    public bool IsBookmarked
    {
        get { return this.isBookmarked; }
        set
        {
            if (this.isBookmarked != value)
            {
                this.isBookmarked = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>运行时错误或加载错误信息。</summary>
    public string ErrorMessage
    {
        get { return this.errorMessage; }
        private set
        {
            if (this.errorMessage != value)
            {
                this.errorMessage = value;
                this.OnPropertyChanged();
                this.OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>是否显示错误状态页。</summary>
    public bool HasError
    {
        get { return !string.IsNullOrEmpty(this.errorMessage); }
    }

    /// <summary>是否缺少 WebView2 运行时。</summary>
    public bool RuntimeMissing
    {
        get { return this.runtimeMissing; }
        private set
        {
            if (this.runtimeMissing != value)
            {
                this.runtimeMissing = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>平台是否支持内置浏览器（非 Windows 为 false）。</summary>
    public bool PlatformSupported
    {
        get { return this.platformService.IsSupported; }
    }

    /// <summary>运行时下载地址。</summary>
    public string RuntimeDownloadUrl
    {
        get { return this.platformService.GetRuntimeInfo().DownloadUrl; }
    }

    /// <summary>当前运行时检测结果（每次实时探测）。</summary>
    public BrowserRuntimeInfo RuntimeInfo
    {
        get { return this.platformService.GetRuntimeInfo(); }
    }

    /// <summary>阅读字号缩放。</summary>
    public double ReaderFontScale
    {
        get { return this.readerFontScale; }
        private set
        {
            if (Math.Abs(this.readerFontScale - value) > 0.0001)
            {
                this.readerFontScale = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>状态栏摘要文字。</summary>
    public string StatusText
    {
        get
        {
            if (this.HasError)
            {
                return this.ErrorMessage;
            }
            if (this.IsLoading)
            {
                return "正在加载 " + this.DisplayTitle + "…";
            }
            if (this.IsReaderMode)
            {
                return "阅读模式 · " + this.DisplayTitle;
            }
            if (Uri.TryCreate(this.url, UriKind.Absolute, out Uri? uri))
            {
                return "网页 · " + uri.Host;
            }
            return "网页内容仅在桌面端显示";
        }
    }

    /// <summary>全局偏好服务（供面板读取当前偏好）。</summary>
    public BrowserPreferences Preferences
    {
        get { return this.preferencesService.Preferences; }
    }

    /// <summary>主题代理（供面板订阅主题变化）。</summary>
    public BrowserThemeBroker ThemeBroker
    {
        get { return this.themeBroker; }
    }

    /// <summary>挂接原生宿主：应用当前偏好，并在已有待导航 URL 时立即导航。</summary>
    public void AttachHost(IBrowserHost browserHost)
    {
        this.host = browserHost;
        browserHost.ApplyPreferences(this.preferencesService.Preferences);
        if (!string.IsNullOrWhiteSpace(this.url))
        {
            browserHost.Navigate(this.url);
        }
    }

    /// <summary>解除宿主关联（面板销毁时调用）。</summary>
    public void DetachHost(IBrowserHost browserHost)
    {
        if (object.ReferenceEquals(this.host, browserHost))
        {
            this.host = null;
        }
    }

    /// <summary>导航到指定 URL（由地址栏、书签或标签入口调用）。</summary>
    public void Navigate(string targetUrl)
    {
        string trimmed = (targetUrl ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return;
        }
        this.ErrorMessage = string.Empty;
        this.RuntimeMissing = false;
        this.ReaderMessage = string.Empty;
        this.ReaderAvailable = true;
        this.IsReaderMode = false;
        this.RestoreOriginalColors = false;
        this.Url = trimmed;
        this.IsLoading = true;
        if (this.host != null)
        {
            this.host.SetRestoreOriginalColors(false);
            this.host.Navigate(trimmed);
        }
    }

    /// <summary>后退。</summary>
    public void GoBack()
    {
        if (this.host != null)
        {
            this.host.GoBack();
        }
    }

    /// <summary>前进。</summary>
    public void GoForward()
    {
        if (this.host != null)
        {
            this.host.GoForward();
        }
    }

    /// <summary>刷新。</summary>
    public void Reload()
    {
        if (this.host != null)
        {
            this.host.Reload();
        }
        else if (!string.IsNullOrWhiteSpace(this.url))
        {
            this.Navigate(this.url);
        }
    }

    /// <summary>切换阅读模式。</summary>
    public void SetReaderMode(bool enabled)
    {
        if (enabled)
        {
            if (this.host == null || string.IsNullOrWhiteSpace(this.url))
            {
                return;
            }
            this.ReaderMessage = string.Empty;
            this.ReaderAvailable = true;
            this.host.EnterReader();
            return;
        }
        this.host?.ExitReader();
        this.IsReaderMode = false;
        this.ReaderMessage = string.Empty;
    }

    /// <summary>临时还原 / 恢复当前页面的程序主题换色。</summary>
    public void SetRestoreOriginalColors(bool restore)
    {
        this.RestoreOriginalColors = restore;
        this.host?.SetRestoreOriginalColors(restore);
    }

    /// <summary>调整阅读字号（写入全局偏好并立即应用到当前阅读层）。</summary>
    public void AdjustReaderFontScale(double delta)
    {
        this.preferencesService.SetReaderFontScale(this.preferencesService.Preferences.ReaderFontScale + delta);
    }

    /// <summary>用系统默认浏览器打开当前 URL。</summary>
    public bool OpenExternal()
    {
        return !string.IsNullOrWhiteSpace(this.url) && this.platformService.OpenExternal(this.url);
    }

    /// <summary>用系统默认浏览器打开指定 URL。</summary>
    public bool OpenExternalUrl(string targetUrl)
    {
        return !string.IsNullOrWhiteSpace(targetUrl) && this.platformService.OpenExternal(targetUrl);
    }

    /// <summary>在顶层文档执行脚本。</summary>
    public Task<string> ExecuteScriptAsync(string script)
    {
        return this.host != null ? this.host.ExecuteScriptAsync(script) : Task.FromResult(string.Empty);
    }

    // ======== 宿主回调（由 BrowserPanel 在 UI 线程调用） ========

    /// <summary>导航完成或页面状态更新。</summary>
    public void UpdateNavigation(string? currentUrl, string? currentTitle, bool back, bool forward, bool loading)
    {
        if (!string.IsNullOrWhiteSpace(currentUrl))
        {
            this.Url = currentUrl!;
        }
        if (currentTitle != null)
        {
            this.Title = currentTitle;
        }
        this.CanGoBack = back;
        this.CanGoForward = forward;
        this.IsLoading = loading;
    }

    /// <summary>更新加载状态。</summary>
    public void UpdateLoading(bool loading)
    {
        this.IsLoading = loading;
    }

    /// <summary>更新前进后退可用性。</summary>
    public void UpdateHistory(bool back, bool forward)
    {
        this.CanGoBack = back;
        this.CanGoForward = forward;
    }

    /// <summary>导航成功：清除错误、重置阅读状态。</summary>
    public void ReportNavigationSuccess(string? currentUrl, string? currentTitle)
    {
        this.ErrorMessage = string.Empty;
        this.RuntimeMissing = false;
        this.IsReaderMode = false;
        this.ReaderMessage = string.Empty;
        this.ReaderAvailable = true;
        this.RestoreOriginalColors = false;
        if (!string.IsNullOrWhiteSpace(currentUrl))
        {
            this.Url = currentUrl!;
        }
        if (!string.IsNullOrWhiteSpace(currentTitle))
        {
            this.Title = currentTitle!;
        }
        this.IsLoading = false;
    }

    /// <summary>报告运行时缺失或加载错误。</summary>
    public void ReportError(string message, bool runtimeIsMissing)
    {
        this.ErrorMessage = message ?? string.Empty;
        this.RuntimeMissing = runtimeIsMissing;
        this.IsLoading = false;
    }

    /// <summary>阅读模式状态回报。</summary>
    public void ReportReaderState(bool active)
    {
        this.IsReaderMode = active;
        if (active)
        {
            this.ReaderMessage = string.Empty;
        }
    }

    /// <summary>阅读模式提取失败。</summary>
    public void ReportReaderFailed(string reason)
    {
        this.IsReaderMode = false;
        this.ReaderAvailable = false;
        this.ReaderMessage = string.IsNullOrWhiteSpace(reason) ? "此页面暂不适合阅读模式" : reason;
    }

    /// <summary>页面加载后 Readability 探测回报：仅更新菜单可用性，不改变当前阅读状态。</summary>
    public void ReportReaderAvailability(bool available)
    {
        if (this.IsReaderMode)
        {
            return;
        }
        this.ReaderAvailable = available;
    }

    /// <summary>阅读字号回报。</summary>
    public void ReportReaderFontScale(double scale)
    {
        this.ReaderFontScale = Math.Clamp(scale, 0.5, 2.5);
    }

    /// <summary>销毁会话：解除订阅并释放原生宿主。</summary>
    public void Dispose()
    {
        this.preferencesService.Changed -= this.OnPreferencesChanged;
        this.themeBroker.Changed -= this.OnThemeChanged;
        IBrowserHost? currentHost = this.host;
        this.host = null;
        currentHost?.Dispose();
    }

    private void OnPreferencesChanged(object? sender, BrowserPreferences preferences)
    {
        this.ReaderFontScale = preferences.ReaderFontScale;
        this.host?.ApplyPreferences(preferences);
    }

    private void OnThemeChanged(object? sender, BrowserThemeConfig config)
    {
        // 面板自身订阅主题代理并执行脚本；这里只保持状态同步
        this.OnPropertyChanged(nameof(StatusText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
