using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>
/// 网络端点纯策略测试：端口精确搜索、状态/协议筛选、无归属隐藏、稳定键、应用分组与断开限制。
/// 全部使用构造端点，不读取或修改真实网络连接。
/// </summary>
public class NetworkEndpointPolicyTests
{
    [Fact]
    public void 端口搜索精确匹配本地或远程端口且拒绝部分匹配和非法输入()
    {
        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>
        {
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 8080, "127.0.0.1", 51000,
                NetworkEndpointState.Listen, 10),
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 52000, "127.0.0.1", 8080,
                NetworkEndpointState.Established, 11),
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 80, "127.0.0.1", 443,
                NetworkEndpointState.Established, 12),
            CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 8081, null, null, "", 0)
        };

        IReadOnlyList<NetworkEndpoint> localAndRemote = NetworkEndpointFilter.Filter(endpoints, "8080");
        Assert.Equal(2, localAndRemote.Count);
        Assert.Equal(10, localAndRemote[0].ProcessId);
        Assert.Equal(11, localAndRemote[1].ProcessId);

        IReadOnlyList<NetworkEndpoint> exactOnly = NetworkEndpointFilter.Filter(endpoints, "80");
        Assert.Single(exactOnly);
        Assert.Equal(12, exactOnly[0].ProcessId);

        Assert.Empty(NetworkEndpointFilter.Filter(endpoints, "808"));
        Assert.Empty(NetworkEndpointFilter.Filter(endpoints, "8080-8081"));
        Assert.Empty(NetworkEndpointFilter.Filter(endpoints, "0"));
        Assert.Empty(NetworkEndpointFilter.Filter(endpoints, "70000"));
        Assert.Equal(4, NetworkEndpointFilter.Filter(endpoints, "   ").Count);
    }

    [Fact]
    public void 状态筛选仅匹配监听和已建立且可与协议同时生效()
    {
        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>
        {
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "0.0.0.0", 80, null, null,
                NetworkEndpointState.Listen, 10),
            CreateEndpoint(NetworkEndpointProtocol.TcpV6, "::", 80, null, null,
                NetworkEndpointState.Listen, 10),
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50001, "10.0.0.1", 443,
                NetworkEndpointState.Established, 11),
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50002, "10.0.0.2", 80,
                NetworkEndpointState.TimeWait, 0),
            CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 53, null, null, "", 12)
        };

        Assert.Equal(5, NetworkEndpointFilter.Filter(endpoints).Count);
        IReadOnlyList<NetworkEndpoint> listening =
            NetworkEndpointFilter.Filter(endpoints, null, NetworkEndpointStateFilter.Listening);
        Assert.Equal(2, listening.Count);
        Assert.Equal(NetworkEndpointState.Listen, listening[0].State);

        IReadOnlyList<NetworkEndpoint> connected =
            NetworkEndpointFilter.Filter(endpoints, null, NetworkEndpointStateFilter.Connected);
        Assert.Single(connected);
        Assert.Equal(11, connected[0].ProcessId);

        IReadOnlyList<NetworkEndpoint> tcpListen = NetworkEndpointFilter.Filter(
            endpoints,
            null,
            NetworkEndpointStateFilter.Listening,
            NetworkEndpointProtocolFilter.Tcp);
        Assert.Single(tcpListen);
        Assert.Equal(NetworkEndpointProtocol.Tcp, tcpListen[0].Protocol);

        Assert.Empty(NetworkEndpointFilter.Filter(
            endpoints,
            null,
            NetworkEndpointStateFilter.Listening,
            NetworkEndpointProtocolFilter.Udp));
    }

    [Theory]
    [InlineData(NetworkEndpointProtocolFilter.Tcp, NetworkEndpointProtocol.Tcp, 2)]
    [InlineData(NetworkEndpointProtocolFilter.TcpV6, NetworkEndpointProtocol.TcpV6, 1)]
    [InlineData(NetworkEndpointProtocolFilter.Udp, NetworkEndpointProtocol.Udp, 1)]
    [InlineData(NetworkEndpointProtocolFilter.UdpV6, NetworkEndpointProtocol.UdpV6, 1)]
    public void 四种协议筛选互不混淆(
        NetworkEndpointProtocolFilter filter,
        string expectedProtocol,
        int expectedCount)
    {
        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>
        {
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 1, null, null, "Listen", 1),
            CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 2, "10.0.0.1", 80, "Established", 1),
            CreateEndpoint(NetworkEndpointProtocol.TcpV6, "::", 3, null, null, "Listen", 1),
            CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 4, null, null, "", 1),
            CreateEndpoint(NetworkEndpointProtocol.UdpV6, "::", 5, null, null, "", 1)
        };

        IReadOnlyList<NetworkEndpoint> result = NetworkEndpointFilter.Filter(
            endpoints, null, NetworkEndpointStateFilter.All, filter);
        Assert.Equal(expectedCount, result.Count);
        foreach (NetworkEndpoint endpoint in result)
        {
            Assert.Equal(expectedProtocol, endpoint.Protocol);
        }
    }

    [Fact]
    public void 隐藏无归属只过滤PID0而保留未知归属和暂时缺少名称的其他PID()
    {
        NetworkEndpoint unowned = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50001,
            "10.0.0.1", 443, NetworkEndpointState.TimeWait, 0);
        NetworkEndpoint unknownOwner = CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 50002,
            null, null, "", -1);
        NetworkEndpoint exitedIdentityUnavailable = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50003,
            "10.0.0.3", 443, NetworkEndpointState.Established, 99);
        NetworkEndpoint named = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50004,
            "10.0.0.4", 443, NetworkEndpointState.Established, 100);
        named.ProcessName = "app";

        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>
        {
            unowned,
            unknownOwner,
            exitedIdentityUnavailable,
            named
        };

        Assert.True(unowned.IsUnowned);
        Assert.True(unknownOwner.IsOwnerUnknown);
        Assert.False(exitedIdentityUnavailable.IsUnowned);

        IReadOnlyList<NetworkEndpoint> visible = NetworkEndpointFilter.Filter(
            endpoints, null, NetworkEndpointStateFilter.All, NetworkEndpointProtocolFilter.All, true);
        Assert.Equal(3, visible.Count);
        Assert.DoesNotContain(visible, endpoint => endpoint.ProcessId == 0);
        Assert.Contains(visible, endpoint => endpoint.ProcessId == -1);
        Assert.Contains(visible, endpoint => endpoint.ProcessId == 99);
        Assert.Contains(visible, endpoint => endpoint.ProcessId == 100);
    }

    [Fact]
    public void 端点键不随状态和进程名变化且区分协议地址端口与PID()
    {
        NetworkEndpoint first = CreateEndpoint(NetworkEndpointProtocol.Tcp, "2001:0db8:0:0:0:0:0:1", 443,
            "2001:4860:4860:0:0:0:0:8888", 52000, NetworkEndpointState.SynSent, 10);
        string originalKey = first.Key;

        first.State = NetworkEndpointState.Established;
        first.ProcessName = "browser.exe";
        first.ExecutablePath = @"C:\Apps\browser.exe";
        Assert.Equal(originalKey, first.Key);

        NetworkEndpoint sameIdentity = CreateEndpoint(NetworkEndpointProtocol.Tcp,
            "2001:db8::1", 443, "2001:4860:4860::8888", 52000, NetworkEndpointState.Established, 10);
        Assert.Equal(originalKey, sameIdentity.Key);

        NetworkEndpoint differentPid = CreateEndpoint(NetworkEndpointProtocol.Tcp, "2001:db8::1", 443,
            "2001:4860:4860::8888", 52000, NetworkEndpointState.Established, 11);
        NetworkEndpoint differentProtocol = CreateEndpoint(NetworkEndpointProtocol.TcpV6, "2001:db8::1", 443,
            "2001:4860:4860::8888", 52000, NetworkEndpointState.Established, 10);
        NetworkEndpoint differentPort = CreateEndpoint(NetworkEndpointProtocol.Tcp, "2001:db8::1", 444,
            "2001:4860:4860::8888", 52000, NetworkEndpointState.Established, 10);
        Assert.NotEqual(originalKey, differentPid.Key);
        Assert.NotEqual(originalKey, differentProtocol.Key);
        Assert.NotEqual(originalKey, differentPort.Key);
    }

    [Fact]
    public void 远程通配地址和零端口不会被伪装成有效远程端点()
    {
        NetworkEndpoint listening = CreateEndpoint(NetworkEndpointProtocol.Tcp, "0.0.0.0", 80,
            "0.0.0.0", 0, NetworkEndpointState.Listen, 10);
        NetworkEndpoint udp = CreateEndpoint(NetworkEndpointProtocol.UdpV6, "::", 53,
            "::", 0, "", 0);

        Assert.Null(listening.RemoteAddress);
        Assert.Null(listening.RemotePort);
        Assert.False(listening.HasRemoteEndpoint);
        Assert.Null(udp.RemoteAddress);
        Assert.Null(udp.RemotePort);
    }

    [Fact]
    public void 应用分组优先规范路径并区分无所属已退出和未知身份()
    {
        NetworkEndpoint firstPath = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50001,
            "10.0.0.1", 443, NetworkEndpointState.Established, 10);
        firstPath.ProcessName = "app.exe";
        firstPath.ExecutablePath = @"C:\Apps\App.exe";

        NetworkEndpoint secondPath = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50002,
            "10.0.0.2", 443, NetworkEndpointState.Established, 11);
        secondPath.ProcessName = "APP.EXE";
        secondPath.ExecutablePath = @"\\?\C:\Apps\app.exe";

        NetworkEndpoint nameOnly = CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 5353,
            null, null, "", 12);
        nameOnly.ProcessName = "helper";

        NetworkEndpoint exited = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50003,
            "10.0.0.3", 443, NetworkEndpointState.TimeWait, 13);
        exited.IsProcessExited = true;

        NetworkEndpoint unknown = CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 5354,
            null, null, "", -1);
        NetworkEndpoint unowned = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 50004,
            "10.0.0.4", 80, NetworkEndpointState.TimeWait, 0);

        List<NetworkEndpoint> endpoints = new List<NetworkEndpoint>
        {
            firstPath,
            secondPath,
            nameOnly,
            exited,
            unknown,
            unowned
        };

        Assert.Equal(
            NetworkEndpointFilter.GetApplicationGroupKey(firstPath),
            NetworkEndpointFilter.GetApplicationGroupKey(secondPath));
        Assert.NotEqual(
            NetworkEndpointFilter.GetApplicationGroupKey(firstPath, true),
            NetworkEndpointFilter.GetApplicationGroupKey(firstPath, false));

        IReadOnlyList<NetworkEndpointApplicationGroup> groups =
            NetworkEndpointFilter.GroupByApplication(endpoints, true);
        Assert.Equal(5, groups.Count);
        Assert.Equal(2, groups[0].Count);
        Assert.Equal("App.exe", groups[0].DisplayName);
        Assert.Equal(2, groups[0].EstablishedCount);
        Assert.Equal(1, groups[1].UdpCount);
        Assert.Equal("exited", groups[2].Key);
        Assert.Equal("owner-unknown", groups[3].Key);
        Assert.Equal("unowned", groups[4].Key);
        Assert.Equal(1, groups[4].UnownedCount);
    }

    [Fact]
    public void 断开校验只接受完整IPv4已连接目标且不执行真实系统操作()
    {
        NetworkEndpoint valid = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 51000,
            "10.0.0.10", 443, NetworkEndpointState.Established, 10);
        Assert.True(NetworkEndpointFilter.ValidateDisconnectTarget(valid, out string validMessage));
        Assert.False(string.IsNullOrWhiteSpace(validMessage));

        NetworkEndpoint udp = CreateEndpoint(NetworkEndpointProtocol.Udp, "0.0.0.0", 53,
            null, null, "", 10);
        NetworkEndpoint tcp6 = CreateEndpoint(NetworkEndpointProtocol.TcpV6, "::1", 51001,
            "2001:db8::1", 443, NetworkEndpointState.Established, 10);
        NetworkEndpoint listening = CreateEndpoint(NetworkEndpointProtocol.Tcp, "0.0.0.0", 80,
            null, null, NetworkEndpointState.Listen, 10);
        NetworkEndpoint ipv6Remote = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 51002,
            "::1", 443, NetworkEndpointState.Established, 10);
        NetworkEndpoint missingRemotePort = CreateEndpoint(NetworkEndpointProtocol.Tcp, "127.0.0.1", 51003,
            "10.0.0.11", null, NetworkEndpointState.Established, 10);

        Assert.False(NetworkEndpointFilter.ValidateDisconnectTarget(udp, out string udpMessage));
        Assert.Contains("UDP", udpMessage);
        Assert.False(NetworkEndpointFilter.ValidateDisconnectTarget(tcp6, out string tcp6Message));
        Assert.Contains("TCPv6", tcp6Message);
        Assert.False(NetworkEndpointFilter.ValidateDisconnectTarget(listening, out _));
        Assert.False(NetworkEndpointFilter.ValidateDisconnectTarget(ipv6Remote, out _));
        Assert.False(NetworkEndpointFilter.ValidateDisconnectTarget(missingRemotePort, out _));

        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        WindowsNetworkEndpointProvider provider = new WindowsNetworkEndpointProvider();
        Assert.False(provider.DisconnectTcp(udp, out string providerMessage));
        Assert.Contains("UDP", providerMessage);
        Assert.False(provider.DisconnectTcp(tcp6, out string providerTcp6Message));
        Assert.Contains("TCPv6", providerTcp6Message);
        Assert.False(provider.DisconnectTcp(listening, out _));
    }

    /// <summary>构造测试端点；远程地址为 null 时由模型保持“无远程端点”语义。</summary>
    private static NetworkEndpoint CreateEndpoint(
        string protocol,
        string localAddress,
        int localPort,
        string? remoteAddress,
        int? remotePort,
        string state,
        int processId)
    {
        NetworkEndpoint endpoint = new NetworkEndpoint();
        endpoint.Protocol = protocol;
        endpoint.LocalAddress = localAddress;
        endpoint.LocalPort = localPort;
        endpoint.RemoteAddress = remoteAddress;
        endpoint.RemotePort = remotePort;
        endpoint.State = state;
        endpoint.ProcessId = processId;
        return endpoint;
    }
}
