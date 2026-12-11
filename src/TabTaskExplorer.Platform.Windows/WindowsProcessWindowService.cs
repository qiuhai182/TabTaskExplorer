using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>Windows 顶层窗口枚举、屏幕拾取与控制；实例核对复用 ProcessInstanceGuard。</summary>
public sealed class WindowsProcessWindowService : IProcessWindowService
{
    private const int WmClose = 0x0010;
    private const int SwRestore = 9;
    private const int SwMinimize = 6;
    private const int SwMaximize = 3;

    private readonly IProcessProvider processProvider;

    /// <summary>创建窗口服务。</summary>
    /// <param name="processProvider">用于操作前核对 PID 与启动时间。</param>
    public WindowsProcessWindowService(IProcessProvider processProvider)
    {
        this.processProvider = processProvider;
    }

    /// <inheritdoc />
    public bool IsSupported
    {
        get { return true; }
    }

    /// <inheritdoc />
    public IReadOnlyList<ProcessWindowInfo> GetWindows(int processId)
    {
        List<ProcessWindowInfo> windows = new List<ProcessWindowInfo>();
        EnumWindows(delegate(IntPtr handle, IntPtr parameter)
        {
            uint ownerProcessId;
            GetWindowThreadProcessId(handle, out ownerProcessId);
            if ((int)ownerProcessId != processId || !IsWindowVisible(handle) || GetAncestor(handle, 2) != handle)
            {
                return true;
            }
            string title = ReadWindowText(handle);
            windows.Add(new ProcessWindowInfo
            {
                Handle = handle.ToInt64(),
                Title = title,
                StateText = IsIconic(handle) ? "最小化" : (IsZoomed(handle) ? "最大化" : "正常")
            });
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    /// <inheritdoc />
    public bool TryPickWindow(int x, int y, out int processId, out ProcessWindowInfo? window)
    {
        processId = 0;
        window = null;
        IntPtr handle = WindowFromPoint(new Point(x, y));
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        IntPtr root = GetAncestor(handle, 2);
        if (root != IntPtr.Zero)
        {
            handle = root;
        }
        uint ownerProcessId;
        GetWindowThreadProcessId(handle, out ownerProcessId);
        if (ownerProcessId == 0)
        {
            return false;
        }
        processId = (int)ownerProcessId;
        window = new ProcessWindowInfo
        {
            Handle = handle.ToInt64(),
            Title = ReadWindowText(handle),
            StateText = IsIconic(handle) ? "最小化" : (IsZoomed(handle) ? "最大化" : "正常")
        };
        return true;
    }

    /// <inheritdoc />
    public ProcessOperationResult Control(int processId, long windowHandle, ProcessWindowAction action, DateTime? expectedStartTime)
    {
        ProcessInfo? current = this.processProvider.FindProcess(processId);
        string? identityError = ProcessInstanceGuard.Verify(current, processId, expectedStartTime, expectedStartTime.HasValue);
        if (identityError != null)
        {
            return ProcessOperationResult.Fail(identityError);
        }

        IntPtr handle = new IntPtr(windowHandle);
        if (handle == IntPtr.Zero)
        {
            IReadOnlyList<ProcessWindowInfo> windows = this.GetWindows(processId);
            if (windows.Count == 0)
            {
                return ProcessOperationResult.Fail("该进程没有可操作的可见顶层窗口");
            }
            handle = new IntPtr(windows[0].Handle);
        }
        if (!IsWindow(handle))
        {
            return ProcessOperationResult.Fail("窗口已关闭或句柄无效");
        }

        if (action == ProcessWindowAction.Close)
        {
            bool posted = PostMessage(handle, WmClose, IntPtr.Zero, IntPtr.Zero);
            return posted
                ? ProcessOperationResult.Ok("已发送关闭窗口请求，目标进程可提示保存未完成工作")
                : ProcessOperationResult.Fail("发送关闭窗口请求失败，Win32错误码=" + Marshal.GetLastWin32Error());
        }

        bool accepted;
        if (action == ProcessWindowAction.BringToFront)
        {
            if (IsIconic(handle))
            {
                ShowWindowAsync(handle, SwRestore);
            }
            accepted = SetForegroundWindow(handle);
            if (!accepted && IsWindow(handle))
            {
                return ProcessOperationResult.Fail("Windows 拒绝了前台切换；请手动点击目标窗口");
            }
        }
        else
        {
            int command = action == ProcessWindowAction.Minimize ? SwMinimize
                : action == ProcessWindowAction.Maximize ? SwMaximize : SwRestore;
            accepted = ShowWindowAsync(handle, command);
        }
        if (!accepted)
        {
            int errorCode = Marshal.GetLastWin32Error();
            return ProcessOperationResult.Fail("窗口操作未被接受，Win32错误码=" + errorCode
                + "；权限不足时请以管理员身份运行", errorCode, errorCode == 5);
        }
        return ProcessOperationResult.Ok("窗口操作完成：" + action);
    }

    /// <summary>读取窗口标题；空标题返回空字符串。</summary>
    private static string ReadWindowText(IntPtr handle)
    {
        int length = GetWindowTextLength(handle);
        if (length <= 0)
        {
            return string.Empty;
        }
        StringBuilder builder = new StringBuilder(length + 1);
        GetWindowText(handle, builder, builder.Capacity);
        return builder.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;

        public Point(int x, int y)
        {
            this.X = x;
            this.Y = y;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maximumCount);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr handle, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr handle, int message, IntPtr wordParameter, IntPtr longParameter);
}
