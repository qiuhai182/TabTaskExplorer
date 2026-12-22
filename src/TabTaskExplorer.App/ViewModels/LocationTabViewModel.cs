using System.Collections.Generic;
using System.ComponentModel;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 位置标签：继承 <see cref="FileTabViewModel"/> 以兼容现有标签槽位、固定、拖拽与文件操作，
/// 同时可在同一标签内切换本地目录与网页模式；网页状态放在独立的 <see cref="BrowserTabViewModel"/> 中。
/// </summary>
public sealed class LocationTabViewModel : FileTabViewModel
{
    private sealed class ModeEntry
    {
        public bool IsWeb;
        public string Value = string.Empty;
    }

    private readonly Func<LocationTabViewModel, BrowserTabViewModel>? browserFactory;
    private readonly Func<string>? searchEngineProvider;
    private readonly List<ModeEntry> modeBackStack = new List<ModeEntry>();
    private readonly List<ModeEntry> modeForwardStack = new List<ModeEntry>();
    private BrowserTabViewModel? browser;
    private bool webActive;

    public LocationTabViewModel(IFileSystemProvider fileSystemProvider, AppSettings appSettings, string openPath,
        DiskScanService? diskScanService, IArchiveService archiveService, AppSettingsStore? settingsStore = null,
        Func<LocationTabViewModel, BrowserTabViewModel>? browserFactory = null,
        Func<string>? searchEngineProvider = null)
        : base(fileSystemProvider, appSettings, openPath, diskScanService, archiveService, settingsStore)
    {
        this.browserFactory = browserFactory;
        this.searchEngineProvider = searchEngineProvider;
        this.PropertyChanged += this.OnOwnPropertyChanged;
    }

    /// <summary>网页会话（首次进入网页模式时懒创建）。</summary>
    public BrowserTabViewModel? Browser
    {
        get { return this.browser; }
    }

    /// <summary>是否处于网页模式。</summary>
    public override bool IsWebMode
    {
        get { return this.webActive; }
    }

    /// <summary>是否处于目录模式。</summary>
    public override bool IsFileMode
    {
        get { return !this.webActive; }
    }

    /// <summary>标签标题：网页模式取网页标题，目录模式取目录标题。</summary>
    public override string Title
    {
        get
        {
            if (this.webActive)
            {
                return this.browser != null ? this.browser.DisplayTitle : "新标签页";
            }
            return base.Title;
        }
        protected set
        {
            base.Title = value;
        }
    }

    /// <summary>标签条统一标题。</summary>
    public override string DisplayTitle
    {
        get
        {
            if (this.webActive)
            {
                return this.browser != null ? this.browser.DisplayTitle : "新标签页";
            }
            return base.Title;
        }
    }

    /// <summary>当前目录路径：网页模式对外为空，避免文件命令误操作底层目录；底层目录通过 <see cref="BaseDirectoryPath"/> 保留。</summary>
    public override string CurrentPath
    {
        get { return this.webActive ? string.Empty : base.CurrentPath; }
        protected set { base.CurrentPath = value; }
    }

    /// <summary>底层目录路径（无论当前是否处于网页模式）。</summary>
    public string BaseDirectoryPath
    {
        get { return base.CurrentPath; }
    }

    /// <summary>当前位置文本：网页模式为完整 URL，目录模式为当前目录路径。</summary>
    public override string LocationText
    {
        get
        {
            if (this.webActive)
            {
                return this.browser != null ? this.browser.Url : string.Empty;
            }
            return base.CurrentPath;
        }
    }

    /// <summary>标签类型：网页模式为 desktop-only 的 browser 类型。</summary>
    public override string Kind
    {
        get { return this.webActive ? TabKinds.Browser : base.Kind; }
    }

    /// <summary>是否可后退：网页模式优先使用网页历史，到边界后回到进入网页前的目录。</summary>
    public override bool CanGoBack
    {
        get
        {
            if (this.webActive)
            {
                return (this.browser != null && this.browser.CanGoBack) || this.modeBackStack.Count > 0;
            }
            return base.CanGoBack;
        }
        protected set
        {
            base.CanGoBack = value;
        }
    }

    /// <summary>是否可前进：目录模式可前进到之前离开的网页。</summary>
    public override bool CanGoForward
    {
        get
        {
            if (this.webActive)
            {
                return (this.browser != null && this.browser.CanGoForward) || this.modeForwardStack.Count > 0;
            }
            return this.modeForwardStack.Count > 0 || base.CanGoForward;
        }
        protected set
        {
            base.CanGoForward = value;
        }
    }

    /// <summary>底部摘要文字：网页模式显示加载/阅读/主机状态。</summary>
    public override string SummaryText
    {
        get
        {
            if (this.webActive)
            {
                return this.browser != null ? this.browser.StatusText : "网页内容仅在桌面端显示";
            }
            return base.SummaryText;
        }
        internal set
        {
            base.SummaryText = value;
        }
    }

    /// <summary>当前会话位置：网页模式返回 URL，目录模式返回路径。</summary>
    public BrowserSessionLocation CurrentSessionLocation
    {
        get
        {
            if (this.webActive && this.browser != null && !string.IsNullOrWhiteSpace(this.browser.Url))
            {
                return new BrowserSessionLocation
                {
                    Kind = BrowserSessionKinds.Url,
                    Value = this.browser.Url,
                    Title = this.DisplayTitle,
                };
            }
            return new BrowserSessionLocation
            {
                Kind = BrowserSessionKinds.Path,
                Value = base.CurrentPath,
                Title = this.Title,
            };
        }
    }

    /// <summary>
    /// 位置标签地址栏宿主实现：包装 LocationTabViewModel 的目录↔网页切换与命令启动逻辑，
    /// 供 AddressDispatcher 统一分派。
    /// </summary>
    private sealed class LocationAddressHost : IAddressHost
    {
        private readonly LocationTabViewModel owner;
        private readonly string? searchEngineOverride;

        public LocationAddressHost(LocationTabViewModel owner, string? searchEngineOverride = null)
        {
            this.owner = owner;
            this.searchEngineOverride = searchEngineOverride;
        }

        public string? SearchEngineUrl
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(this.searchEngineOverride))
                {
                    return this.searchEngineOverride;
                }
                if (this.owner.searchEngineProvider != null)
                {
                    return this.owner.searchEngineProvider();
                }
                return BrowserAddressClassifier.DefaultSearchEngineUrl;
            }
        }

        public string? CurrentBasePath => this.owner.BaseDirectoryPath;

        public void NavigateFilePath(string normalizedPath, bool _)
        {
            this.owner.SwitchToFileMode(normalizedPath);
        }

        public void NavigateCommand(string rawInput)
        {
            if (this.owner.TryOpenAddressInput(rawInput, out string commandMessage)
                && !string.IsNullOrEmpty(commandMessage))
            {
                this.owner.SummaryText = commandMessage;
            }
        }

        public void NavigateUrl(string url, bool _)
        {
            this.owner.EnterWebMode(url);
        }

        public void NavigateSearch(string searchUrl, bool _)
        {
            this.owner.EnterWebMode(searchUrl);
        }
    }

    /// <summary>
    /// 统一地址栏导航入口：按分类结果切换目录或网页模式；命令输入交给系统外壳启动且不切换标签模式。
    /// 目录标签输入 URL 不替换标签、不改变标签序号。
    /// 实际 switch 分派逻辑已收敛到 AddressDispatcher。
    /// </summary>
    public BrowserAddressResult NavigateInput(string input, string? searchEngineUrl = null)
    {
        var host = new LocationAddressHost(this, searchEngineUrl);
        return AddressDispatcher.Dispatch(host, input, newTab: false);
    }

    /// <summary>进入网页模式并导航到指定地址；保留底层目录状态。</summary>
    public void EnterWebMode(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        BrowserTabViewModel session = this.EnsureBrowser();
        if (!this.webActive)
        {
            this.ClearChecked();
            this.modeBackStack.Clear();
            this.modeBackStack.Add(new ModeEntry { IsWeb = false, Value = base.CurrentPath });
            this.modeForwardStack.Clear();
            this.webActive = true;
            this.RaiseModeProperties();
        }
        session.Navigate(url);
        this.RaisePropertyChanged(nameof(Title));
        this.RaiseModeProperties();
    }

    /// <summary>新建网页标签：进入网页模式但暂不导航，显示空白起始页。</summary>
    public void EnterWebTab()
    {
        this.EnsureBrowser();
        if (!this.webActive)
        {
            this.ClearChecked();
            this.modeBackStack.Clear();
            this.modeBackStack.Add(new ModeEntry { IsWeb = false, Value = base.CurrentPath });
            this.modeForwardStack.Clear();
            this.webActive = true;
            this.RaiseModeProperties();
            this.RaisePropertyChanged(nameof(Title));
        }
    }

    /// <inheritdoc />
    public override void OpenPath(string path)
    {
        if (this.webActive)
        {
            this.webActive = false;
            this.modeBackStack.Clear();
            this.modeForwardStack.Clear();
            this.RaiseModeProperties();
            this.RaisePropertyChanged(nameof(Title));
        }
        base.OpenPath(path);
    }

    /// <summary>切回目录模式并打开指定目录；网页会话保留供前进恢复。</summary>
    public void SwitchToFileMode(string path)
    {
        if (this.webActive)
        {
            this.webActive = false;
            this.modeBackStack.Clear();
            this.modeForwardStack.Clear();
            this.RaiseModeProperties();
            this.RaisePropertyChanged(nameof(Title));
        }
        base.OpenPath(path);
    }

    /// <inheritdoc />
    public override void GoBack()
    {
        if (!this.webActive)
        {
            base.GoBack();
            return;
        }
        if (this.browser != null && this.browser.CanGoBack)
        {
            this.browser.GoBack();
            return;
        }
        if (this.modeBackStack.Count == 0)
        {
            return;
        }
        ModeEntry entry = this.modeBackStack[this.modeBackStack.Count - 1];
        this.modeBackStack.RemoveAt(this.modeBackStack.Count - 1);
        if (entry.IsWeb)
        {
            this.ResumeOrNavigate(entry.Value);
            return;
        }
        // 网页历史到边界：回到进入网页前的目录，并把当前网页压入前进栈
        string currentWebUrl = this.browser != null ? this.browser.Url : string.Empty;
        if (!string.IsNullOrEmpty(currentWebUrl))
        {
            this.modeForwardStack.Add(new ModeEntry { IsWeb = true, Value = currentWebUrl });
        }
        this.webActive = false;
        this.RaiseModeProperties();
        this.RaisePropertyChanged(nameof(Title));
        base.OpenPath(entry.Value);
    }

    /// <inheritdoc />
    public override void GoForward()
    {
        if (!this.webActive)
        {
            if (this.modeForwardStack.Count > 0)
            {
                ModeEntry entry = this.modeForwardStack[this.modeForwardStack.Count - 1];
                this.modeForwardStack.RemoveAt(this.modeForwardStack.Count - 1);
                if (entry.IsWeb)
                {
                    this.modeBackStack.Add(new ModeEntry { IsWeb = false, Value = base.CurrentPath });
                    this.webActive = true;
                    this.RaiseModeProperties();
                    this.RaisePropertyChanged(nameof(Title));
                    this.ResumeOrNavigate(entry.Value);
                    return;
                }
                base.OpenPath(entry.Value);
                return;
            }
            base.GoForward();
            return;
        }
        if (this.browser != null && this.browser.CanGoForward)
        {
            this.browser.GoForward();
            return;
        }
        if (this.modeForwardStack.Count == 0)
        {
            return;
        }
        ModeEntry next = this.modeForwardStack[this.modeForwardStack.Count - 1];
        this.modeForwardStack.RemoveAt(this.modeForwardStack.Count - 1);
        if (next.IsWeb)
        {
            this.ResumeOrNavigate(next.Value);
            return;
        }
        string currentWebUrl = this.browser != null ? this.browser.Url : string.Empty;
        if (!string.IsNullOrEmpty(currentWebUrl))
        {
            this.modeBackStack.Add(new ModeEntry { IsWeb = true, Value = currentWebUrl });
        }
        this.webActive = false;
        this.RaiseModeProperties();
        this.RaisePropertyChanged(nameof(Title));
        base.OpenPath(next.Value);
    }

    /// <inheritdoc />
    public override void Refresh()
    {
        if (this.webActive)
        {
            this.browser?.Reload();
            return;
        }
        base.Refresh();
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (this.browser != null)
        {
            this.browser.PropertyChanged -= this.OnBrowserPropertyChanged;
            this.browser.Dispose();
            this.browser = null;
        }
        base.Close();
    }

    /// <inheritdoc />
    public override void FillSnapshot(DebugTabState tabState)
    {
        if (this.webActive)
        {
            // 网页标签只向 Web 镜像暴露标题、URL 与状态，不调用 FillFile，避免泄露底层目录与文件行
            tabState.TabType = TabKinds.Browser;
            tabState.CurrentPath = this.browser != null ? this.browser.Url : string.Empty;
            tabState.TotalRows = 0;
            tabState.CanGoBack = this.CanGoBack;
            tabState.CanGoForward = this.CanGoForward;
            tabState.SummaryText = this.SummaryText;
            return;
        }
        base.FillSnapshot(tabState);
    }

    /// <summary>切换标签到网页模式时同步通知界面刷新地址栏、工具栏与内容区。</summary>
    public void NotifyModeChanged()
    {
        this.RaiseModeProperties();
        this.RaisePropertyChanged(nameof(Title));
    }

    private BrowserTabViewModel EnsureBrowser()
    {
        if (this.browser == null)
        {
            if (this.browserFactory == null)
            {
                throw new InvalidOperationException("未注入网页会话工厂，无法创建内置浏览器会话");
            }
            this.browser = this.browserFactory(this);
            this.browser.PropertyChanged += this.OnBrowserPropertyChanged;
            this.RaisePropertyChanged(nameof(Browser));
        }
        return this.browser;
    }

    /// <summary>
    /// 恢复模式历史中的网页条目：若保活会话仍挂接在同一 URL（例如网页后退到历史起点后返回目录，
    /// 再由前进恢复），只切换模式，不重复导航，避免整页重载并破坏 WebView2 内部历史、滚动与表单状态；
    /// 会话已重建或 URL 不一致时才显式导航。
    /// </summary>
    private void ResumeOrNavigate(string url)
    {
        BrowserTabViewModel session = this.EnsureBrowser();
        if (session.IsHostAttached
            && !string.IsNullOrWhiteSpace(session.Url)
            && string.Equals(session.Url, url, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        session.Navigate(url);
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BrowserTabViewModel.DisplayTitle):
            case nameof(BrowserTabViewModel.Title):
                this.RaisePropertyChanged(nameof(DisplayTitle));
                this.RaisePropertyChanged(nameof(Title));
                this.RaisePropertyChanged(nameof(SummaryText));
                break;
            case nameof(BrowserTabViewModel.Url):
                this.RaisePropertyChanged(nameof(LocationText));
                this.RaisePropertyChanged(nameof(SummaryText));
                break;
            case nameof(BrowserTabViewModel.CanGoBack):
                this.RaisePropertyChanged(nameof(CanGoBack));
                break;
            case nameof(BrowserTabViewModel.CanGoForward):
                this.RaisePropertyChanged(nameof(CanGoForward));
                break;
            case nameof(BrowserTabViewModel.StatusText):
                this.RaisePropertyChanged(nameof(SummaryText));
                break;
        }
    }

    private void OnOwnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CurrentPath))
        {
            this.RaisePropertyChanged(nameof(LocationText));
        }
        else if (e.PropertyName == nameof(Title) && !this.webActive)
        {
            this.RaisePropertyChanged(nameof(DisplayTitle));
        }
    }

    private void RaiseModeProperties()
    {
        this.RaisePropertyChanged(nameof(IsWebMode));
        this.RaisePropertyChanged(nameof(IsFileMode));
        this.RaisePropertyChanged(nameof(DisplayTitle));
        this.RaisePropertyChanged(nameof(LocationText));
        this.RaisePropertyChanged(nameof(CanGoBack));
        this.RaisePropertyChanged(nameof(CanGoForward));
        this.RaisePropertyChanged(nameof(SummaryText));
        this.RaisePropertyChanged(nameof(Kind));
        this.RaisePropertyChanged(nameof(CurrentPath));
    }
}
