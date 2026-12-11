using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>
/// 网络端点采集与断开能力。平台实现只返回真实读取到的数据；
/// 不支持的协议或操作必须通过能力说明和失败消息明确告知调用方。
/// </summary>
public interface INetworkEndpointProvider
{
    /// <summary>获取当前平台是否支持枚举 TCP/UDP（含 IPv6）端点。</summary>
    bool CanListEndpoints { get; }

    /// <summary>获取当前平台是否支持断开 IPv4 TCP 连接。</summary>
    bool CanDisconnectIPv4Tcp { get; }

    /// <summary>获取面向用户的平台能力说明；不支持时说明原因或所需权限。</summary>
    string CapabilityDescription { get; }

    /// <summary>
    /// 枚举当前网络端点。单次系统表读取失败不应抛出到界面；
    /// 可返回已成功读取的部分，全部失败时返回空列表。
    /// </summary>
    /// <returns>端点快照；没有数据或采集失败时为空列表。</returns>
    IReadOnlyList<NetworkEndpoint> ListEndpoints();

    /// <summary>
    /// 断开一条 TCP 连接。契约只允许已具备完整本地/远程 IPv4 地址和端口的 TCP 端点；
    /// UDP、TCPv6、监听项、缺少远程端点或其他平台必须返回 false，不执行系统变更。
    /// </summary>
    /// <param name="endpoint">要断开的端点。</param>
    /// <param name="message">成功或失败的中文说明；失败时包含不支持、参数错误或权限原因。</param>
    /// <returns>系统调用成功返回 true；其他情况返回 false。</returns>
    bool DisconnectTcp(NetworkEndpoint endpoint, out string message);
}
