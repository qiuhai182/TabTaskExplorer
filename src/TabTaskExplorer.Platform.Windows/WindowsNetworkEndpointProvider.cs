using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// Windows 网络端点提供者：使用 IP Helper 的 GetExtendedTcpTable/GetExtendedUdpTable
/// 读取 TCP、TCPv6、UDP、UDPv6 及所属 PID，并用 Process 类补全进程名、路径和启动时间。
/// 断开操作仅接受完整的已连接 IPv4 TCP 四元组，通过 SetTcpEntry 请求删除 TCB；
/// 是否真的立即消失仍需下一轮刷新确认，本类不会把 API 成功误报为连接已消失。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsNetworkEndpointProvider : INetworkEndpointProvider
{
    /// <summary>IPv4 地址族。</summary>
    private const uint AfInet = 2;

    /// <summary>IPv6 地址族。</summary>
    private const uint AfInet6 = 23;

    /// <summary>包含全部状态和所属 PID 的 TCP 表类型。</summary>
    private const uint TcpTableOwnerPidAll = 5;

    /// <summary>包含所属 PID 的 UDP 表类型。</summary>
    private const uint UdpTableOwnerPid = 1;

    /// <summary>缓冲区不足错误。</summary>
    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>操作成功。</summary>
    private const uint NoError = 0;

    /// <summary>拒绝访问。</summary>
    private const uint ErrorAccessDenied = 5;

    /// <summary>SetTcpEntry 在未提权时可能返回的权限错误。</summary>
    private const uint ErrorPrivilegeNotHeld = 317;

    /// <summary>参数无效，常见于连接已经关闭。</summary>
    private const uint ErrorInvalidParameter = 87;

    /// <summary>SetTcpEntry 请求删除传输控制块。</summary>
    private const int MibTcpStateDeleteTcb = 12;

    /// <summary>单张系统表的最大缓冲区，避免异常计数或持续增长导致无界分配。</summary>
    private const int MaxTableBytes = 64 * 1024 * 1024;

    /// <summary>缓冲区不足时最多重试次数。</summary>
    private const int MaxBufferAttempts = 6;

    /// <summary>获取是否支持枚举；Windows 四种协议均可查询，个别表失败时只缺少该部分。</summary>
    public bool CanListEndpoints
    {
        get { return true; }
    }

    /// <summary>获取是否提供 IPv4 TCP 断开入口；实际执行仍可能需要管理员或特权服务。</summary>
    public bool CanDisconnectIPv4Tcp
    {
        get { return true; }
    }

    /// <summary>获取平台能力和权限说明。</summary>
    public string CapabilityDescription
    {
        get { return "读取 TCP/TCPv6/UDP/UDPv6 端点及所属进程；仅支持断开已连接的 IPv4 TCP，断开系统或其他用户的连接可能需要管理员权限。"; }
    }

    /// <summary>枚举四种协议端点；任何单表或进程读取失败均不向调用方抛出异常。</summary>
    /// <returns>真实读取到的端点；全部失败时为空列表。</returns>
    public IReadOnlyList<NetworkEndpoint> ListEndpoints()
    {
        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>();
        Dictionary<int, ProcessOwnerInfo> ownerCache = new Dictionary<int, ProcessOwnerInfo>();

        try
        {
            AddRangeSafely(endpoints, ReadTcp4(), ownerCache);
        }
        catch
        {
            // IPv4 TCP 表失败时保留其他三种协议的结果。
        }
        try
        {
            AddRangeSafely(endpoints, ReadTcp6(), ownerCache);
        }
        catch
        {
            // IPv6 TCP 表失败时继续读取 UDP。
        }
        try
        {
            AddRangeSafely(endpoints, ReadUdp4(), ownerCache);
        }
        catch
        {
            // IPv4 UDP 失败不影响 IPv6 UDP。
        }
        try
        {
            AddRangeSafely(endpoints, ReadUdp6(), ownerCache);
        }
        catch
        {
            // IPv6 UDP 失败时返回已经取得的部分。
        }
        return endpoints;
    }

    /// <summary>断开完整的 IPv4 TCP 连接；不支持的协议和参数不会调用系统 API。</summary>
    /// <param name="endpoint">目标端点。</param>
    /// <param name="message">成功提交或失败原因的中文说明。</param>
    /// <returns>SetTcpEntry 返回 0 时为 true，其余为 false。</returns>
    public bool DisconnectTcp(NetworkEndpoint endpoint, out string message)
    {
        if (!NetworkEndpointFilter.ValidateDisconnectTarget(endpoint, out message))
        {
            return false;
        }

        try
        {
            IPAddress localAddress = IPAddress.Parse(endpoint.LocalAddress);
            IPAddress remoteAddress = IPAddress.Parse(endpoint.RemoteAddress!);
            MIB_TCPROW row = new MIB_TCPROW();
            row.dwState = MibTcpStateDeleteTcb;
            row.dwLocalAddr = AddressToRawUInt32(localAddress);
            row.dwLocalPort = PortToRawUInt32(endpoint.LocalPort);
            row.dwRemoteAddr = AddressToRawUInt32(remoteAddress);
            row.dwRemotePort = PortToRawUInt32(endpoint.RemotePort!.Value);

            uint result = SetTcpEntry(ref row);
            if (result == NoError)
            {
                message = "已向 Windows 提交断开请求；请刷新确认连接是否消失。";
                return true;
            }
            if (result == ErrorAccessDenied || result == ErrorPrivilegeNotHeld)
            {
                message = "权限不足，无法断开此 TCP 连接。请以管理员身份重试，或通过特权服务执行。";
                return false;
            }
            if (result == ErrorInvalidParameter)
            {
                message = "Windows 拒绝了断开参数；连接可能已经关闭，或本地/远程地址端口已经变化（错误 87）。";
                return false;
            }
            message = "Windows 断开 TCP 连接失败，错误码为 " + result.ToString() + "。";
            return false;
        }
        catch (Exception exception)
        {
            message = "调用 Windows 断开接口失败：" + exception.Message;
            return false;
        }
    }

    /// <summary>把一批端点加入结果，并为每个 PID 只查询一次进程信息。</summary>
    private static void AddRangeSafely(
        List<NetworkEndpoint> endpoints,
        IReadOnlyList<NetworkEndpoint> batch,
        Dictionary<int, ProcessOwnerInfo> ownerCache)
    {
        foreach (NetworkEndpoint endpoint in batch)
        {
            FillProcessOwner(endpoint, ownerCache);
            endpoints.Add(endpoint);
        }
    }

    /// <summary>读取 IPv4 TCP 所有者 PID 表。</summary>
    private static IReadOnlyList<NetworkEndpoint> ReadTcp4()
    {
        List<NetworkEndpoint> result = new List<NetworkEndpoint>();
        int capacity;
        IntPtr buffer = QueryTable(true, AfInet, TcpTableOwnerPidAll, out capacity);
        if (buffer == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
            int rowCount = ReadRowCount(buffer, capacity, rowSize);
            for (int index = 0; index < rowCount; index++)
            {
                IntPtr rowPointer = GetRowPointer(buffer, rowSize, index);
                MIB_TCPROW_OWNER_PID row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPointer);
                NetworkEndpoint endpoint = new NetworkEndpoint();
                endpoint.Protocol = NetworkEndpointProtocol.Tcp;
                endpoint.LocalAddress = new IPAddress(BitConverter.GetBytes(row.dwLocalAddr)).ToString();
                endpoint.LocalPort = RawPortToHostPort(row.dwLocalPort);
                endpoint.State = TcpStateToText(row.dwState);
                endpoint.ProcessId = unchecked((int)row.dwOwningPid);
                if (row.dwState != 2 && row.dwRemoteAddr != 0)
                {
                    endpoint.RemoteAddress = new IPAddress(BitConverter.GetBytes(row.dwRemoteAddr)).ToString();
                    endpoint.RemotePort = RawPortToHostPort(row.dwRemotePort);
                }
                result.Add(endpoint);
            }
        }
        catch
        {
            // 表长度或封送异常时不抛出，返回已经构造的行。
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    /// <summary>读取 IPv6 TCP 所有者 PID 表。</summary>
    private static IReadOnlyList<NetworkEndpoint> ReadTcp6()
    {
        List<NetworkEndpoint> result = new List<NetworkEndpoint>();
        int capacity;
        IntPtr buffer = QueryTable(true, AfInet6, TcpTableOwnerPidAll, out capacity);
        if (buffer == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            int rowSize = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
            int rowCount = ReadRowCount(buffer, capacity, rowSize);
            for (int index = 0; index < rowCount; index++)
            {
                IntPtr rowPointer = GetRowPointer(buffer, rowSize, index);
                MIB_TCP6ROW_OWNER_PID row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPointer);
                NetworkEndpoint endpoint = new NetworkEndpoint();
                endpoint.Protocol = NetworkEndpointProtocol.TcpV6;
                endpoint.LocalAddress = ReadIPv6Address(row.ucLocalAddr, row.dwLocalScopeId);
                endpoint.LocalPort = RawPortToHostPort(row.dwLocalPort);
                endpoint.State = TcpStateToText(row.dwState);
                endpoint.ProcessId = unchecked((int)row.dwOwningPid);
                if (row.dwState != 2 && !IsAllZero(row.ucRemoteAddr) && row.dwRemotePort != 0)
                {
                    endpoint.RemoteAddress = ReadIPv6Address(row.ucRemoteAddr, row.dwRemoteScopeId);
                    endpoint.RemotePort = RawPortToHostPort(row.dwRemotePort);
                }
                result.Add(endpoint);
            }
        }
        catch
        {
            // 单行异常不应让其他协议或后续刷新失败。
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    /// <summary>读取 IPv4 UDP 所有者 PID 表；UDP 没有远程端点和连接状态。</summary>
    private static IReadOnlyList<NetworkEndpoint> ReadUdp4()
    {
        List<NetworkEndpoint> result = new List<NetworkEndpoint>();
        int capacity;
        IntPtr buffer = QueryTable(false, AfInet, UdpTableOwnerPid, out capacity);
        if (buffer == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            int rowSize = Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();
            int rowCount = ReadRowCount(buffer, capacity, rowSize);
            for (int index = 0; index < rowCount; index++)
            {
                IntPtr rowPointer = GetRowPointer(buffer, rowSize, index);
                MIB_UDPROW_OWNER_PID row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(rowPointer);
                NetworkEndpoint endpoint = new NetworkEndpoint();
                endpoint.Protocol = NetworkEndpointProtocol.Udp;
                endpoint.LocalAddress = new IPAddress(BitConverter.GetBytes(row.dwLocalAddr)).ToString();
                endpoint.LocalPort = RawPortToHostPort(row.dwLocalPort);
                endpoint.State = string.Empty;
                endpoint.ProcessId = unchecked((int)row.dwOwningPid);
                result.Add(endpoint);
            }
        }
        catch
        {
            // 单表解析失败返回已读取部分。
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    /// <summary>读取 IPv6 UDP 所有者 PID 表；UDP 不伪造远程地址或状态。</summary>
    private static IReadOnlyList<NetworkEndpoint> ReadUdp6()
    {
        List<NetworkEndpoint> result = new List<NetworkEndpoint>();
        int capacity;
        IntPtr buffer = QueryTable(false, AfInet6, UdpTableOwnerPid, out capacity);
        if (buffer == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            int rowSize = Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();
            int rowCount = ReadRowCount(buffer, capacity, rowSize);
            for (int index = 0; index < rowCount; index++)
            {
                IntPtr rowPointer = GetRowPointer(buffer, rowSize, index);
                MIB_UDP6ROW_OWNER_PID row = Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(rowPointer);
                NetworkEndpoint endpoint = new NetworkEndpoint();
                endpoint.Protocol = NetworkEndpointProtocol.UdpV6;
                endpoint.LocalAddress = ReadIPv6Address(row.ucLocalAddr, row.dwLocalScopeId);
                endpoint.LocalPort = RawPortToHostPort(row.dwLocalPort);
                endpoint.State = string.Empty;
                endpoint.ProcessId = unchecked((int)row.dwOwningPid);
                result.Add(endpoint);
            }
        }
        catch
        {
            // 单表解析失败返回已读取部分。
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    /// <summary>
    /// 查询一张 IP Helper 表。第一次以空指针取得所需字节数，收到 122 后按大小分配；
    /// 若表在枚举期间增长，则释放旧缓冲区并重试。调用方负责 FreeHGlobal。
    /// </summary>
    private static IntPtr QueryTable(bool tcp, uint addressFamily, uint tableClass, out int capacity)
    {
        capacity = 0;
        uint size = 0;
        uint initialResult = CallTableApi(tcp, IntPtr.Zero, ref size, addressFamily, tableClass);
        if (initialResult != ErrorInsufficientBuffer && initialResult != NoError)
        {
            return IntPtr.Zero;
        }

        for (int attempt = 0; attempt < MaxBufferAttempts; attempt++)
        {
            int length = (int)Math.Max(size, 4u);
            if (length > MaxTableBytes)
            {
                return IntPtr.Zero;
            }
            IntPtr buffer = Marshal.AllocHGlobal(length);
            uint bufferSize = (uint)length;
            uint result = CallTableApi(tcp, buffer, ref bufferSize, addressFamily, tableClass);
            if (result == NoError)
            {
                capacity = length;
                return buffer;
            }

            Marshal.FreeHGlobal(buffer);
            if (result != ErrorInsufficientBuffer || bufferSize <= 0 || bufferSize > MaxTableBytes)
            {
                return IntPtr.Zero;
            }

            // 给枚举期间新增的连接预留空间；下一轮仍以 API 返回的所需大小为准。
            uint growth = Math.Max(bufferSize / 4u, 16u * 1024u);
            size = Math.Min(bufferSize + growth, (uint)MaxTableBytes);
            if (size <= (uint)length)
            {
                size = bufferSize;
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>统一调用 TCP 或 UDP 表 API，避免四个采集方法重复 P/Invoke 分支。</summary>
    private static uint CallTableApi(bool tcp, IntPtr buffer, ref uint size, uint addressFamily, uint tableClass)
    {
        if (tcp)
        {
            return GetExtendedTcpTable(buffer, ref size, false, addressFamily, tableClass, 0);
        }
        return GetExtendedUdpTable(buffer, ref size, false, addressFamily, tableClass, 0);
    }

    /// <summary>读取表头中的条目数，并限制在缓冲区实际可容纳的范围内，防止伪造计数造成越界。</summary>
    private static int ReadRowCount(IntPtr buffer, int capacity, int rowSize)
    {
        if (capacity < 4 || rowSize <= 0)
        {
            return 0;
        }
        uint reportedCount = (uint)Marshal.ReadInt32(buffer);
        int maxCount = (capacity - 4) / rowSize;
        if (reportedCount > (uint)maxCount)
        {
            return maxCount;
        }
        return (int)reportedCount;
    }

    /// <summary>
    /// 定位所有者 PID 表行。表头只有一个 4 字节 DWORD 计数，后续行从偏移 4 开始；
    /// 这些结构只含 DWORD 和长度 16 的字节数组，默认对齐为 4，因此 x86/x64 布局一致，
    /// 不存在指针字段导致的 x64 额外尾部填充。
    /// </summary>
    private static IntPtr GetRowPointer(IntPtr buffer, int rowSize, int index)
    {
        return IntPtr.Add(buffer, 4 + index * rowSize);
    }

    /// <summary>把 IPv6 的 16 个网络顺序字节和范围编号转成无歧义的数字地址文本。</summary>
    private static string ReadIPv6Address(byte[] addressBytes, uint scopeId)
    {
        if (addressBytes == null || addressBytes.Length != 16)
        {
            return string.Empty;
        }
        long scope = scopeId;
        IPAddress address = new IPAddress(addressBytes, scope);
        return address.ToString();
    }

    /// <summary>判断 IPv6 地址字节是否全为零；远程全零表示没有远程端点。</summary>
    private static bool IsAllZero(byte[] addressBytes)
    {
        if (addressBytes == null)
        {
            return true;
        }
        for (int index = 0; index < addressBytes.Length; index++)
        {
            if (addressBytes[index] != 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 将表项低 16 位中的网络字节序端口转换为主机端口。
    /// 不能直接把 dwLocalPort 当普通整数，否则 80 会被读成 20480。
    /// </summary>
    private static int RawPortToHostPort(uint rawPort)
    {
        short networkValue = (short)(ushort)(rawPort & 0xFFFFu);
        return (ushort)IPAddress.NetworkToHostOrder(networkValue);
    }

    /// <summary>把主机端口转换为 SetTcpEntry 所需的网络字节序 DWORD。</summary>
    private static uint PortToRawUInt32(int port)
    {
        short hostValue = (short)(ushort)port;
        return (uint)(ushort)IPAddress.HostToNetworkOrder(hostValue);
    }

    /// <summary>将 IPv4 地址的四个网络顺序字节原样变成 API 所需的 DWORD。</summary>
    private static uint AddressToRawUInt32(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return BitConverter.ToUInt32(bytes, 0);
    }

    /// <summary>把 Windows TCP 状态代码映射为统一名称；未知代码保留数字，不误报为已关闭。</summary>
    private static string TcpStateToText(uint state)
    {
        switch (state)
        {
            case 1:
                return NetworkEndpointState.Closed;
            case 2:
                return NetworkEndpointState.Listen;
            case 3:
                return NetworkEndpointState.SynSent;
            case 4:
                return NetworkEndpointState.SynReceived;
            case 5:
                return NetworkEndpointState.Established;
            case 6:
                return NetworkEndpointState.FinWait1;
            case 7:
                return NetworkEndpointState.FinWait2;
            case 8:
                return NetworkEndpointState.CloseWait;
            case 9:
                return NetworkEndpointState.Closing;
            case 10:
                return NetworkEndpointState.LastAck;
            case 11:
                return NetworkEndpointState.TimeWait;
            case 12:
                return NetworkEndpointState.DeleteTcb;
            default:
                return "Unknown" + state.ToString();
        }
    }

    /// <summary>为端点补全进程名、路径和启动时间；只有明确捕获到“进程不存在”才标记已退出。</summary>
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

    /// <summary>读取单个进程身份；路径或启动时间因权限失败时保留未知，不影响端点显示。</summary>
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
            // 无法打开进程不等于进程已退出；保留“其他 PID 但身份不可用”。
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
                // 进程已退出或无权读取名称。
            }
            try
            {
                owner.ExecutablePath = process.MainModule?.FileName ?? string.Empty;
            }
            catch
            {
                // 系统进程和受保护进程可能无法读取模块路径。
            }
            try
            {
                owner.StartTimeUtc = process.StartTime.ToUniversalTime();
            }
            catch
            {
                // 启动时间未知时保持 null，界面不得据此声称已完成实例核对。
            }
        }

        if (owner.Name.Length == 0 && owner.ExecutablePath.Length > 0)
        {
            try
            {
                owner.Name = System.IO.Path.GetFileNameWithoutExtension(owner.ExecutablePath);
            }
            catch
            {
                // 非法路径不影响端点本身。
            }
        }
        return owner;
    }

    /// <summary>一个 TCP IPv4 所有者 PID 行，默认顺序布局，大小 24 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    /// <summary>一个 TCP IPv6 所有者 PID 行，默认顺序布局，大小 56 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] ucLocalAddr;

        public uint dwLocalScopeId;
        public uint dwLocalPort;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] ucRemoteAddr;

        public uint dwRemoteScopeId;
        public uint dwRemotePort;
        public uint dwState;
        public uint dwOwningPid;
    }

    /// <summary>一个 UDP IPv4 所有者 PID 行，大小 12 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwOwningPid;
    }

    /// <summary>一个 UDP IPv6 所有者 PID 行，大小 28 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] ucLocalAddr;

        public uint dwLocalScopeId;
        public uint dwLocalPort;
        public uint dwOwningPid;
    }

    /// <summary>SetTcpEntry 使用的 IPv4 TCP 四元组行，大小 20 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
    }

    /// <summary>一次刷新中按 PID 缓存的进程身份，避免每条连接重复打开进程。</summary>
    private sealed class ProcessOwnerInfo
    {
        public string Name { get; set; } = string.Empty;

        public string ExecutablePath { get; set; } = string.Empty;

        public DateTime? StartTimeUtc { get; set; }

        public bool IsExited { get; set; }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref uint pdwSize,
        bool bOrder,
        uint ulAf,
        uint tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref uint pdwSize,
        bool bOrder,
        uint ulAf,
        uint tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint SetTcpEntry(ref MIB_TCPROW pTcpRow);
}
