using System;
using System.Runtime.InteropServices;
using TabTaskExplorer.Kernel.Abstractions;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>Windows 前台窗口记录与恢复。</summary>
public class WindowsForegroundWindowService : IForegroundWindowService
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    /// <inheritdoc />
    public IntPtr CaptureForegroundWindow()
    {
        return GetForegroundWindow();
    }

    /// <inheritdoc />
    public bool IsOwnProcessWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }
        uint processId = 0;
        GetWindowThreadProcessId(windowHandle, out processId);
        return processId == (uint)Environment.ProcessId;
    }

    /// <inheritdoc />
    public bool RestoreForegroundWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !IsWindow(windowHandle))
        {
            return false;
        }
        return SetForegroundWindow(windowHandle);
    }
}
