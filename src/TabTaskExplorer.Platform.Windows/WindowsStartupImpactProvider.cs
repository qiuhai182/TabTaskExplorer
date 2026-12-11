// 来源：WinRust rtaskmgr-win32/src/startup.rs（启动性能事件读取思路）
// Copyright (c) 2026 Lemxy, MIT OR Apache-2.0；已修改为 C#，并改为 XML 解析、明确错误状态、限频与保守匹配。

using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// 从 Microsoft-Windows-Diagnostics-Performance/Operational 读取启动性能事件。
/// 使用事件 XML 的 EventData，不依赖 wevtutil 的本地化文本；只读，不修改启动项。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupImpactProvider : IStartupImpactProvider
{
    /// <summary>Windows 启动性能诊断通道。</summary>
    public const string ChannelName = "Microsoft-Windows-Diagnostics-Performance/Operational";

    /// <summary>默认刷新间隔；间隔内复用上次结果，包括明确的权限/不可用错误。</summary>
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(30);

    private const int AbsoluteMaxEvents = 512;
    private const int ReadDeadlineSeconds = 12;

    // 100=整次启动，101=应用，102=驱动，103=服务，106=后台优化，109=设备初始化。
    // 104/105/107/108 是核心/预取/策略，不能可靠关联到普通启动项；2xx/3xx 属于关机/待机。
    private static readonly int[] SupportedEventIds = { 100, 101, 102, 103, 106, 109 };

    private static readonly string Query =
        "*[System[(EventID=100 or EventID=101 or EventID=102 or EventID=103 or EventID=106 or EventID=109)]]";

    private readonly TimeProvider timeProvider;
    private readonly TimeSpan refreshInterval;
    private readonly SemaphoreSlim readGate = new SemaphoreSlim(1, 1);

    private StartupImpactReadResult? cachedResult;
    private int cachedRequestedMaxEvents;
    private DateTimeOffset lastReadStartedAt;

    /// <summary>使用系统时间和默认 30 秒限频创建提供器。</summary>
    public WindowsStartupImpactProvider()
        : this(TimeProvider.System, DefaultRefreshInterval)
    {
    }

    /// <summary>可注入时间源与刷新间隔，主要用于验证限频；不读取真实事件直至调用读取方法。</summary>
    public WindowsStartupImpactProvider(TimeProvider timeProvider, TimeSpan refreshInterval)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.refreshInterval = refreshInterval < TimeSpan.Zero ? TimeSpan.Zero : refreshInterval;
    }

    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public string PlatformText => "Windows 启动性能事件（Diagnostics-Performance/Operational）";

    /// <inheritdoc />
    public Task<StartupImpactReadResult> ReadRecentAsync(
        int maxEvents = 256,
        CancellationToken cancellationToken = default)
    {
        // 事件日志 API 是同步的，统一放到后台，避免 UI 线程等待。
        return Task.Run(() => this.ReadRecent(maxEvents, cancellationToken), CancellationToken.None);
    }

    /// <inheritdoc />
    public StartupImpactReadResult ReadRecent(int maxEvents = 256)
    {
        return this.ReadRecent(maxEvents, CancellationToken.None);
    }

    private StartupImpactReadResult ReadRecent(int maxEvents, CancellationToken cancellationToken)
    {
        int requested = Math.Clamp(maxEvents <= 0 ? 256 : maxEvents, 1, AbsoluteMaxEvents);
        if (!OperatingSystem.IsWindows())
        {
            return Failure(StartupImpactReadStatus.Unsupported, "当前平台不支持 Windows 启动性能事件。");
        }

        try
        {
            this.readGate.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (ObjectDisposedException)
        {
            return Failure(StartupImpactReadStatus.LogUnavailable, "事件读取器已释放。");
        }

        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            DateTimeOffset now = this.timeProvider.GetUtcNow();
            if (this.cachedResult != null &&
                requested <= this.cachedRequestedMaxEvents &&
                now - this.lastReadStartedAt < this.refreshInterval)
            {
                return CopyCached(this.cachedResult, requested);
            }

            this.lastReadStartedAt = now;
            StartupImpactReadResult fresh = this.ReadRecentCore(requested, cancellationToken);
            fresh.RetrievedAt = this.timeProvider.GetUtcNow();
            fresh.IsCached = false;

            // 取消不缓存；成功（包括超时取得的部分结果）、权限、无事件、空日志和解析失败均在限频内复用，
            // 避免界面反复刷新时重复查询事件日志。
            if (fresh.Status != StartupImpactReadStatus.Canceled &&
                !cancellationToken.IsCancellationRequested)
            {
                this.cachedResult = fresh;
                this.cachedRequestedMaxEvents = requested;
            }

            return CopyCached(fresh, requested, markCached: false);
        }
        finally
        {
            this.readGate.Release();
        }
    }

    private StartupImpactReadResult ReadRecentCore(int maxEvents, CancellationToken cancellationToken)
    {
        List<StartupImpactInfo> events = new List<StartupImpactInfo>();
        int visited = 0;
        int malformed = 0;
        DateTime deadline = DateTime.UtcNow.AddSeconds(ReadDeadlineSeconds);

        try
        {
            EventLogQuery query = new EventLogQuery(ChannelName, PathType.LogName, Query)
            {
                ReverseDirection = true,
                TolerateQueryErrors = false,
            };

            using EventLogReader reader = new EventLogReader(query);
            while (visited < maxEvents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                EventRecord? record;
                try
                {
                    TimeSpan wait = remaining < TimeSpan.FromSeconds(2)
                        ? remaining
                        : TimeSpan.FromSeconds(2);
                    record = reader.ReadEvent(wait);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                if (record == null)
                {
                    break;
                }

                visited++;
                using (record)
                {
                    try
                    {
                        string xml = record.ToXml();
                        StartupImpactInfo? impact = ParseEventXml(xml);
                        if (impact == null || !SupportedEventIds.Contains(impact.EventId))
                        {
                            malformed++;
                            continue;
                        }

                        events.Add(impact);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        malformed++;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException error)
        {
            return AccessDenied(error);
        }
        catch (EventLogException error)
        {
            if (IsAccessDenied(error.HResult))
            {
                return AccessDenied(error);
            }

            return Failure(
                StartupImpactReadStatus.LogUnavailable,
                "无法读取启动性能事件日志（通道不存在、事件日志服务不可用或查询失败）：" + error.Message);
        }
        catch (System.Security.SecurityException error)
        {
            return AccessDenied(error);
        }
        catch (PlatformNotSupportedException error)
        {
            return Failure(StartupImpactReadStatus.Unsupported, "当前系统不支持事件日志读取：" + error.Message);
        }
        catch (Exception error) when (IsAccessDenied(error.HResult))
        {
            return AccessDenied(error);
        }
        catch (Exception error)
        {
            return Failure(StartupImpactReadStatus.LogUnavailable, "读取启动性能事件失败：" + error.Message);
        }

        IReadOnlyList<StartupImpactInfo> sorted = StartupImpactMatcher.OrderRecentFirst(events);
        if (sorted.Count == 0)
        {
            if (visited > 0 && malformed > 0)
            {
                return Failure(
                    StartupImpactReadStatus.InvalidData,
                    "事件日志可访问，但最近 " + visited + " 条事件无法解析；未生成任何耗时数据。");
            }

            return Failure(
                StartupImpactReadStatus.NoEvents,
                "最近没有可读取的启动性能事件；无记录，而不是启动耗时为 0。");
        }

        StartupImpactReadResult result = new StartupImpactReadResult
        {
            Status = StartupImpactReadStatus.Success,
            Events = sorted,
            Message = malformed > 0
                ? "已读取 " + sorted.Count + " 条启动性能事件；" + malformed + " 条事件无法解析，已跳过。"
                : string.Empty,
        };

        if (DateTime.UtcNow >= deadline && visited < maxEvents)
        {
            result.Message = "事件读取达到 " + ReadDeadlineSeconds + " 秒上限，以下为已取得的部分记录。";
        }

        return result;
    }

    /// <summary>解析单条事件 XML；事件 ID 不受支持或 XML 缺少基本结构时返回 null。</summary>
    public static StartupImpactInfo? ParseEventXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            XDocument document = XDocument.Parse(xml, LoadOptions.None);
            XElement? eventElement = document.Root?.Name.LocalName == "Event"
                ? document.Root
                : document.Descendants().FirstOrDefault(static e => e.Name.LocalName == "Event");
            return eventElement == null ? null : ParseEventElement(eventElement);
        }
        catch (Exception error) when (error is System.Xml.XmlException or FormatException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>解析包含多个 Event 元素的 XML，并按事件时间从新到旧排序；坏事件被跳过。</summary>
    public static IReadOnlyList<StartupImpactInfo> ParseEventsXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return Array.Empty<StartupImpactInfo>();
        }

        try
        {
            XDocument document = XDocument.Parse(xml, LoadOptions.None);
            List<StartupImpactInfo> events = new List<StartupImpactInfo>();
            IEnumerable<XElement> eventElements = document.Root?.Name.LocalName == "Event"
                ? new[] { document.Root }
                : document.Descendants().Where(static e => e.Name.LocalName == "Event");

            foreach (XElement element in eventElements)
            {
                StartupImpactInfo? impact = ParseEventElement(element);
                if (impact != null)
                {
                    events.Add(impact);
                }
            }

            return StartupImpactMatcher.OrderRecentFirst(events);
        }
        catch (Exception error) when (error is System.Xml.XmlException or FormatException or OverflowException)
        {
            return Array.Empty<StartupImpactInfo>();
        }
    }

    /// <summary>
    /// 把明确字段转换为毫秒：默认诊断事件时间字段为毫秒；以 100ns、Microseconds、Seconds 结尾的字段按名称换算。
    /// 未知 usage/count 字段不得调用本方法。
    /// </summary>
    public static double? ConvertDurationToMilliseconds(string? fieldName, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue) || !double.TryParse(
                rawValue.Trim(), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double value) || value < 0 || double.IsNaN(value) || double.IsInfinity(value))
        {
            return null;
        }

        string name = fieldName ?? string.Empty;
        if (name.EndsWith("100ns", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("100Ns", StringComparison.Ordinal))
        {
            return value / 10_000d;
        }

        if (name.EndsWith("Microseconds", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Microsecond", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Us", StringComparison.OrdinalIgnoreCase))
        {
            return value / 1_000d;
        }

        if (name.EndsWith("Seconds", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("Milliseconds", StringComparison.OrdinalIgnoreCase))
        {
            return value * 1_000d;
        }

        // 无后缀时只接受已核实的 Diagnostics-Performance 耗时字段。
        // CpuUsage、DiskUsage、ThreadTime 等名称可能是占用率、计数或未知单位，不能默认当成毫秒。
        if (name.Equals("TotalTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DeviceTotalTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("BootTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DegradationTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DeviceDegradationTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("BootPostBootTime", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MainPathBootTime", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("TimeMs", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("DurationMs", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        return null;
    }

    private static StartupImpactInfo? ParseEventElement(XElement eventElement)
    {
        XElement? system = eventElement.Elements().FirstOrDefault(static e => e.Name.LocalName == "System");
        if (system == null)
        {
            return null;
        }

        string eventIdText = GetElementValue(system, "EventID");
        if (!int.TryParse(eventIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eventId) ||
            !SupportedEventIds.Contains(eventId))
        {
            return null;
        }

        Dictionary<string, string> data = ReadEventData(eventElement);
        StartupImpactInfo impact = new StartupImpactInfo
        {
            EventId = eventId,
            Name = NullIfEmpty(FirstValue(data, "Name", "FileName", "ServiceName", "DeviceName")),
            FriendlyName = NullIfEmpty(FirstValue(data, "FriendlyName", "DeviceFriendlyName")),
            Publisher = NullIfEmpty(FirstValue(data, "CompanyName", "Publisher")),
            ProductName = NullIfEmpty(FirstValue(data, "ProductName")),
            ExecutablePath = NullIfEmpty(FirstValue(data, "Path", "FilePath", "ImagePath")),
            CommandLine = NullIfEmpty(FirstValue(data, "CommandLine", "Command")),
            TaskPath = NullIfEmpty(FirstValue(data, "TaskPath", "TaskName")),
            TotalMilliseconds = ReadDuration(data, "TotalTime", "DeviceTotalTime", "BootTime"),
            DegradationMilliseconds = ReadDuration(data, "DegradationTime", "DeviceDegradationTime"),
            BootPostMilliseconds = ReadDuration(data, "BootPostBootTime"),
            DiskMilliseconds = ReadDuration(data,
                "DiskTimeMs", "DiskDurationMs", "DiskTime100ns", "DiskDuration100ns",
                "DiskTimeMicroseconds", "DiskTimeSeconds"),
            CpuMilliseconds = ReadDuration(data,
                "CpuTimeMs", "CPUTimeMs", "CpuDurationMs", "CpuTime100ns", "CPUTime100ns",
                "CpuTimeMicroseconds", "CpuTimeSeconds"),
            RawEventSummary = BuildRawSummary(eventId, data),
        };

        string? recordId = GetElementValue(system, "EventRecordID");
        if (long.TryParse(recordId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedRecordId))
        {
            impact.EventRecordId = parsedRecordId;
        }

        string? systemTime = GetTimeCreated(system);
        if (!TryParseTimestamp(systemTime, out DateTimeOffset timestamp) &&
            data.TryGetValue("StartTime", out string? startTime))
        {
            TryParseTimestamp(startTime, out timestamp);
        }

        if (timestamp != default)
        {
            impact.Timestamp = timestamp;
        }

        if (string.IsNullOrEmpty(impact.ExecutablePath) &&
            string.IsNullOrEmpty(impact.CommandLine) &&
            LooksLikePath(impact.Name))
        {
            impact.ExecutablePath = impact.Name;
        }

        if (!string.IsNullOrEmpty(impact.TaskPath) &&
            !impact.TaskPath.StartsWith("\\", StringComparison.Ordinal))
        {
            // TaskName 可能只是叶子名称；保留在 Name/摘要中，不把它误当成完整任务路径。
            impact.TaskPath = null;
        }

        return impact;
    }

    private static Dictionary<string, string> ReadEventData(XElement eventElement)
    {
        Dictionary<string, string> data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement dataElement in eventElement.Descendants().Where(static e => e.Name.LocalName == "Data"))
        {
            string? name = dataElement.Attribute("Name")?.Value;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            string value = dataElement.Value.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            // 同名字段在不同事件模板中理论上不应重复；保留第一个非空值，避免后续空值覆盖。
            if (!data.ContainsKey(name))
            {
                data[name] = value;
            }
        }

        return data;
    }

    private static string GetElementValue(XElement parent, string localName)
    {
        return parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim() ?? string.Empty;
    }

    private static string GetTimeCreated(XElement system)
    {
        XElement? timeCreated = system.Elements().FirstOrDefault(static e => e.Name.LocalName == "TimeCreated");
        return timeCreated?.Attribute("SystemTime")?.Value.Trim() ?? string.Empty;
    }

    private static bool TryParseTimestamp(string? text, out DateTimeOffset timestamp)
    {
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private static string FirstValue(IReadOnlyDictionary<string, string> data, params string[] names)
    {
        foreach (string name in names)
        {
            if (data.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static double? ReadDuration(IReadOnlyDictionary<string, string> data, params string[] names)
    {
        foreach (string name in names)
        {
            if (data.TryGetValue(name, out string? raw))
            {
                double? milliseconds = ConvertDurationToMilliseconds(name, raw);
                if (milliseconds.HasValue)
                {
                    return milliseconds;
                }
            }
        }

        return null;
    }

    private static string BuildRawSummary(int eventId, IReadOnlyDictionary<string, string> data)
    {
        // 只取诊断所需的白名单字段，避免把任意 EventData（可能含敏感命令行）写入摘要或日志。
        string[] fields =
        {
            "Name", "FileName", "ServiceName", "FriendlyName", "CompanyName", "ProductName",
            "TotalTime", "DegradationTime", "BootTime", "MainPathBootTime", "BootPostBootTime",
            "Path", "TaskPath", "TaskName", "CpuUsage", "DiskUsage", "ThreadTime",
            "DiskTimeMs", "CpuTimeMs", "DiskTime100ns", "CpuTime100ns",
        };

        StringBuilder builder = new StringBuilder();
        builder.Append("EventID=").Append(eventId.ToString(CultureInfo.InvariantCulture));
        foreach (string field in fields)
        {
            if (!data.TryGetValue(field, out string? value) || value.Length == 0)
            {
                continue;
            }

            if (builder.Length > 900)
            {
                builder.Append(";…");
                break;
            }

            builder.Append("; ").Append(field).Append('=').Append(value);
        }

        return builder.ToString();
    }

    private static string? NullIfEmpty(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool LooksLikePath(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        return value.Contains('\\') || value.Contains('/') ||
               value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static StartupImpactReadResult CopyCached(
        StartupImpactReadResult source,
        int requested,
        bool markCached = true)
    {
        IReadOnlyList<StartupImpactInfo> events = source.Events.Count > requested
            ? source.Events.Take(requested).ToList()
            : source.Events;

        return new StartupImpactReadResult
        {
            Status = source.Status,
            Message = source.Message,
            Events = events,
            RetrievedAt = source.RetrievedAt,
            IsCached = markCached || source.IsCached,
        };
    }

    private static StartupImpactReadResult Failure(StartupImpactReadStatus status, string message)
    {
        return new StartupImpactReadResult
        {
            Status = status,
            Message = message,
            Events = Array.Empty<StartupImpactInfo>(),
        };
    }

    private static StartupImpactReadResult AccessDenied(Exception error)
    {
        return Failure(
            StartupImpactReadStatus.AccessDenied,
            "无权读取启动性能事件日志。可由管理员运行，或将当前用户加入事件日志读取组后重试；不会请求提权。" +
            "系统原因：" + error.Message);
    }

    private static StartupImpactReadResult Cancelled()
    {
        return Failure(StartupImpactReadStatus.Canceled, "启动性能事件读取已取消。");
    }

    private static bool IsAccessDenied(int hResult)
    {
        return hResult == unchecked((int)0x80070005) || hResult == 5;
    }
}
