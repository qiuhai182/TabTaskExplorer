using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>Windows 网络端点实表读取测试：只枚举，不断开任何连接。</summary>
public class WindowsNetworkEndpointTests
{
    [Fact]
    public void 本机TCP与UDP端点能够真实枚举且字段合法()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        WindowsNetworkEndpointProvider provider = new WindowsNetworkEndpointProvider();
        IReadOnlyList<NetworkEndpoint> endpoints = provider.ListEndpoints();
        Assert.NotEmpty(endpoints);
        bool sawTcp = false;
        bool sawUdp = false;
        foreach (NetworkEndpoint endpoint in endpoints)
        {
            Assert.False(string.IsNullOrWhiteSpace(endpoint.Protocol));
            Assert.InRange(endpoint.LocalPort, 1, 65535);
            Assert.False(string.IsNullOrWhiteSpace(endpoint.LocalAddress));
            if (endpoint.Protocol == NetworkEndpointProtocol.Tcp || endpoint.Protocol == NetworkEndpointProtocol.TcpV6)
            {
                sawTcp = true;
            }
            if (endpoint.Protocol == NetworkEndpointProtocol.Udp || endpoint.Protocol == NetworkEndpointProtocol.UdpV6)
            {
                sawUdp = true;
            }
        }
        Assert.True(sawTcp, "至少应读取到本机 TCP 端点");
        Assert.True(sawUdp, "至少应读取到本机 UDP 端点");
    }

    [Fact]
    public void 临时IPv4TCP连接可以被断开()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        TcpClient client = new TcpClient();
        TcpClient? accepted = null;
        try
        {
            client.Connect(IPAddress.Loopback, port);
            accepted = listener.AcceptTcpClient();
            WindowsNetworkEndpointProvider provider = new WindowsNetworkEndpointProvider();
            NetworkEndpoint? target = null;
            for (int attempt = 0; attempt < 20 && target == null; attempt++)
            {
                IReadOnlyList<NetworkEndpoint> endpoints = provider.ListEndpoints();
                foreach (NetworkEndpoint endpoint in endpoints)
                {
                    if (endpoint.Protocol == NetworkEndpointProtocol.Tcp
                        && endpoint.ProcessId == Process.GetCurrentProcess().Id
                        && endpoint.RemotePort == port
                        && endpoint.State == NetworkEndpointState.Established)
                    {
                        target = endpoint;
                        break;
                    }
                }
                if (target == null)
                {
                    Thread.Sleep(150);
                }
            }
            Assert.NotNull(target);
            bool success = provider.DisconnectTcp(target!, out string message);
            if (!success)
            {
                // 普通权限下 SetTcpEntry 会被系统拒绝；必须如实给出权限原因，不能伪造断开成功。
                Assert.Contains("权限不足", message);
                return;
            }
            bool disappeared = false;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                bool stillExists = false;
                foreach (NetworkEndpoint endpoint in provider.ListEndpoints())
                {
                    if (endpoint.Protocol == NetworkEndpointProtocol.Tcp
                        && endpoint.ProcessId == target!.ProcessId
                        && endpoint.LocalPort == target.LocalPort
                        && endpoint.RemotePort == port)
                    {
                        stillExists = true;
                        break;
                    }
                }
                if (!stillExists)
                {
                    disappeared = true;
                    break;
                }
                Thread.Sleep(200);
            }
            Assert.True(disappeared, "断开请求成功后，临时端点应在系统表中消失");
        }
        finally
        {
            client.Close();
            accepted?.Close();
            listener.Stop();
        }
    }
}
