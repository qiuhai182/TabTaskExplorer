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
        // 本程序弹出的原生菜单（#32768）由 explorer.exe 等外壳进程承载、PID 不同，
        // 但仍属于本程序界面：自截屏时不能把主窗口隐藏，也不能按“其他程序窗口”处理。
        return WindowsScreenGeometry.IsOwnOrOwnedPopupWindow(windowHandle);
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
