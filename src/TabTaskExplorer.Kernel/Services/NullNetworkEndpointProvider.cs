using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>未知平台的网络端点空实现：明确说明不支持，不返回伪造端点。</summary>
public sealed class NullNetworkEndpointProvider : INetworkEndpointProvider
{
    /// <summary>不支持枚举。</summary>
    public bool CanListEndpoints { get { return false; } }

    /// <summary>不支持断开。</summary>
    public bool CanDisconnectIPv4Tcp { get { return false; } }

    /// <summary>平台说明。</summary>
    public string CapabilityDescription { get { return "当前平台暂不支持 TCP/UDP 网络端点枚举。"; } }

    /// <summary>返回空列表。</summary>
    /// <returns>空列表。</returns>
    public IReadOnlyList<NetworkEndpoint> ListEndpoints()
    {
        return Array.Empty<NetworkEndpoint>();
    }

    /// <summary>返回不支持结果。</summary>
    /// <param name="endpoint">端点。</param>
    /// <param name="message">不支持说明。</param>
    /// <returns>始终 false。</returns>
    public bool DisconnectTcp(NetworkEndpoint endpoint, out string message)
    {
        message = "当前平台不支持断开 TCP 连接。";
        return false;
    }
}
