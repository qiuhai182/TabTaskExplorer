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

    /// <summary>
    /// 生成 WebView2 环境变量 WEBVIEW2_DEFAULT_BACKGROUND_COLOR 使用的 8 位 ARGB 十六进制值（不含 #）。
    /// 该环境变量在浏览器进程启动前固定默认背景色，可避免控制器属性生效前的默认白底闪烁。
    /// </summary>
    public string ToEnvironmentBackgroundColor()
    {
        string text = (this.Background ?? string.Empty).Trim().TrimStart('#');
        if (text.Length == 6 || text.Length == 8)
        {
            bool valid = true;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    valid = false;
                    break;
                }
            }
            if (valid)
            {
                return text.Length == 6 ? "FF" + text.ToUpperInvariant() : text.ToUpperInvariant();
            }
        }
        return "FF191919";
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

    /// <summary>
    /// 生成在网页中更新主题的 JS 脚本（调用启动脚本暴露的 __tteTheme.apply）；
    /// 同时向子框架广播主题，保证已加载的 iframe 与顶层页面保持一致。
    /// </summary>
    public static string BuildApplyScript(BrowserThemeConfig config)
    {
        string json = config.ToJsonLiteral();
        return "window.__TTE_THEME__ = " + json + ";"
            + "if (window.__tteTheme) { window.__tteTheme.apply(window.__TTE_THEME__, true);"
            + " if (window.__tteTheme.broadcast) { window.__tteTheme.broadcast(window.__TTE_THEME__); } }";
    }
}
