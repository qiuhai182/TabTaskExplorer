using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>连接状态筛选：全部、仅监听、仅已建立连接；UDP 没有这两种 TCP 状态。</summary>
public enum NetworkEndpointStateFilter
{
    /// <summary>不按状态过滤。</summary>
    All = 0,

    /// <summary>只显示处于 Listen 状态的 TCP 端点。</summary>
    Listening = 1,

    /// <summary>只显示处于 Established 状态的 TCP 端点。</summary>
    Connected = 2
}

/// <summary>协议筛选：全部或四种精确协议。</summary>
public enum NetworkEndpointProtocolFilter
{
    /// <summary>显示全部协议。</summary>
    All = 0,

    /// <summary>仅 IPv4 TCP。</summary>
    Tcp = 1,

    /// <summary>仅 IPv6 TCP。</summary>
    TcpV6 = 2,

    /// <summary>仅 IPv4 UDP。</summary>
    Udp = 3,

    /// <summary>仅 IPv6 UDP。</summary>
    UdpV6 = 4
}

/// <summary>按应用分组后的端点统计；分组本身不依赖任何 UI 类型。</summary>
public sealed class NetworkEndpointApplicationGroup
{
    /// <summary>稳定分组键：应用路径、进程名、无所属、已退出或未知 PID。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>分组标题：优先应用路径对应的文件名，其次进程名或明确的未知分组说明。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>组内端点，顺序与传入的筛选结果一致。</summary>
    public IReadOnlyList<NetworkEndpoint> Endpoints { get; set; } = Array.Empty<NetworkEndpoint>();

    /// <summary>端点总数。</summary>
    public int Count { get; set; }

    /// <summary>TCP（含 IPv6）端点数。</summary>
    public int TcpCount { get; set; }

    /// <summary>UDP（含 IPv6）端点数。</summary>
    public int UdpCount { get; set; }

    /// <summary>监听端点数。</summary>
    public int ListeningCount { get; set; }

    /// <summary>已建立连接数。</summary>
    public int EstablishedCount { get; set; }

    /// <summary>明确无所属进程（PID 0）的端点数。</summary>
    public int UnownedCount { get; set; }
}

/// <summary>
/// 网络端点的纯筛选、端口搜索、断开参数校验和应用分组策略。
/// 不访问系统、不依赖 UI，桌面与网页可得到一致结果。
/// </summary>
public static class NetworkEndpointFilter
{
    /// <summary>按端口文本、状态、协议和无归属开关筛选，保持传入快照顺序。</summary>
    /// <param name="endpoints">完整端点快照。</param>
    /// <param name="portQuery">端口精确搜索文本；空白表示不限端口。非法或越界文本返回空结果。</param>
    /// <param name="stateFilter">状态筛选。</param>
    /// <param name="protocolFilter">协议筛选。</param>
    /// <param name="hideUnowned">是否隐藏明确 PID 0 的无所属记录；PID 未知（-1）不会被隐藏。</param>
    /// <returns>筛选后的端点列表。</returns>
    public static IReadOnlyList<NetworkEndpoint> Filter(
        IEnumerable<NetworkEndpoint> endpoints,
        string? portQuery = null,
        NetworkEndpointStateFilter stateFilter = NetworkEndpointStateFilter.All,
        NetworkEndpointProtocolFilter protocolFilter = NetworkEndpointProtocolFilter.All,
        bool hideUnowned = false)
    {
        if (endpoints == null)
        {
            throw new ArgumentNullException(nameof(endpoints));
        }

        int? port;
        if (!TryParsePortQuery(portQuery, out port))
        {
            return Array.Empty<NetworkEndpoint>();
        }

        List<NetworkEndpoint> result = new List<NetworkEndpoint>();
        foreach (NetworkEndpoint endpoint in endpoints)
        {
            if (endpoint == null)
            {
                continue;
            }
            if (port.HasValue && !MatchesPort(endpoint, port.Value))
            {
                continue;
            }
            if (!MatchesState(endpoint, stateFilter))
            {
                continue;
            }
            if (!MatchesProtocol(endpoint, protocolFilter))
            {
                continue;
            }
            if (hideUnowned && IsUnowned(endpoint))
            {
                continue;
            }
            result.Add(endpoint);
        }
        return result;
    }

    /// <summary>Filter 的语义化别名，供偏好“应用筛选条件”的调用方使用。</summary>
    public static IReadOnlyList<NetworkEndpoint> Apply(
        IEnumerable<NetworkEndpoint> endpoints,
        string? portQuery = null,
        NetworkEndpointStateFilter stateFilter = NetworkEndpointStateFilter.All,
        NetworkEndpointProtocolFilter protocolFilter = NetworkEndpointProtocolFilter.All,
        bool hideUnowned = false)
    {
        return Filter(endpoints, portQuery, stateFilter, protocolFilter, hideUnowned);
    }

    /// <summary>解析端口精确搜索文本；只允许 1～65535 的十进制整数，不接受部分匹配或范围。</summary>
    /// <param name="portQuery">用户输入。</param>
    /// <param name="port">解析成功的端口；空白输入为 null。</param>
    /// <returns>输入有效返回 true；非法返回 false。</returns>
    public static bool TryParsePortQuery(string? portQuery, out int? port)
    {
        port = null;
        if (string.IsNullOrWhiteSpace(portQuery))
        {
            return true;
        }

        string text = portQuery.Trim();
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] < '0' || text[index] > '9')
            {
                return false;
            }
        }

        int parsed;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out parsed)
            || parsed < 1
            || parsed > 65535)
        {
            return false;
        }
        port = parsed;
        return true;
    }

    /// <summary>判断本地或远程端口是否等于指定端口；未知端口不参与匹配。</summary>
    public static bool MatchesPort(NetworkEndpoint endpoint, int port)
    {
        if (endpoint == null || port < 1 || port > 65535)
        {
            return false;
        }
        return endpoint.LocalPort == port || endpoint.RemotePort == port;
    }

    /// <summary>判断端点是否满足状态筛选；“监听/已连接”只匹配对应 TCP 状态。</summary>
    public static bool MatchesState(NetworkEndpoint endpoint, NetworkEndpointStateFilter stateFilter)
    {
        if (endpoint == null)
        {
            return false;
        }
        if (stateFilter == NetworkEndpointStateFilter.All)
        {
            return true;
        }
        if (stateFilter == NetworkEndpointStateFilter.Listening)
        {
            return endpoint.State == NetworkEndpointState.Listen;
        }
        if (stateFilter == NetworkEndpointStateFilter.Connected)
        {
            return endpoint.State == NetworkEndpointState.Established;
        }
        return false;
    }

    /// <summary>判断端点是否满足协议筛选。</summary>
    public static bool MatchesProtocol(NetworkEndpoint endpoint, NetworkEndpointProtocolFilter protocolFilter)
    {
        if (endpoint == null)
        {
            return false;
        }
        if (protocolFilter == NetworkEndpointProtocolFilter.All)
        {
            return true;
        }
        if (protocolFilter == NetworkEndpointProtocolFilter.Tcp)
        {
            return endpoint.Protocol == NetworkEndpointProtocol.Tcp;
        }
        if (protocolFilter == NetworkEndpointProtocolFilter.TcpV6)
        {
            return endpoint.Protocol == NetworkEndpointProtocol.TcpV6;
        }
        if (protocolFilter == NetworkEndpointProtocolFilter.Udp)
        {
            return endpoint.Protocol == NetworkEndpointProtocol.Udp;
        }
        if (protocolFilter == NetworkEndpointProtocolFilter.UdpV6)
        {
            return endpoint.Protocol == NetworkEndpointProtocol.UdpV6;
        }
        return false;
    }

    /// <summary>把界面协议文本转换为筛选枚举；空、全部、all 返回全部，无法识别返回 null。</summary>
    public static NetworkEndpointProtocolFilter? ParseProtocolFilter(string? protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol)
            || protocol == "全部"
            || string.Equals(protocol, "all", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkEndpointProtocolFilter.All;
        }

        string normalized = NetworkEndpointProtocol.Normalize(protocol);
        if (normalized == NetworkEndpointProtocol.Tcp)
        {
            return NetworkEndpointProtocolFilter.Tcp;
        }
        if (normalized == NetworkEndpointProtocol.TcpV6)
        {
            return NetworkEndpointProtocolFilter.TcpV6;
        }
        if (normalized == NetworkEndpointProtocol.Udp)
        {
            return NetworkEndpointProtocolFilter.Udp;
        }
        if (normalized == NetworkEndpointProtocol.UdpV6)
        {
            return NetworkEndpointProtocolFilter.UdpV6;
        }
        return null;
    }

    /// <summary>把界面状态文本转换为筛选枚举；无法识别返回 null，避免意外显示全部。</summary>
    public static NetworkEndpointStateFilter? ParseStateFilter(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)
            || state == "全部"
            || string.Equals(state, "all", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkEndpointStateFilter.All;
        }
        if (state == "监听" || string.Equals(state, "listen", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "listening", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkEndpointStateFilter.Listening;
        }
        if (state == "已连接" || string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "established", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkEndpointStateFilter.Connected;
        }
        return null;
    }

    /// <summary>判断是否为可由“隐藏无归属”开关过滤的 PID 0 记录。</summary>
    public static bool IsUnowned(NetworkEndpoint endpoint)
    {
        return endpoint != null && endpoint.ProcessId == 0;
    }

    /// <summary>
    /// 计算应用分组的稳定键。优先使用规范化可执行路径；路径缺失时使用进程名。
    /// PID 0、已明确退出的进程、仅有 PID 的未知身份分别使用独立键。
    /// </summary>
    /// <param name="endpoint">网络端点。</param>
    /// <param name="ignoreCaseForPath">路径和进程名是否忽略大小写；Windows/macOS 通常为 true，Linux 通常为 false。</param>
    /// <returns>带类别前缀的稳定分组键，刷新和状态变化不会改变。</returns>
    public static string GetApplicationGroupKey(NetworkEndpoint endpoint, bool ignoreCaseForPath = true)
    {
        if (endpoint == null)
        {
            throw new ArgumentNullException(nameof(endpoint));
        }
        if (endpoint.ProcessId == 0)
        {
            return "unowned";
        }
        if (endpoint.ProcessId < 0)
        {
            return "owner-unknown";
        }
        if (endpoint.IsProcessExited)
        {
            return "exited";
        }

        string path = NormalizeExecutablePath(endpoint.ExecutablePath);
        if (path.Length > 0)
        {
            if (ignoreCaseForPath)
            {
                path = path.ToLowerInvariant();
            }
            return "path:" + path;
        }

        string name = endpoint.ProcessName == null ? string.Empty : endpoint.ProcessName.Trim();
        if (name.Length > 0)
        {
            if (ignoreCaseForPath)
            {
                name = name.ToLowerInvariant();
            }
            return "name:" + name;
        }
        return "pid:" + endpoint.ProcessId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>获取应用分组标题；不会把“暂时读取不到身份”误写成“已退出”。</summary>
    public static string GetApplicationDisplayName(NetworkEndpoint endpoint)
    {
        if (endpoint == null)
        {
            return "未知连接";
        }
        if (endpoint.ProcessId == 0)
        {
            return "无所属进程";
        }
        if (endpoint.ProcessId < 0)
        {
            return "归属未知";
        }
        if (endpoint.IsProcessExited)
        {
            return "所属进程已退出";
        }

        string path = NormalizeExecutablePath(endpoint.ExecutablePath);
        if (path.Length > 0)
        {
            int separatorIndex = path.LastIndexOfAny(new char[] { '\\', '/' });
            if (separatorIndex >= 0 && separatorIndex < path.Length - 1)
            {
                return path.Substring(separatorIndex + 1);
            }
            return path;
        }
        if (!string.IsNullOrWhiteSpace(endpoint.ProcessName))
        {
            return endpoint.ProcessName.Trim();
        }
        if (endpoint.ProcessId > 0)
        {
            return "PID " + endpoint.ProcessId.ToString(CultureInfo.InvariantCulture) + "（进程信息不可用）";
        }
        return "未知进程";
    }

    /// <summary>按应用分组并统计协议、状态和无归属数量；组顺序为各组首次出现的顺序。</summary>
    /// <param name="endpoints">通常为已经筛选和排序的端点。</param>
    /// <param name="ignoreCaseForPath">路径和进程名是否忽略大小写。</param>
    /// <returns>分组列表；空输入返回空列表。</returns>
    public static IReadOnlyList<NetworkEndpointApplicationGroup> GroupByApplication(
        IEnumerable<NetworkEndpoint> endpoints,
        bool ignoreCaseForPath = true)
    {
        if (endpoints == null)
        {
            throw new ArgumentNullException(nameof(endpoints));
        }

        List<NetworkEndpointApplicationGroup> groups = new List<NetworkEndpointApplicationGroup>();
        Dictionary<string, NetworkEndpointApplicationGroup> groupByKey =
            new Dictionary<string, NetworkEndpointApplicationGroup>(StringComparer.Ordinal);
        Dictionary<string, List<NetworkEndpoint>> membersByKey =
            new Dictionary<string, List<NetworkEndpoint>>(StringComparer.Ordinal);

        foreach (NetworkEndpoint endpoint in endpoints)
        {
            if (endpoint == null)
            {
                continue;
            }
            string key = GetApplicationGroupKey(endpoint, ignoreCaseForPath);
            NetworkEndpointApplicationGroup? group;
            List<NetworkEndpoint>? members;
            if (!groupByKey.TryGetValue(key, out group))
            {
                group = new NetworkEndpointApplicationGroup();
                group.Key = key;
                group.DisplayName = GetApplicationDisplayName(endpoint);
                group.Endpoints = Array.Empty<NetworkEndpoint>();
                groups.Add(group);
                groupByKey.Add(key, group);
                members = new List<NetworkEndpoint>();
                membersByKey.Add(key, members);
            }
            else
            {
                members = membersByKey[key];
            }

            members!.Add(endpoint);
            group!.Count++;
            if (NetworkEndpointProtocol.IsTcp(endpoint.Protocol))
            {
                group.TcpCount++;
            }
            else if (endpoint.Protocol == NetworkEndpointProtocol.Udp
                || endpoint.Protocol == NetworkEndpointProtocol.UdpV6)
            {
                group.UdpCount++;
            }
            if (endpoint.State == NetworkEndpointState.Listen)
            {
                group.ListeningCount++;
            }
            if (endpoint.State == NetworkEndpointState.Established)
            {
                group.EstablishedCount++;
            }
            if (endpoint.ProcessId == 0)
            {
                group.UnownedCount++;
            }
        }

        foreach (NetworkEndpointApplicationGroup group in groups)
        {
            group.Endpoints = membersByKey[group.Key];
        }
        return groups;
    }

    /// <summary>
    /// 校验断开操作的目标是否符合“完整 IPv4 TCP 连接”限制。
    /// 不执行任何系统调用；UDP、TCPv6、监听项和缺少远程端点均在此拒绝。
    /// </summary>
    /// <param name="endpoint">待断开端点。</param>
    /// <param name="message">校验失败的中文原因；成功为“可以断开”。</param>
    /// <returns>参数完整且为 IPv4 TCP 返回 true。</returns>
    public static bool ValidateDisconnectTarget(NetworkEndpoint endpoint, out string message)
    {
        if (endpoint == null)
        {
            message = "未选择要断开的网络端点。";
            return false;
        }
        if (endpoint.Protocol != NetworkEndpointProtocol.Tcp)
        {
            if (endpoint.Protocol == NetworkEndpointProtocol.TcpV6)
            {
                message = "当前仅支持断开 IPv4 TCP 连接，不支持 TCPv6。";
            }
            else
            {
                message = "仅支持断开 IPv4 TCP 连接，UDP 端点不能断开。";
            }
            return false;
        }
        if (endpoint.State == NetworkEndpointState.Listen || !endpoint.HasRemoteEndpoint)
        {
            message = "监听或没有完整远程地址的 TCP 端点不能作为断开连接的目标。";
            return false;
        }

        IPAddress? localAddress;
        IPAddress? remoteAddress;
        if (!IPAddress.TryParse(endpoint.LocalAddress, out localAddress)
            || localAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            message = "本地地址不是有效的 IPv4 地址，无法断开。";
            return false;
        }
        if (!IPAddress.TryParse(endpoint.RemoteAddress, out remoteAddress)
            || remoteAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            message = "远程地址不是有效的 IPv4 地址，无法断开。";
            return false;
        }
        if (remoteAddress.Equals(IPAddress.Any))
        {
            message = "远程地址为通配地址，不能用于断开连接。";
            return false;
        }
        if (endpoint.LocalPort < 1 || endpoint.LocalPort > 65535)
        {
            message = "本地端口未知或超出有效范围，无法断开。";
            return false;
        }
        if (!endpoint.RemotePort.HasValue)
        {
            message = "远程端口未知，无法断开。";
            return false;
        }

        message = "可以断开。";
        return true;
    }

    /// <summary>清理可执行路径的扩展长度前缀和首尾空白，供分组与显示使用。</summary>
    private static string NormalizeExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string text = path.Trim();
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            text = @"\\" + text.Substring(@"\\?\UNC\".Length);
        }
        else if (text.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(4);
        }

        bool hasWindowsRoot = text.Length >= 3
            && char.IsLetter(text[0])
            && text[1] == ':'
            && (text[2] == '\\' || text[2] == '/');
        bool hasUnixRoot = text.StartsWith("/", StringComparison.Ordinal);
        bool hasUncRoot = text.StartsWith(@"\\", StringComparison.Ordinal);
        bool normalizeOnCurrentPlatform = OperatingSystem.IsWindows()
            ? hasWindowsRoot || hasUncRoot
            : hasUnixRoot;
        if (normalizeOnCurrentPlatform)
        {
            try
            {
                text = Path.GetFullPath(text);
            }
            catch (Exception)
            {
                // 非法路径只做文本规范化；分组仍可使用清理后的稳定字符串。
            }
        }
        return text.TrimEnd('\\', '/');
    }
}
