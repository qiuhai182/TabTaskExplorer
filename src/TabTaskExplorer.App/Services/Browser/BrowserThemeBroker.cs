using System.Text.Json;

namespace TabTaskExplorer.App.Services.Browser;

/// <summary>程序主题映射到网页的配色配置（与 Themes/Tokens.axaml 的深浅色 token 对应）。</summary>
public sealed class BrowserThemeConfig
{
    /// <summary>是否深色主题。</summary>
    public bool IsDark { get; init; } = true;

    /// <summary>网页背景色（对应 ContentBrush）。</summary>
    public string Background { get; init; } = "#191919";

    /// <summary>网页正文色（对应 TextPrimaryBrush）。</summary>
    public string Text { get; init; } = "#E8E8E8";

    /// <summary>强调色 / 选区色。</summary>
    public string Accent { get; init; } = "#4CC2FF";

    /// <summary>滚动条参考色。</summary>
    public string Scrollbar { get; init; } = "#515151";

    /// <summary>边框参考色。</summary>
    public string Border { get; init; } = "#515151";

    /// <summary>浅色主题下的网页背景（供 DarkReader 浅色方案与强制浅色使用）。</summary>
    public string LightBackground { get; init; } = "#FFFFFF";

    /// <summary>浅色主题下的网页正文色。</summary>
    public string LightText { get; init; } = "#1C1C1C";

    /// <summary>深色主题配置（默认）。</summary>
    public static BrowserThemeConfig Dark { get; } = new BrowserThemeConfig
    {
        IsDark = true,
        Background = "#191919",
        Text = "#E8E8E8",
        Accent = "#4CC2FF",
        Scrollbar = "#515151",
        Border = "#515151",
    };

    /// <summary>浅色主题配置。</summary>
    public static BrowserThemeConfig Light { get; } = new BrowserThemeConfig
    {
        IsDark = false,
        Background = "#FFFFFF",
        Text = "#1C1C1C",
        Accent = "#4A8FD0",
        Scrollbar = "#DCDDDE",
        Border = "#DCDDDE",
    };

    /// <summary>把主题名（Dark / Light）解析为配置。</summary>
    public static BrowserThemeConfig FromThemeName(string? theme)
    {
        return string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase) ? Light : Dark;
    }

    /// <summary>生成注入到网页的配置 JSON 对象字面量。</summary>
    public string ToJsonLiteral()
    {
        return JsonSerializer.Serialize(new
        {
            isDark = this.IsDark,
            background = this.Background,
            text = this.Text,
            accent = this.Accent,
            scrollbar = this.Scrollbar,
            border = this.Border,
            lightBackground = this.LightBackground,
            lightText = this.LightText,
        });
    }
}

/// <summary>
/// 浏览器主题代理：把程序当前主题与 token 颜色广播给所有网页会话。
/// 主题切换时调用 <see cref="ApplyTheme"/>，订阅者通过 <see cref="Changed"/> 立即更新网页，无需刷新页面。
/// </summary>
public sealed class BrowserThemeBroker
{
    private readonly object syncRoot = new object();
    private BrowserThemeConfig current = BrowserThemeConfig.Dark;

    /// <summary>当前主题配置。</summary>
    public BrowserThemeConfig Current
    {
        get
        {
            lock (this.syncRoot)
            {
                return this.current;
            }
        }
    }

    /// <summary>主题变化事件（参数为最新主题配置）。</summary>
    public event EventHandler<BrowserThemeConfig>? Changed;

    /// <summary>按程序主题名（Dark / Light）更新并广播。</summary>
    public void ApplyTheme(string? theme)
    {
        this.ApplyConfig(BrowserThemeConfig.FromThemeName(theme));
    }

    /// <summary>更新为指定主题配置并广播。</summary>
    public void ApplyConfig(BrowserThemeConfig config)
    {
        if (config == null)
        {
            return;
        }
        lock (this.syncRoot)
        {
            this.current = config;
        }
        this.Changed?.Invoke(this, config);
    }

    /// <summary>生成在网页中更新主题的 JS 脚本（调用启动脚本暴露的 __tteTheme.apply）。</summary>
    public static string BuildApplyScript(BrowserThemeConfig config)
    {
        string json = config.ToJsonLiteral();
        return "window.__TTE_THEME__ = " + json + ";"
            + "if (window.__tteTheme) { window.__tteTheme.apply(" + json + "); }";
    }
}
