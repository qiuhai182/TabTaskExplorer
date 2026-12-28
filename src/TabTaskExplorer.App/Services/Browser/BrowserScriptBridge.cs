using System.Text.Json;

namespace TabTaskExplorer.App.Services.Browser;

/// <summary>网页通过消息桥发回的有限消息类型。</summary>
public enum BrowserScriptMessageType
{
    /// <summary>未知或不受支持的消息（忽略）。</summary>
    Unknown = 0,

    /// <summary>阅读模式状态变化。</summary>
    ReaderState = 1,

    /// <summary>阅读模式提取失败。</summary>
    ReaderFailed = 2,

    /// <summary>阅读字号变化。</summary>
    ReaderFontScale = 3,

    /// <summary>阅读层内点击链接，请求统一导航。</summary>
    ReaderNavigate = 4,

    /// <summary>页面脚本就绪。</summary>
    Ready = 5,

    /// <summary>点击网页链接，请求在新标签页打开。</summary>
    OpenLink = 6,
}

/// <summary>解析后的网页消息。</summary>
public sealed class BrowserScriptMessage
{
    public BrowserScriptMessageType Type { get; init; }

    public bool Active { get; init; }

    public bool Background { get; init; }

    public string Reason { get; init; } = string.Empty;

    public double Scale { get; init; } = 1.0;

    public string Url { get; init; } = string.Empty;
}

/// <summary>
/// 网页脚本消息桥：校验消息来源与类型，只处理有限的白名单消息，
/// 不接受任意脚本指令，不暴露本机文件或程序能力。
/// </summary>
public static class BrowserScriptBridge
{
    private const string ChannelName = "tte";

    /// <summary>解析消息体；非本程序通道、格式错误或未知类型返回 false。</summary>
    public static bool TryParse(string? body, out BrowserScriptMessage message)
    {
        message = new BrowserScriptMessage();
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("channel", out JsonElement channel)
                || channel.ValueKind != JsonValueKind.String
                || !string.Equals(channel.GetString(), ChannelName, StringComparison.Ordinal))
            {
                return false;
            }
            string type = root.TryGetProperty("type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString() ?? string.Empty
                : string.Empty;
            JsonElement payload = root.TryGetProperty("payload", out JsonElement payloadElement)
                ? payloadElement
                : default;
            switch (type)
            {
                case "readerState":
                    message = new BrowserScriptMessage
                    {
                        Type = BrowserScriptMessageType.ReaderState,
                        Active = ReadBool(payload, "active"),
                    };
                    return true;
                case "readerFailed":
                    message = new BrowserScriptMessage
                    {
                        Type = BrowserScriptMessageType.ReaderFailed,
                        Reason = ReadString(payload, "reason"),
                    };
                    return true;
                case "readerFontScale":
                    message = new BrowserScriptMessage
                    {
                        Type = BrowserScriptMessageType.ReaderFontScale,
                        Scale = ReadDouble(payload, "scale", 1.0),
                    };
                    return true;
                case "readerNavigate":
                    message = new BrowserScriptMessage
                    {
                        Type = BrowserScriptMessageType.ReaderNavigate,
                        Url = ReadString(payload, "url"),
                    };
                    return true;
                case "ready":
                    message = new BrowserScriptMessage { Type = BrowserScriptMessageType.Ready };
                    return true;
                case "openLink":
                    message = new BrowserScriptMessage
                    {
                        Type = BrowserScriptMessageType.OpenLink,
                        Url = ReadString(payload, "url"),
                        Background = ReadBool(payload, "background"),
                    };
                    return true;
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 校验消息来源：只接受当前顶层页面同源（同主机）或 about:blank / 空来源的消息，
    /// 防止子框架或外部页面伪造程序消息。
    /// </summary>
    public static bool IsAllowedSource(string? sourceUrl, string? pageUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)
            || sourceUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out Uri? sourceUri))
        {
            return false;
        }
        if (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(pageUrl) || !Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? pageUri))
        {
            return true;
        }
        return string.Equals(sourceUri.Host, pageUri.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadString(JsonElement payload, string name)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static bool ReadBool(JsonElement payload, string name)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(name, out JsonElement value))
        {
            return value.ValueKind == JsonValueKind.True;
        }
        return false;
    }

    private static double ReadDouble(JsonElement payload, string name, double fallback)
    {
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number))
        {
            return number;
        }
        return fallback;
    }
}
