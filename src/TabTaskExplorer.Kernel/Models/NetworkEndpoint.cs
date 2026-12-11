using System;
using System.Globalization;
using System.Net;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>网络端点协议名称：TCP 与 TCPv6 分开统计，UDP 与 UDPv6 分开统计。</summary>
public static class NetworkEndpointProtocol
{
    /// <summary>IPv4 TCP。</summary>
    public const string Tcp = "TCP";

    /// <summary>IPv6 TCP。</summary>
    public const string TcpV6 = "TCPv6";

    /// <summary>IPv4 UDP。</summary>
    public const string Udp = "UDP";

    /// <summary>IPv6 UDP。</summary>
    public const string UdpV6 = "UDPv6";

    /// <summary>把常见的协议写法归一化为四种标准名称；空白保持为空，无法识别的内容转为大写后原样返回。</summary>
    /// <param name="protocol">原始协议文本。</param>
    /// <returns>标准协议名称。</returns>
    public static string Normalize(string? protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol))
        {
            return string.Empty;
        }

        string text = protocol.Trim();
        string lower = text.ToLowerInvariant();
        if (lower == "tcp" || lower == "tcp4" || lower == "tcpv4")
        {
            return Tcp;
        }
        if (lower == "tcp6" || lower == "tcpv6")
        {
            return TcpV6;
        }
        if (lower == "udp" || lower == "udp4" || lower == "udpv4")
        {
            return Udp;
        }
        if (lower == "udp6" || lower == "udpv6")
        {
            return UdpV6;
        }
        return text.ToUpperInvariant();
    }

    /// <summary>判断协议是否为 TCP（包含 IPv6）。</summary>
    /// <param name="protocol">协议名称。</param>
    /// <returns>TCP 返回 true。</returns>
    public static bool IsTcp(string? protocol)
    {
        string normalized = Normalize(protocol);
        return normalized == Tcp || normalized == TcpV6;
    }
}

/// <summary>TCP 状态的统一代码；UDP 没有连接状态，使用空字符串。</summary>
public static class NetworkEndpointState
{
    /// <summary>监听。</summary>
    public const string Listen = "Listen";

    /// <summary>已建立连接。</summary>
    public const string Established = "Established";

    /// <summary>已关闭。</summary>
    public const string Closed = "Closed";

    /// <summary>正在同步发送。</summary>
    public const string SynSent = "SynSent";

    /// <summary>正在同步接收。</summary>
    public const string SynReceived = "SynReceived";

    /// <summary>等待结束一方的第一次 FIN。</summary>
    public const string FinWait1 = "FinWait1";

    /// <summary>等待结束一方的第二次 FIN。</summary>
    public const string FinWait2 = "FinWait2";

    /// <summary>等待本地应用关闭。</summary>
    public const string CloseWait = "CloseWait";

    /// <summary>两端同时关闭。</summary>
    public const string Closing = "Closing";

    /// <summary>等待最后一次确认。</summary>
    public const string LastAck = "LastAck";

    /// <summary>等待协议回收。</summary>
    public const string TimeWait = "TimeWait";

    /// <summary>等待删除 TCB。</summary>
    public const string DeleteTcb = "DeleteTcb";

    /// <summary>把平台状态代码和常见中文文本归一化为统一代码；无法识别时保留去除空白的原文。</summary>
    /// <param name="state">原始状态。</param>
    /// <returns>统一状态代码。</returns>
    public static string Normalize(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return string.Empty;
        }

        string text = state.Trim();
        string lower = text.ToLowerInvariant();
        if (lower == "listen" || lower == "listening" || text == "监听")
        {
            return Listen;
        }
        if (lower == "established" || lower == "estab" || text == "已连接")
        {
            return Established;
        }
        if (lower == "closed" || lower == "close")
        {
            return Closed;
        }
        if (lower == "synsent" || lower == "syn_sent" || lower == "syn-sent")
        {
            return SynSent;
        }
        if (lower == "synreceived" || lower == "synrecv" || lower == "syn_received" || lower == "syn_rcv")
        {
            return SynReceived;
        }
        if (lower == "finwait1" || lower == "fin_wait1" || lower == "fin-wait-1")
        {
            return FinWait1;
        }
        if (lower == "finwait2" || lower == "fin_wait2" || lower == "fin-wait-2")
        {
            return FinWait2;
        }
        if (lower == "closewait" || lower == "close_wait" || lower == "close-wait")
        {
            return CloseWait;
        }
        if (lower == "closing")
        {
            return Closing;
        }
        if (lower == "lastack" || lower == "last_ack" || lower == "last-ack")
        {
            return LastAck;
        }
        if (lower == "timewait" || lower == "time_wait" || lower == "time-wait")
        {
            return TimeWait;
        }
        if (lower == "deletetcb" || lower == "delete_tcb")
        {
            return DeleteTcb;
        }
        return text;
    }

    /// <summary>获取可直接显示的中文状态文本；未知代码原样显示，避免伪造为“已关闭”。</summary>
    /// <param name="state">统一状态代码。</param>
    /// <returns>中文显示文本；UDP 或未知状态为空/原文。</returns>
    public static string GetDisplayText(string? state)
    {
        string normalized = Normalize(state);
        switch (normalized)
        {
            case Listen:
                return "监听";
            case Established:
                return "已连接";
            case Closed:
                return "已关闭";
            case SynSent:
                return "正在连接";
            case SynReceived:
                return "正在接受";
            case FinWait1:
                return "关闭等待 1";
            case FinWait2:
                return "关闭等待 2";
            case CloseWait:
                return "等待应用关闭";
            case Closing:
                return "同时关闭";
            case LastAck:
                return "最后确认";
            case TimeWait:
                return "等待回收";
            case DeleteTcb:
                return "正在删除";
            default:
                return normalized;
        }
    }
}

/// <summary>
/// 一个 TCP/UDP 网络端点。地址使用数字文本；远程地址或端口未知时为 null，
/// 不会用 0.0.0.0、:: 或端口 0 冒充真实远程端点。
/// </summary>
public sealed class NetworkEndpoint
{
    private string _protocol = NetworkEndpointProtocol.Tcp;
    private string _state = string.Empty;
    private string? _remoteAddress;
    private int? _remotePort;
    private int _localPort;

    /// <summary>协议：TCP、TCPv6、UDP 或 UDPv6。</summary>
    public string Protocol
    {
        get { return _protocol; }
        set { _protocol = NetworkEndpointProtocol.Normalize(value); }
    }

    /// <summary>本地绑定地址（数字 IP 文本）；读取失败时为空字符串，不填入通配地址冒充已知值。</summary>
    public string LocalAddress { get; set; } = string.Empty;

    /// <summary>本地端口；0 表示未知，正常系统端点应在 1～65535 之间。</summary>
    public int LocalPort
    {
        get { return _localPort; }
        set
        {
            if (value >= 0 && value <= 65535)
            {
                _localPort = value;
            }
            else
            {
                _localPort = 0;
            }
        }
    }

    /// <summary>远程地址；监听、未连接 UDP 或读取失败时为 null。通配地址会归一化为 null。</summary>
    public string? RemoteAddress
    {
        get { return _remoteAddress; }
        set { _remoteAddress = NormalizeRemoteAddress(value); }
    }

    /// <summary>远程端口；没有远程端点时为 null，0 和越界值不会作为有效端口保留。</summary>
    public int? RemotePort
    {
        get { return _remotePort; }
        set
        {
            if (value.HasValue && value.Value > 0 && value.Value <= 65535)
            {
                _remotePort = value.Value;
            }
            else
            {
                _remotePort = null;
            }
        }
    }

    /// <summary>统一 TCP 状态代码；UDP 为空字符串。</summary>
    public string State
    {
        get { return _state; }
        set { _state = NetworkEndpointState.Normalize(value); }
    }

    /// <summary>可直接显示的状态文本。</summary>
    public string StateText
    {
        get { return NetworkEndpointState.GetDisplayText(_state); }
    }

    /// <summary>
    /// 所属进程编号：正数为已取得的 PID；0 为系统明确报告无所属进程（常见于 TimeWait/UDP）；
    /// -1 表示有权限或其他原因导致归属未知，不能按“无所属进程”隐藏。
    /// </summary>
    public int ProcessId { get; set; }

    /// <summary>进程名；暂时无法读取时为空字符串，其他 PID 的记录仍然保留。</summary>
    public string ProcessName { get; set; } = string.Empty;

    /// <summary>可执行文件完整路径；读取失败时为空字符串，供按应用路径分组。</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>进程启动时间（协调世界时），用于转到进程前核对 PID 是否被复用；未知为 null。</summary>
    public DateTime? ProcessStartTimeUtc { get; set; }

    /// <summary>采集时是否已确认该 PID 对应进程退出；因权限不足读不到身份时必须保持 false。</summary>
    public bool IsProcessExited { get; set; }

    /// <summary>是否为明确无所属进程的 PID 0 记录；归属未知的 -1 不属于这一类。</summary>
    public bool IsUnowned
    {
        get { return ProcessId == 0; }
    }

    /// <summary>是否因权限不足等原因导致归属未知。</summary>
    public bool IsOwnerUnknown
    {
        get { return ProcessId < 0; }
    }

    /// <summary>是否可以尝试定位所属进程；PID 0 和未知归属均不可定位。</summary>
    public bool CanLocateProcess
    {
        get { return ProcessId > 0; }
    }

    /// <summary>是否存在完整远程地址和端口。</summary>
    public bool HasRemoteEndpoint
    {
        get { return !string.IsNullOrWhiteSpace(RemoteAddress) && RemotePort.HasValue; }
    }

    /// <summary>是否为 IPv4 TCP；完整断开参数由 NetworkEndpointFilter 进一步校验。</summary>
    public bool IsIPv4Tcp
    {
        get
        {
            if (Protocol != NetworkEndpointProtocol.Tcp)
            {
                return false;
            }
            IPAddress? address;
            return IPAddress.TryParse(LocalAddress, out address)
                && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        }
    }

    /// <summary>
    /// 跨刷新稳定的端点键：协议、本地地址端口、远程地址端口与 PID。
    /// 不包含状态和进程显示名，因此状态变化或补全进程信息不会改变键。
    /// </summary>
    public string Key
    {
        get
        {
            string protocol = NetworkEndpointProtocol.Normalize(Protocol);
            string localAddress = CanonicalizeAddress(LocalAddress);
            string remoteAddress = CanonicalizeAddress(RemoteAddress);
            string localPort = LocalPort.ToString(CultureInfo.InvariantCulture);
            string remotePort = RemotePort.HasValue
                ? RemotePort.Value.ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            int processId = ProcessId;
            return protocol + "|" + localAddress + "|" + localPort + "|"
                + remoteAddress + "|" + remotePort + "|"
                + processId.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>把空字符串和通配远程地址归一化为 null，避免把“无远程端点”误显示为 0.0.0.0。</summary>
    private static string? NormalizeRemoteAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string text = value.Trim();
        IPAddress? address;
        if (IPAddress.TryParse(text, out address))
        {
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                return null;
            }
            return address.ToString();
        }
        return text;
    }

    /// <summary>地址按键使用规范形式；IPv6 压缩和大小写差异不产生不同键。</summary>
    private static string CanonicalizeAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string text = value.Trim();
        IPAddress? address;
        if (IPAddress.TryParse(text, out address))
        {
            return address.ToString().ToLowerInvariant();
        }
        return text;
    }
}
