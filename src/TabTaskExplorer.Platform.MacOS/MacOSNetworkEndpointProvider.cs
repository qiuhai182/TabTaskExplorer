using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Platform.MacOS;

/// <summary>
/// macOS 网络端点提供者：执行系统自带的 /usr/sbin/netstat -anv，
/// 从表头定位 pid 列，读取 tcp4/tcp6/udp4/udp6 的数字地址、端口和 TCP 状态。
/// 若当前 macOS 版本的 netstat 未输出 pid，则端点仍显示，但归属标记为未知（-1）。
/// 当前不支持通过本类断开 TCP，也不会伪造成功结果。
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacOSNetworkEndpointProvider : INetworkEndpointProvider
{
    /// <summary>netstat 最长等待时间，避免界面刷新被卡住。</summary>
    private const int NetstatTimeoutMilliseconds = 5000;

    /// <summary>获取是否支持通过 netstat 枚举端点。</summary>
    public bool CanListEndpoints
    {
        get { return true; }
    }

    /// <summary>获取是否支持断开 TCP；当前实现只读。</summary>
    public bool CanDisconnectIPv4Tcp
    {
        get { return false; }
    }

    /// <summary>获取平台能力说明。</summary>
    public string CapabilityDescription
    {
        get { return "通过 netstat 读取 TCP/TCPv6/UDP/UDPv6；PID 取决于系统版本与权限，无法取得时显示归属未知。当前暂不支持断开 TCP。"; }
    }

    /// <summary>执行并解析 netstat；命令不可用、超时或退出码非零时返回空列表，不抛出异常。</summary>
    /// <returns>真实输出中的端点；失败时为空列表。</returns>
    public IReadOnlyList<NetworkEndpoint> ListEndpoints()
    {
        string output;
        if (!TryReadNetstatOutput(out output))
        {
            return Array.Empty<NetworkEndpoint>();
        }

        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>();
        Dictionary<int, ProcessOwnerInfo> ownerCache = new Dictionary<int, ProcessOwnerInfo>();
        string[] lines = output.Split(new char[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        int pidColumnIndex = -1;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            string[] columns = SplitColumns(line);
            if (IsHeader(columns))
            {
                pidColumnIndex = FindPidColumn(columns);
                continue;
            }

            string protocol;
            bool tcp;
            if (!TryNormalizeProtocol(columns[0], out protocol, out tcp))
            {
                continue;
            }
            if (columns.Length < 5)
            {
                continue;
            }

            string localAddress;
            int localPort;
            string remoteAddress;
            int remotePort;
            bool ipv6 = protocol == NetworkEndpointProtocol.TcpV6 || protocol == NetworkEndpointProtocol.UdpV6;
            if (!TryParseAddressPort(columns[3], ipv6, out localAddress, out localPort)
                || !TryParseAddressPort(columns[4], ipv6, out remoteAddress, out remotePort))
            {
                continue;
            }

            NetworkEndpoint endpoint = new NetworkEndpoint();
            endpoint.Protocol = protocol;
            endpoint.LocalAddress = localAddress;
            endpoint.LocalPort = localPort;
            endpoint.RemoteAddress = remoteAddress;
            endpoint.RemotePort = remotePort;
            if (tcp && columns.Length > 5)
            {
                endpoint.State = NormalizeBsdState(columns[5]);
            }
            else
            {
                endpoint.State = string.Empty;
            }
            endpoint.ProcessId = ReadProcessId(columns, pidColumnIndex);
            FillProcessOwner(endpoint, ownerCache);
            endpoints.Add(endpoint);
        }
        return endpoints;
    }

    /// <summary>macOS 当前未实现 TCP 断开，返回明确不支持。</summary>
    /// <param name="endpoint">目标端点。</param>
    /// <param name="message">不支持说明。</param>
    /// <returns>始终为 false。</returns>
    public bool DisconnectTcp(NetworkEndpoint endpoint, out string message)
    {
        message = "macOS 当前暂不支持断开 TCP 连接；请使用经确认的系统网络工具操作。";
        return false;
    }

    /// <summary>执行一次数字地址的详细 netstat，并重定向输出避免弹出终端窗口。</summary>
    private static bool TryReadNetstatOutput(out string output)
    {
        output = string.Empty;
        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo();
            startInfo.FileName = "/usr/sbin/netstat";
            startInfo.Arguments = "-anv";
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.CreateNoWindow = true;

            using Process? process = Process.Start(startInfo);
            if (process == null)
            {
                return false;
            }

            System.Threading.Tasks.Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            System.Threading.Tasks.Task<string> errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(NetstatTimeoutMilliseconds))
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(1000);
                }
                catch
                {
                    // 超时后的清理失败不影响返回空列表。
                }
                return false;
            }

            output = outputTask.GetAwaiter().GetResult();
            errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                output = string.Empty;
                return false;
            }
            return output.Length > 0;
        }
        catch
        {
            output = string.Empty;
            return false;
        }
    }

    /// <summary>按空白拆分表头和数据行。</summary>
    private static string[] SplitColumns(string line)
    {
        return line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>判断是否为 Internet 连接表头，而不是以协议名开头的数据行。</summary>
    private static bool IsHeader(string[] columns)
    {
        if (columns.Length == 0)
        {
            return false;
        }
        return string.Equals(columns[0], "Proto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(columns[0], "Protocol", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从当前表头精确定位 pid 列；找不到返回 -1，后续不得按固定列猜测。</summary>
    private static int FindPidColumn(string[] columns)
    {
        for (int index = 0; index < columns.Length; index++)
        {
            if (string.Equals(columns[index], "pid", StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }
        return -1;
    }

    /// <summary>识别 macOS netstat 的 tcp4/tcp6/udp4/udp6 协议列。</summary>
    private static bool TryNormalizeProtocol(string text, out string protocol, out bool tcp)
    {
        protocol = string.Empty;
        tcp = false;
        string lower = text.Trim().ToLowerInvariant();
        if (lower == "tcp4" || lower == "tcp")
        {
            protocol = NetworkEndpointProtocol.Tcp;
            tcp = true;
            return true;
        }
        if (lower == "tcp6")
        {
            protocol = NetworkEndpointProtocol.TcpV6;
            tcp = true;
            return true;
        }
        if (lower == "udp4" || lower == "udp")
        {
            protocol = NetworkEndpointProtocol.Udp;
            return true;
        }
        if (lower == "udp6")
        {
            protocol = NetworkEndpointProtocol.UdpV6;
            return true;
        }
        return false;
    }

    /// <summary>读取 PID 列；没有该列或该列不是数字时为 -1，明确区别于系统报告的 PID 0。</summary>
    private static int ReadProcessId(string[] columns, int pidColumnIndex)
    {
        if (pidColumnIndex < 0 || pidColumnIndex >= columns.Length)
        {
            return -1;
        }
        uint pid;
        if (!uint.TryParse(columns[pidColumnIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid))
        {
            return -1;
        }
        if (pid > int.MaxValue)
        {
            return -1;
        }
        return (int)pid;
    }

    /// <summary>
    /// 解析 netstat 地址端口。macOS 数字输出通常为“地址.端口”，
    /// IPv6 可能带 %en0 范围后缀；同时兼容“[地址]:端口”形式。通配地址还原为对应地址族的 Any，远程通配随后由模型转为 null。
    /// </summary>
    private static bool TryParseAddressPort(string text, bool ipv6, out string address, out int port)
    {
        address = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(text) || text == "*.*" || text == "*")
        {
            address = ipv6 ? IPAddress.IPv6Any.ToString() : IPAddress.Any.ToString();
            return true;
        }

        string hostText;
        string portText;
        if (text[0] == '[')
        {
            int closeBracket = text.IndexOf(']');
            if (closeBracket <= 1 || closeBracket + 2 >= text.Length || text[closeBracket + 1] != ':')
            {
                return false;
            }
            hostText = text.Substring(1, closeBracket - 1);
            portText = text.Substring(closeBracket + 2);
        }
        else
        {
            int separator = text.LastIndexOf('.');
            if (separator <= 0 || separator >= text.Length - 1)
            {
                return false;
            }
            hostText = text.Substring(0, separator);
            portText = text.Substring(separator + 1);
        }

        int parsedPort;
        if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPort)
            || parsedPort < 0 || parsedPort > 65535)
        {
            return false;
        }

        if (hostText == "*")
        {
            address = ipv6 ? IPAddress.IPv6Any.ToString() : IPAddress.Any.ToString();
            port = parsedPort;
            return true;
        }

        int scopeIndex = hostText.IndexOf('%');
        if (scopeIndex >= 0)
        {
            hostText = hostText.Substring(0, scopeIndex);
        }

        IPAddress? parsedAddress;
        if (!IPAddress.TryParse(hostText, out parsedAddress))
        {
            return false;
        }
        address = parsedAddress.ToString();
        port = parsedPort;
        return true;
    }

    /// <summary>把 BSD netstat 的状态词映射为统一状态；未知状态保留原文。</summary>
    private static string NormalizeBsdState(string state)
    {
        if (string.IsNullOrWhiteSpace(state) || state == "*" || state == "0")
        {
            return string.Empty;
        }

        string upper = state.Trim().ToUpperInvariant();
        switch (upper)
        {
            case "LISTEN":
                return NetworkEndpointState.Listen;
            case "ESTABLISHED":
                return NetworkEndpointState.Established;
            case "SYN_SENT":
                return NetworkEndpointState.SynSent;
            case "SYN_RECEIVED":
            case "SYN_RCVD":
                return NetworkEndpointState.SynReceived;
            case "FIN_WAIT_1":
                return NetworkEndpointState.FinWait1;
            case "FIN_WAIT_2":
                return NetworkEndpointState.FinWait2;
            case "CLOSE_WAIT":
                return NetworkEndpointState.CloseWait;
            case "CLOSING":
                return NetworkEndpointState.Closing;
            case "LAST_ACK":
                return NetworkEndpointState.LastAck;
            case "TIME_WAIT":
                return NetworkEndpointState.TimeWait;
            case "CLOSED":
                return NetworkEndpointState.Closed;
            default:
                return state.Trim();
        }
    }

    /// <summary>为正 PID 补齐名称、路径和启动时间；同一 PID 本轮只查询一次。</summary>
    private static void FillProcessOwner(NetworkEndpoint endpoint, Dictionary<int, ProcessOwnerInfo> ownerCache)
    {
        if (endpoint.ProcessId <= 0)
        {
            return;
        }

        ProcessOwnerInfo? owner;
        if (!ownerCache.TryGetValue(endpoint.ProcessId, out owner))
        {
            owner = ReadProcessOwner(endpoint.ProcessId);
            ownerCache.Add(endpoint.ProcessId, owner);
        }
        endpoint.ProcessName = owner.Name;
        endpoint.ExecutablePath = owner.ExecutablePath;
        endpoint.ProcessStartTimeUtc = owner.StartTimeUtc;
        endpoint.IsProcessExited = owner.IsExited;
    }

    /// <summary>使用 Process 类读取进程身份；权限不足的字段保持未知，只有明确找不到 PID 才标记退出。</summary>
    private static ProcessOwnerInfo ReadProcessOwner(int processId)
    {
        ProcessOwnerInfo owner = new ProcessOwnerInfo();
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            owner.IsExited = true;
            return owner;
        }
        catch
        {
            return owner;
        }

        using (process)
        {
            try
            {
                owner.Name = process.ProcessName ?? string.Empty;
            }
            catch
            {
                // 进程已退出或名称不可读。
            }
            try
            {
                owner.ExecutablePath = process.MainModule?.FileName ?? string.Empty;
            }
            catch
            {
                // 其他用户或系统进程的模块路径可能不可读。
            }
            try
            {
                owner.StartTimeUtc = process.StartTime.ToUniversalTime();
            }
            catch
            {
                // 启动时间未知时保持 null。
            }
        }
        return owner;
    }

    /// <summary>本轮采样缓存的 macOS 进程身份。</summary>
    private sealed class ProcessOwnerInfo
    {
        public string Name { get; set; } = string.Empty;

        public string ExecutablePath { get; set; } = string.Empty;

        public DateTime? StartTimeUtc { get; set; }

        public bool IsExited { get; set; }
    }
}
