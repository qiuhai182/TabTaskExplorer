using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.Versioning;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Platform.Linux;

/// <summary>
/// Linux 网络端点提供者：解析 /proc/net/tcp、tcp6、udp、udp6 的真实套接字表，
/// 再扫描 /proc/[PID]/fd 下的 socket:[inode] 链接补齐 PID。
/// /proc 不提供进程启动时间时保持 null；扫描权限不足导致无法确认 PID 时标记为未知归属，
/// 不会把“当前用户看不到”伪报成 PID 0。本实现不执行任何网络断开操作。
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxNetworkEndpointProvider : INetworkEndpointProvider
{
    /// <summary>获取是否支持读取 /proc 网络表；普通 Linux 环境通常可用。</summary>
    public bool CanListEndpoints
    {
        get { return true; }
    }

    /// <summary>获取是否支持断开 TCP；当前只读实现不支持。</summary>
    public bool CanDisconnectIPv4Tcp
    {
        get { return false; }
    }

    /// <summary>获取平台能力说明。</summary>
    public string CapabilityDescription
    {
        get { return "通过 /proc/net 与 /proc/[PID]/fd 读取 TCP/TCPv6/UDP/UDPv6 及可见进程归属；当前暂不支持断开 TCP，其他用户进程的归属可能因权限不足而未知。"; }
    }

    /// <summary>枚举四种 /proc 套接字表；单表不可读时跳过，不向界面抛出异常。</summary>
    /// <returns>读取到的端点；/proc 不可用或全部表失败时为空列表。</returns>
    public IReadOnlyList<NetworkEndpoint> ListEndpoints()
    {
        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>();
        Dictionary<ulong, int> ownerByInode = ReadSocketOwners();
        Dictionary<int, ProcessOwnerInfo> ownerCache = new Dictionary<int, ProcessOwnerInfo>();

        ReadTable("/proc/net/tcp", false, NetworkEndpointProtocol.Tcp, ownerByInode, ownerCache, endpoints);
        ReadTable("/proc/net/tcp6", true, NetworkEndpointProtocol.TcpV6, ownerByInode, ownerCache, endpoints);
        ReadTable("/proc/net/udp", false, NetworkEndpointProtocol.Udp, ownerByInode, ownerCache, endpoints);
        ReadTable("/proc/net/udp6", true, NetworkEndpointProtocol.UdpV6, ownerByInode, ownerCache, endpoints);
        return endpoints;
    }

    /// <summary>Linux 当前未实现 TCP 断开，任何目标都不会执行系统网络变更。</summary>
    /// <param name="endpoint">待断开端点。</param>
    /// <param name="message">明确的不支持说明。</param>
    /// <returns>始终为 false。</returns>
    public bool DisconnectTcp(NetworkEndpoint endpoint, out string message)
    {
        message = "Linux 当前暂不支持断开 TCP 连接；请使用系统网络工具并在确认连接身份后操作。";
        return false;
    }

    /// <summary>读取并解析一张 /proc 网络表，单行格式异常时只跳过该行。</summary>
    private static void ReadTable(
        string path,
        bool ipv6,
        string protocol,
        Dictionary<ulong, int> ownerByInode,
        Dictionary<int, ProcessOwnerInfo> ownerCache,
        List<NetworkEndpoint> endpoints)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch
        {
            // 文件不存在（例如内核未启用 IPv6）或当前无权读取：跳过该协议。
            return;
        }

        bool isTcp = NetworkEndpointProtocol.IsTcp(protocol);
        for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
        {
            try
            {
                NetworkEndpoint? endpoint = ParseEndpointLine(lines[lineIndex], ipv6, isTcp, protocol);
                if (endpoint == null)
                {
                    continue;
                }

                string[] columns = SplitColumns(lines[lineIndex]);
                ulong inode = 0;
                if (columns.Length > 9)
                {
                    ulong.TryParse(columns[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out inode);
                }
                endpoint.ProcessId = ResolveProcessId(inode, isTcp, endpoint.State, ownerByInode);
                FillProcessOwner(endpoint, ownerCache);
                endpoints.Add(endpoint);
            }
            catch
            {
                // 某一行出现未知格式时保留其余端点。
            }
        }
    }

    /// <summary>解析 local/rem 地址端口和 TCP 状态；UDP 状态保持为空。</summary>
    private static NetworkEndpoint? ParseEndpointLine(string line, bool ipv6, bool isTcp, string protocol)
    {
        string[] columns = SplitColumns(line);
        if (columns.Length < 4)
        {
            return null;
        }

        string localAddress;
        int localPort;
        string remoteAddress;
        int remotePort;
        if (!TryParseAddressPort(columns[1], ipv6, out localAddress, out localPort))
        {
            return null;
        }
        if (!TryParseAddressPort(columns[2], ipv6, out remoteAddress, out remotePort))
        {
            return null;
        }

        uint rawState = 0;
        if (isTcp)
        {
            if (!uint.TryParse(columns[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rawState))
            {
                return null;
            }
        }

        NetworkEndpoint endpoint = new NetworkEndpoint();
        endpoint.Protocol = protocol;
        endpoint.LocalAddress = localAddress;
        endpoint.LocalPort = localPort;
        endpoint.RemoteAddress = remoteAddress;
        endpoint.RemotePort = remotePort;
        if (isTcp)
        {
            endpoint.State = LinuxStateToText(rawState);
        }
        else
        {
            endpoint.State = string.Empty;
        }
        return endpoint;
    }

    /// <summary>按空白拆分 /proc 表的列。</summary>
    private static string[] SplitColumns(string line)
    {
        return line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>解析“十六进制地址:十六进制端口”；端口在 /proc 中已经是主机数值的十六进制文本。</summary>
    private static bool TryParseAddressPort(string text, bool ipv6, out string address, out int port)
    {
        address = string.Empty;
        port = 0;
        int separator = text.IndexOf(':');
        if (separator <= 0 || separator >= text.Length - 1)
        {
            return false;
        }

        string addressText = text.Substring(0, separator);
        string portText = text.Substring(separator + 1);
        ushort parsedPort;
        if (!ushort.TryParse(portText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsedPort))
        {
            return false;
        }

        byte[] addressBytes;
        if (ipv6)
        {
            if (addressText.Length != 32 || !TryDecodeIPv6Hex(addressText, out addressBytes))
            {
                return false;
            }
        }
        else
        {
            if (addressText.Length != 8)
            {
                return false;
            }
            uint rawAddress;
            if (!uint.TryParse(addressText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rawAddress))
            {
                return false;
            }
            addressBytes = new byte[4];
            addressBytes[0] = (byte)(rawAddress & 0xFFu);
            addressBytes[1] = (byte)((rawAddress >> 8) & 0xFFu);
            addressBytes[2] = (byte)((rawAddress >> 16) & 0xFFu);
            addressBytes[3] = (byte)((rawAddress >> 24) & 0xFFu);
        }

        address = new IPAddress(addressBytes).ToString();
        port = parsedPort;
        return true;
    }

    /// <summary>
    /// /proc/net 的 IPv6 地址是 4 个 32 位字，文本数值随主机字节序显示；
    /// 这里按当前主机字节序还原各字的内存字节，不能把整串直接当作网络顺序解析。
    /// </summary>
    private static bool TryDecodeIPv6Hex(string text, out byte[] bytes)
    {
        bytes = new byte[16];
        for (int word = 0; word < 4; word++)
        {
            int wordStart = word * 8;
            uint value;
            if (!uint.TryParse(text.Substring(wordStart, 8), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out value))
            {
                bytes = Array.Empty<byte>();
                return false;
            }
            int byteStart = word * 4;
            byte[] wordBytes = BitConverter.GetBytes(value);
            wordBytes.CopyTo(bytes, byteStart);
        }
        return true;
    }

    /// <summary>Linux TCP 状态代码与 Windows 的编号不同，必须单独映射。</summary>
    private static string LinuxStateToText(uint state)
    {
        switch (state)
        {
            case 1:
                return NetworkEndpointState.Established;
            case 2:
                return NetworkEndpointState.SynSent;
            case 3:
                return NetworkEndpointState.SynReceived;
            case 4:
                return NetworkEndpointState.FinWait1;
            case 5:
                return NetworkEndpointState.FinWait2;
            case 6:
                return NetworkEndpointState.TimeWait;
            case 7:
                return NetworkEndpointState.Closed;
            case 8:
                return NetworkEndpointState.CloseWait;
            case 9:
                return NetworkEndpointState.LastAck;
            case 10:
                return NetworkEndpointState.Listen;
            case 11:
                return NetworkEndpointState.Closing;
            case 12:
                return NetworkEndpointState.SynReceived;
            default:
                return "LinuxState" + state.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>根据 socket inode 查找 PID；只有 inode 为 0 的内核回收状态按 PID 0，其余未匹配项保留未知归属。</summary>
    private static int ResolveProcessId(
        ulong inode,
        bool isTcp,
        string state,
        Dictionary<ulong, int> ownerByInode)
    {
        int processId;
        if (inode > 0 && ownerByInode.TryGetValue(inode, out processId))
        {
            return processId;
        }
        if (inode == 0 && isTcp
            && (state == NetworkEndpointState.TimeWait || state == NetworkEndpointState.Closed))
        {
            // TIME_WAIT/CLOSE 的内核回收套接字通常已没有文件描述符。
            return 0;
        }

        // 未匹配也可能是扫描期间进程退出、描述符关闭或 hidepid 限制；
        // 除上述明确的内核回收状态外，不能武断地报告为 PID 0。
        return -1;
    }

    /// <summary>扫描所有数字 PID 目录的 fd 符号链接，建立 socket inode 到 PID 的映射。</summary>
    private static Dictionary<ulong, int> ReadSocketOwners()
    {
        Dictionary<ulong, int> ownerByInode = new Dictionary<ulong, int>();
        string[] processDirectories;
        try
        {
            processDirectories = Directory.GetDirectories("/proc");
        }
        catch (UnauthorizedAccessException)
        {
            // /proc 都无法枚举时没有可用的 inode 归属；未匹配端点会保持未知。
            return ownerByInode;
        }
        catch
        {
            return ownerByInode;
        }

        foreach (string processDirectory in processDirectories)
        {
            string fileName = Path.GetFileName(processDirectory);
            int processId;
            if (!int.TryParse(fileName, NumberStyles.None, CultureInfo.InvariantCulture, out processId)
                || processId <= 0)
            {
                continue;
            }

            string fdDirectory = Path.Combine(processDirectory, "fd");
            FileSystemInfo[] entries;
            try
            {
                DirectoryInfo directoryInfo = new DirectoryInfo(fdDirectory);
                entries = directoryInfo.GetFileSystemInfos();
            }
            catch (UnauthorizedAccessException)
            {
                // 其他用户的 fd 不可读：跳过该进程，未匹配项不会被当成 PID 0。
                continue;
            }
            catch
            {
                // 进程退出或 fd 目录消失：不是权限不足，不把其他未匹配连接标为未知。
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                try
                {
                    string? target = entry.LinkTarget;
                    ulong inode;
                    if (!TryParseSocketLink(target, out inode))
                    {
                        continue;
                    }

                    int existingPid;
                    if (!ownerByInode.TryGetValue(inode, out existingPid) || processId < existingPid)
                    {
                        // 描述符可被多个进程继承；固定选择较小 PID，避免目录遍历顺序造成键抖动。
                        ownerByInode[inode] = processId;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // 单个描述符无权读取时继续扫描其他描述符。
                }
                catch
                {
                    // 单个描述符在扫描期间关闭或链接已失效，忽略即可。
                }
            }
        }
        return ownerByInode;
    }

    /// <summary>从“socket:[12345]”形式的符号链接目标提取 inode。</summary>
    private static bool TryParseSocketLink(string? target, out ulong inode)
    {
        inode = 0;
        if (string.IsNullOrEmpty(target)
            || !target.StartsWith("socket:[", StringComparison.Ordinal)
            || !target.EndsWith("]", StringComparison.Ordinal))
        {
            return false;
        }
        string text = target.Substring(8, target.Length - 9);
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out inode);
    }

    /// <summary>补齐进程名、exe 路径和退出标记；同一 PID 本轮只读取一次。</summary>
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
        endpoint.IsProcessExited = owner.IsExited;
    }

    /// <summary>读取 /proc/[PID]/comm 与 exe 链接；读取失败只留下未知身份。</summary>
    private static ProcessOwnerInfo ReadProcessOwner(int processId)
    {
        ProcessOwnerInfo owner = new ProcessOwnerInfo();
        string processDirectory = "/proc/" + processId.ToString(CultureInfo.InvariantCulture);
        if (!Directory.Exists(processDirectory))
        {
            owner.IsExited = true;
            return owner;
        }

        try
        {
            string name = File.ReadAllText(Path.Combine(processDirectory, "comm")).Trim();
            owner.Name = name;
        }
        catch
        {
            // 权限不足或进程退出：名称保持未知。
        }
        try
        {
            FileInfo executable = new FileInfo(Path.Combine(processDirectory, "exe"));
            string? target = executable.LinkTarget;
            if (!string.IsNullOrWhiteSpace(target))
            {
                owner.ExecutablePath = target!;
                if (owner.Name.Length == 0)
                {
                    owner.Name = Path.GetFileNameWithoutExtension(target!);
                }
            }
        }
        catch
        {
            // 其他用户或已删除的可执行文件可能无法读取链接。
        }
        return owner;
    }

    /// <summary>本轮采样缓存的 Linux 进程身份。</summary>
    private sealed class ProcessOwnerInfo
    {
        public string Name { get; set; } = string.Empty;

        public string ExecutablePath { get; set; } = string.Empty;

        public bool IsExited { get; set; }
    }
}
