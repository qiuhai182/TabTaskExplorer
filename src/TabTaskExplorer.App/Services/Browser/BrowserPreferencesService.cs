using System.ComponentModel;
using System.Runtime.CompilerServices;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Services.Browser;

/// <summary>内置浏览器全局偏好（作为 AppSettings.Browser 持久化）。</summary>
public class BrowserPreferences : INotifyPropertyChanged
{
    private string searchEngineUrl = BrowserAddressClassifier.DefaultSearchEngineUrl;
    private bool blockImages = true;
    private bool blockAds = true;
    private bool readerModeByDefault = true;
    private double readerFontScale = 1.0;
    private string ruleFilePath = string.Empty;

    /// <summary>搜索引擎地址模板，{query} 会被替换为编码后的关键字。</summary>
    public string SearchEngineUrl
    {
        get { return this.searchEngineUrl; }
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value)
                ? BrowserAddressClassifier.DefaultSearchEngineUrl
                : value.Trim();
            if (this.searchEngineUrl != normalized)
            {
                this.searchEngineUrl = normalized;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>是否拦截图片请求并隐藏图片（全局网页偏好，默认开启）。</summary>
    public bool BlockImages
    {
        get { return this.blockImages; }
        set
        {
            if (this.blockImages != value)
            {
                this.blockImages = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>是否拦截广告请求并隐藏常见广告容器（默认开启）。</summary>
    public bool BlockAds
    {
        get { return this.blockAds; }
        set
        {
            if (this.blockAds != value)
            {
                this.blockAds = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>页面加载完成后是否默认自动进入阅读模式（默认开启；可在设置或显示模式菜单中手动关闭）。</summary>
    public bool ReaderModeByDefault
    {
        get { return this.readerModeByDefault; }
        set
        {
            if (this.readerModeByDefault != value)
            {
                this.readerModeByDefault = value;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>阅读模式正文字号缩放（0.5 - 2.5）。</summary>
    public double ReaderFontScale
    {
        get { return this.readerFontScale; }
        set
        {
            double clamped = double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : Math.Clamp(value, 0.5, 2.5);
            if (Math.Abs(this.readerFontScale - clamped) > 0.0001)
            {
                this.readerFontScale = clamped;
                this.OnPropertyChanged();
            }
        }
    }

    /// <summary>用户自定义广告规则文件路径（可空；空表示仅使用内置精简规则）。</summary>
    public string RuleFilePath
    {
        get { return this.ruleFilePath; }
        set
        {
            string normalized = (value ?? string.Empty).Trim();
            if (this.ruleFilePath != normalized)
            {
                this.ruleFilePath = normalized;
                this.OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>复制一份偏好快照（用于广播给网页会话）。</summary>
    public BrowserPreferences Clone()
    {
        return new BrowserPreferences
        {
            SearchEngineUrl = this.searchEngineUrl,
            BlockImages = this.blockImages,
            BlockAds = this.blockAds,
            ReaderModeByDefault = this.readerModeByDefault,
            ReaderFontScale = this.readerFontScale,
            RuleFilePath = this.ruleFilePath,
        };
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// 浏览器偏好服务：持有当前偏好，修改后立即广播给所有网页会话并持久化。
/// 书签栏开关继续使用 AppSettings.ShowBookmarkBar，不在这里重复定义。
/// </summary>
public sealed class BrowserPreferencesService
{
    private readonly AppSettings settings;
    private readonly AppSettingsStore settingsStore;

    public BrowserPreferencesService(AppSettings settings, AppSettingsStore settingsStore)
    {
        this.settings = settings;
        this.settingsStore = settingsStore;
        AppSettingsStore.EnsureBrowserSettings(settings);
    }

    /// <summary>当前偏好对象。</summary>
    public BrowserPreferences Preferences
    {
        get { return this.settings.Browser; }
    }

    /// <summary>偏好变化事件（参数为最新偏好快照）。</summary>
    public event EventHandler<BrowserPreferences>? Changed;

    /// <summary>修改禁图开关：立即广播并保存。</summary>
    public void SetBlockImages(bool value)
    {
        if (this.settings.Browser.BlockImages == value)
        {
            return;
        }
        this.settings.Browser.BlockImages = value;
        this.Commit();
    }

    /// <summary>修改广告拦截开关：立即广播并保存。</summary>
    public void SetBlockAds(bool value)
    {
        if (this.settings.Browser.BlockAds == value)
        {
            return;
        }
        this.settings.Browser.BlockAds = value;
        this.Commit();
    }

    /// <summary>修改「默认启用阅读模式」开关：立即广播并保存。</summary>
    public void SetReaderModeByDefault(bool value)
    {
        if (this.settings.Browser.ReaderModeByDefault == value)
        {
            return;
        }
        this.settings.Browser.ReaderModeByDefault = value;
        this.Commit();
    }

    /// <summary>修改阅读字号缩放：立即广播并保存。</summary>
    public void SetReaderFontScale(double value)
    {
        double previous = this.settings.Browser.ReaderFontScale;
        this.settings.Browser.ReaderFontScale = value;
        if (Math.Abs(previous - this.settings.Browser.ReaderFontScale) > 0.0001)
        {
            this.Commit();
        }
    }

    /// <summary>提交并广播当前偏好。</summary>
    public void Commit()
    {
        this.settingsStore.Save(this.settings);
        this.Changed?.Invoke(this, this.settings.Browser.Clone());
    }

    /// <summary>仅广播当前偏好快照（不落盘）：设置窗口直接修改共享设置后，让已打开的网页会话立即同步。</summary>
    public void NotifyChanged()
    {
        this.Changed?.Invoke(this, this.settings.Browser.Clone());
    }
}
