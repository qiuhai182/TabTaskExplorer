using System.Text;
using System.Text.RegularExpressions;
using TabTaskExplorer.Kernel.Abstractions;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 轻量广告规则匹配器：支持请求层规则（||domain^、URL 通配、@@ 例外）与元素隐藏规则（##selector、domain##selector）。
/// 只支持明确的常见规则子集；带未知 $options 的规则会被安全忽略，不宣称完整兼容 ABP/EasyList。
/// </summary>
public sealed class AdBlockRuleMatcher : IAdBlockRuleMatcher
{
    /// <summary>内置精简规则：自建常见广告域名与容器选择器，不含第三方订阅内容。</summary>
    public const string DefaultRulesText =
        "! TabTaskExplorer 内置精简广告规则（自建常见规则）\n"
        + "! --- 海外主流广告网络 ---\n"
        + "||doubleclick.net^\n"
        + "||googlesyndication.com^\n"
        + "||googleadservices.com^\n"
        + "||adservice.google.com^\n"
        + "||amazon-adsystem.com^\n"
        + "||taboola.com^\n"
        + "||outbrain.com^\n"
        + "||criteo.com^\n"
        + "||scorecardresearch.com^\n"
        + "||adnxs.com^\n"
        + "||quantserve.com^\n"
        + "||popads.net^\n"
        + "||propellerads.com^\n"
        + "||ads.youtube.com^\n"
        + "! --- 国内主流广告网络（百度联盟、广点通、360、新浪） ---\n"
        + "||pos.baidu.com^\n"
        + "||cpro.baidu.com^\n"
        + "||cpro2.baidu.com^\n"
        + "||w.baidu.com^\n"
        + "||eclick.baidu.com^\n"
        + "||gdt.qq.com^\n"
        + "||d.gdt.qq.com^\n"
        + "||mat.gtimg.cn^\n"
        + "||analytics.360.cn^\n"
        + "||p.3.cn^\n"
        + "||r.sina.com.cn^\n"
        + "||ad.sina.com.cn^\n"
        + "||common.sohu.com^\n"
        + "! --- 通用元素隐藏 ---\n"
        + "##.adsbygoogle\n"
        + "##.ad-banner\n"
        + "##.ad-container\n"
        + "##.advertisement\n"
        + "##.sponsored-content\n"
        + "##[id^=\"google_ads_iframe\"]\n"
        + "##[id^=\"ad-slot\"]\n"
        + "##[class*=\"ad-banner\"]\n"
        + "##[class*=\"adsbygoogle\"]\n"
        + "! --- 百度联盟容器 ---\n"
        + "###J-union-wrapper\n"
        + "##[id^=\"cpro_\"]\n"
        + "##[class*=\"unionAd_\"]\n"
        + "##[class^=\"unionAd_\"]\n"
        + "##.unionAd\n"
        + "##.cproAd\n"
        + "##[id^=\"union_\"]\n"
        + "##[class*=\"baidu-ad\"]\n"
        + "##[class*=\"bd-ad\"]\n";

    private static readonly HashSet<string> SupportedTypeOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image", "script", "stylesheet", "xmlhttprequest", "subdocument", "media", "font", "other", "object", "ping", "websocket",
    };

    private readonly List<NetworkRule> networkRules = new List<NetworkRule>();
    private readonly List<ElementHideRule> hideRules = new List<ElementHideRule>();
    private readonly List<ElementHideRule> hideExceptions = new List<ElementHideRule>();
    private readonly object syncRoot = new object();

    /// <summary>使用空规则集构造。</summary>
    public AdBlockRuleMatcher()
    {
    }

    /// <summary>使用给定规则文本构造。</summary>
    public AdBlockRuleMatcher(string? rulesText)
    {
        this.AddRules(rulesText);
    }

    /// <summary>使用内置精简规则构造。</summary>
    public static AdBlockRuleMatcher CreateDefault()
    {
        return new AdBlockRuleMatcher(DefaultRulesText);
    }

    /// <inheritdoc />
    public int RuleCount
    {
        get
        {
            lock (this.syncRoot)
            {
                return this.networkRules.Count + this.hideRules.Count;
            }
        }
    }

    /// <summary>追加解析规则文本（多行）。返回实际加载的规则数量。</summary>
    public int AddRules(string? rulesText)
    {
        if (string.IsNullOrWhiteSpace(rulesText))
        {
            return 0;
        }
        int loaded = 0;
        string[] lines = rulesText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        lock (this.syncRoot)
        {
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("!", StringComparison.Ordinal) || line.StartsWith("[", StringComparison.Ordinal))
                {
                    continue;
                }
                if (this.TryAddLine(line))
                {
                    loaded++;
                }
            }
        }
        return loaded;
    }

    /// <inheritdoc />
    public bool IsBlocked(string url, string resourceType)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }
        string type = (resourceType ?? "other").Trim().ToLowerInvariant();
        // 永不拦截主文档与下载导航
        if (type == "document" || type == "main_frame")
        {
            return false;
        }
        lock (this.syncRoot)
        {
            foreach (NetworkRule rule in this.networkRules)
            {
                if (!rule.IsException && rule.Matches(url, type))
                {
                    // 命中普通规则：若存在匹配的例外规则则放行
                    foreach (NetworkRule exception in this.networkRules)
                    {
                        if (exception.IsException && exception.Matches(url, type))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            }
        }
        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetElementHideSelectors(string pageUrl)
    {
        string host = ExtractHost(pageUrl);
        HashSet<string> selectors = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> exceptions = new HashSet<string>(StringComparer.Ordinal);
        lock (this.syncRoot)
        {
            foreach (ElementHideRule rule in this.hideExceptions)
            {
                if (rule.MatchesHost(host))
                {
                    exceptions.Add(rule.Selector);
                }
            }
            foreach (ElementHideRule rule in this.hideRules)
            {
                if (!rule.MatchesHost(host))
                {
                    continue;
                }
                if (exceptions.Contains(rule.Selector))
                {
                    continue;
                }
                selectors.Add(rule.Selector);
            }
        }
        return selectors.ToList();
    }

    private bool TryAddLine(string line)
    {
        // 元素隐藏例外：#@#selector
        int exceptionIndex = line.IndexOf("#@#", StringComparison.Ordinal);
        if (exceptionIndex >= 0)
        {
            string selector = line.Substring(exceptionIndex + 3).Trim();
            if (selector.Length > 0)
            {
                this.hideExceptions.Add(new ElementHideRule(ParseDomains(line.Substring(0, exceptionIndex)), selector));
                return true;
            }
            return false;
        }
        // 元素隐藏：#?# 扩展选择器首版不支持，忽略
        if (line.Contains("#?#", StringComparison.Ordinal))
        {
            return false;
        }
        int hideIndex = line.IndexOf("##", StringComparison.Ordinal);
        if (hideIndex >= 0)
        {
            string selector = line.Substring(hideIndex + 2).Trim();
            if (selector.Length == 0)
            {
                return false;
            }
            this.hideRules.Add(new ElementHideRule(ParseDomains(line.Substring(0, hideIndex)), selector));
            return true;
        }

        bool isException = line.StartsWith("@@", StringComparison.Ordinal);
        string patternPart = isException ? line.Substring(2) : line;
        string[] typeOptions = Array.Empty<string>();
        int optionIndex = patternPart.LastIndexOf('$');
        if (optionIndex > 0)
        {
            string optionsText = patternPart.Substring(optionIndex + 1);
            patternPart = patternPart.Substring(0, optionIndex);
            string[] options = optionsText.Split(',', StringSplitOptions.RemoveEmptyEntries);
            List<string> types = new List<string>();
            foreach (string option in options)
            {
                string trimmedOption = option.Trim();
                if (trimmedOption.Length == 0)
                {
                    continue;
                }
                if (trimmedOption.StartsWith("~", StringComparison.Ordinal))
                {
                    // 否定类型选项首版不支持：安全忽略整条规则
                    return false;
                }
                string normalized = MapTypeOption(trimmedOption);
                if (normalized == null)
                {
                    // 未知选项（third-party / domain= / important 等）：安全忽略整条规则
                    return false;
                }
                types.Add(normalized);
            }
            typeOptions = types.ToArray();
        }
        if (patternPart.Length == 0)
        {
            return false;
        }
        Regex? regex = BuildRegex(patternPart);
        if (regex == null)
        {
            return false;
        }
        this.networkRules.Add(new NetworkRule(regex, typeOptions, isException));
        return true;
    }

    private static string? MapTypeOption(string option)
    {
        if (!SupportedTypeOptions.Contains(option))
        {
            return null;
        }
        string lower = option.ToLowerInvariant();
        if (lower == "xmlhttprequest")
        {
            return "xhr";
        }
        if (lower == "subdocument")
        {
            return "sub_frame";
        }
        if (lower == "object")
        {
            return "other";
        }
        return lower;
    }

    private static string[]? ParseDomains(string domainPart)
    {
        string trimmed = domainPart.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        // 只支持纯域名列表；带 ~ 否定域名的规则首版忽略（返回空数组表示不匹配任何域名）
        if (trimmed.Contains('~', StringComparison.Ordinal))
        {
            return Array.Empty<string>();
        }
        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries);
        for (int index = 0; index < parts.Length; index++)
        {
            parts[index] = parts[index].Trim().ToLowerInvariant();
        }
        return parts;
    }

    private static Regex? BuildRegex(string pattern)
    {
        try
        {
            StringBuilder builder = new StringBuilder();
            string text = pattern;
            int index = 0;
            if (text.StartsWith("||", StringComparison.Ordinal))
            {
                builder.Append(@"^[a-z][a-z0-9+.\-]*://(?:[^/?#]*\.)?");
                index = 2;
            }
            else if (text.StartsWith("|", StringComparison.Ordinal))
            {
                builder.Append('^');
                index = 1;
            }
            int end = text.Length;
            bool endAnchor = false;
            if (end > index && text[end - 1] == '|')
            {
                endAnchor = true;
                end--;
            }
            for (; index < end; index++)
            {
                char current = text[index];
                if (current == '*')
                {
                    builder.Append(".*");
                }
                else if (current == '^')
                {
                    builder.Append(@"(?:[^\w\-.%]|$)");
                }
                else
                {
                    builder.Append(Regex.Escape(current.ToString()));
                }
            }
            if (endAnchor)
            {
                builder.Append('$');
            }
            return new Regex(builder.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return uri.Host.ToLowerInvariant();
        }
        return string.Empty;
    }

    private sealed class NetworkRule
    {
        public NetworkRule(Regex regex, string[] types, bool isException)
        {
            this.Regex = regex;
            this.Types = types;
            this.IsException = isException;
        }

        public Regex Regex { get; }

        public string[] Types { get; }

        public bool IsException { get; }

        public bool Matches(string url, string resourceType)
        {
            if (this.Types.Length > 0 && !this.Types.Contains(resourceType, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
            return this.Regex.IsMatch(url);
        }
    }

    private sealed class ElementHideRule
    {
        public ElementHideRule(string[]? domains, string selector)
        {
            this.Domains = domains;
            this.Selector = selector;
        }

        /// <summary>限制域名列表；null 表示通用规则，空数组表示永不匹配。</summary>
        public string[]? Domains { get; }

        public string Selector { get; }

        public bool MatchesHost(string host)
        {
            if (this.Domains == null)
            {
                return true;
            }
            if (this.Domains.Length == 0 || host.Length == 0)
            {
                return false;
            }
            foreach (string domain in this.Domains)
            {
                if (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
