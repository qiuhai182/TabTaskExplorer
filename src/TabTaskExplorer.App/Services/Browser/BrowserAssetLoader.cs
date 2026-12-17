using System.Reflection;
using System.Text;

namespace TabTaskExplorer.App.Services.Browser;

/// <summary>浏览器预编译脚本与样式资源读取器（EmbeddedResource 固定 LogicalName）。</summary>
public static class BrowserAssetLoader
{
    private static readonly Lazy<string> Bootstrap = new Lazy<string>(() => Read("browser.bootstrap.js"));
    private static readonly Lazy<string> DarkReader = new Lazy<string>(() => Read("browser.darkreader.js"));
    private static readonly Lazy<string> Readability = new Lazy<string>(() => Read("browser.readability.js"));
    private static readonly Lazy<string> Reader = new Lazy<string>(() => Read("browser.reader.js"));
    private static readonly Lazy<string> ReaderCssAsset = new Lazy<string>(() => Read("browser.reader.css"));

    /// <summary>文档启动脚本（主题防白闪、DarkReader 注入、广告隐藏、消息桥）。</summary>
    public static string BootstrapScript
    {
        get { return Bootstrap.Value; }
    }

    /// <summary>DarkReader 预编译 API 版本。</summary>
    public static string DarkReaderScript
    {
        get { return DarkReader.Value; }
    }

    /// <summary>Mozilla Readability 预编译浏览器版本。</summary>
    public static string ReadabilityScript
    {
        get { return Readability.Value; }
    }

    /// <summary>阅读模式覆盖层脚本。</summary>
    public static string ReaderScript
    {
        get { return Reader.Value; }
    }

    /// <summary>阅读模式样式（注入 Shadow DOM）。</summary>
    public static string ReaderCss
    {
        get { return ReaderCssAsset.Value; }
    }

    /// <summary>
    /// 生成注册到文档创建阶段的主题启动脚本：写入当前主题配置并紧跟启动脚本。
    /// 必须注册在 DarkReader 脚本之后，启动脚本才能在文档创建阶段同步启用主题换色。
    /// </summary>
    public static string BuildDocumentThemeScript(BrowserThemeConfig theme)
    {
        return "window.__TTE_THEME__ = " + theme.ToJsonLiteral() + ";\n" + BootstrapScript;
    }

    /// <summary>生成注入阅读脚本前的配置脚本（阅读样式与主题配置）。</summary>
    public static string BuildReaderConfigScript(BrowserThemeConfig theme)
    {
        return "window.__TTE_THEME__ = " + theme.ToJsonLiteral() + ";"
            + "window.__TTE_READER_CSS__ = " + System.Text.Json.JsonSerializer.Serialize(ReaderCss) + ";";
    }

    /// <summary>生成启用阅读模式的完整脚本（Readability + reader.js + enter）。</summary>
    public static string BuildEnterReaderScript(BrowserThemeConfig theme)
    {
        StringBuilder builder = new StringBuilder();
        builder.Append(BuildReaderConfigScript(theme));
        builder.Append('\n');
        builder.Append(ReadabilityScript);
        builder.Append('\n');
        builder.Append(ReaderScript);
        builder.Append('\n');
        builder.Append("(function(){ try { if (window.__tteReader) { window.__tteReader.enter(); } } catch (e) { } })();");
        return builder.ToString();
    }

    /// <summary>生成退出阅读模式的脚本。</summary>
    public static string BuildExitReaderScript()
    {
        return "if (window.__tteReader) { window.__tteReader.exit(); }";
    }

    /// <summary>
    /// 生成页面加载后的阅读可用性探测脚本：在文档克隆上运行 Readability，不修改当前 DOM；
    /// 返回 JSON 布尔。探测本身抛错或 Readability 无法解析时均返回 false，如实反映不可读。
    /// </summary>
    public static string BuildReaderProbeScript()
    {
        StringBuilder builder = new StringBuilder();
        builder.Append(ReadabilityScript);
        builder.Append('\n');
        builder.Append("(function(){try{");
        builder.Append("var clone=document.cloneNode(true);");
        builder.Append("var article=new Readability(clone,{charThreshold:120}).parse();");
        builder.Append("return !!(article&&article.content&&article.textContent&&article.textContent.trim().length>=120);");
        builder.Append("}catch(e){return false;}})();");
        return builder.ToString();
    }

    /// <summary>生成设置阅读字号的脚本。</summary>
    public static string BuildReaderFontScaleScript(double scale)
    {
        return "if (window.__tteReader) { window.__tteReader.setFontScale(" + scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + "); }";
    }

    /// <summary>生成应用广告隐藏与禁图样式的脚本。</summary>
    public static string BuildAdblockScript(IReadOnlyList<string> selectors, bool blockImages)
    {
        string selectorJson = System.Text.Json.JsonSerializer.Serialize(selectors);
        return "if (window.__tteAdblock) { window.__tteAdblock.apply(" + selectorJson + ", " + (blockImages ? "true" : "false") + "); }";
    }

    private static string Read(string logicalName)
    {
        Assembly assembly = typeof(BrowserAssetLoader).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(logicalName);
        if (stream == null)
        {
            return string.Empty;
        }
        using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
