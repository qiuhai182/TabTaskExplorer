using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>进程窗口操作类型。</summary>
public enum ProcessWindowAction
{
    /// <summary>置于前台，最小化时先还原。</summary>
    BringToFront,

    /// <summary>还原为普通大小。</summary>
    Restore,

    /// <summary>最小化。</summary>
    Minimize,

    /// <summary>最大化。</summary>
    Maximize,

    /// <summary>发送关闭请求，不直接结束进程。</summary>
    Close
}

/// <summary>进程顶层窗口信息；句柄仅在当前桌面会话内有效。</summary>
public sealed class ProcessWindowInfo
{
    /// <summary>窗口句柄数值。</summary>
    public long Handle { get; set; }

    /// <summary>窗口标题。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>正常、最小化或最大化。</summary>
    public string StateText { get; set; } = "正常";
}

/// <summary>进程窗口枚举、拾取与控制；不支持的平台返回明确原因。</summary>
public interface IProcessWindowService
{
    /// <summary>当前平台是否支持窗口枚举和控制。</summary>
    bool IsSupported { get; }

    /// <summary>枚举进程的可见顶层窗口。</summary>
    /// <param name="processId">进程编号。</param>
    /// <returns>窗口列表；不支持或没有窗口时为空。</returns>
    IReadOnlyList<ProcessWindowInfo> GetWindows(int processId);

    /// <summary>取屏幕坐标处的顶层窗口及其进程编号。</summary>
    /// <param name="x">屏幕物理横坐标。</param>
    /// <param name="y">屏幕物理纵坐标。</param>
    /// <param name="processId">所属进程编号。</param>
    /// <param name="window">窗口信息。</param>
    /// <returns>取到真实应用窗口返回 true。</returns>
    bool TryPickWindow(int x, int y, out int processId, out ProcessWindowInfo? window);

    /// <summary>对指定窗口执行操作，并在操作前核对进程启动时间。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="windowHandle">窗口句柄；为 0 时选择该进程最前面的顶层窗口。</param>
    /// <param name="action">窗口动作。</param>
    /// <param name="expectedStartTime">预期启动时间；无法核对时由实现拒绝高风险关闭动作。</param>
    /// <returns>结构化执行结果。</returns>
    ProcessOperationResult Control(int processId, long windowHandle, ProcessWindowAction action, DateTime? expectedStartTime);
}

/// <summary>不支持窗口控制的平台使用该空实现，不伪造成功结果。</summary>
public sealed class NullProcessWindowService : IProcessWindowService
{
    /// <inheritdoc />
    public bool IsSupported
    {
        get { return false; }
    }

    /// <inheritdoc />
    public IReadOnlyList<ProcessWindowInfo> GetWindows(int processId)
    {
        return Array.Empty<ProcessWindowInfo>();
    }

    /// <inheritdoc />
    public bool TryPickWindow(int x, int y, out int processId, out ProcessWindowInfo? window)
    {
        processId = 0;
        window = null;
        return false;
    }

    /// <inheritdoc />
    public ProcessOperationResult Control(int processId, long windowHandle, ProcessWindowAction action, DateTime? expectedStartTime)
    {
        return ProcessOperationResult.Unsupported("当前平台暂不支持进程窗口控制");
    }
}
