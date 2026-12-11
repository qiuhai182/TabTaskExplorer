using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>窗口服务实测：在测试进程内创建临时顶层窗口，不操作其他应用。</summary>
public class WindowsProcessWindowTests
{
    [Fact]
    public void 临时窗口可枚举最小化还原并响应关闭请求()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        IntPtr handle = CreateWindowEx(0, "Static", "TabTaskExplorer 临时窗口测试",
            WsOverlappedWindow, 100, 100, 420, 240, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, handle);
        try
        {
            ShowWindow(handle, SwShow);
            UpdateWindow(handle);
            Thread.Sleep(200);
            int processId = Environment.ProcessId;
            WindowsProcessProvider provider = new WindowsProcessProvider();
            WindowsProcessWindowService service = new WindowsProcessWindowService(provider);
            var windows = service.GetWindows(processId);
            Assert.Contains(windows, delegate(Kernel.Abstractions.ProcessWindowInfo window) { return window.Handle == handle.ToInt64(); });

            Assert.True(SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate));
            Thread.Sleep(100);
            Rect rectangle;
            Assert.True(GetWindowRect(handle, out rectangle));
            int pickedProcessId;
            Kernel.Abstractions.ProcessWindowInfo? pickedWindow;
            Assert.True(service.TryPickWindow(rectangle.Left + 20, rectangle.Top + 20, out pickedProcessId, out pickedWindow));
            Assert.Equal(processId, pickedProcessId);
            Assert.NotNull(pickedWindow);
            Assert.Equal(handle.ToInt64(), pickedWindow!.Handle);

            ProcessInfo? current = provider.FindProcess(processId);
            Assert.NotNull(current);
            ProcessOperationResult minimized = service.Control(processId, handle.ToInt64(),
                Kernel.Abstractions.ProcessWindowAction.Minimize, current!.StartTime);
            Assert.True(minimized.Success, minimized.Message);
            Assert.True(WaitForIconic(handle, true), "最小化后窗口状态未更新");

            ProcessOperationResult restored = service.Control(processId, handle.ToInt64(),
                Kernel.Abstractions.ProcessWindowAction.Restore, current.StartTime);
            Assert.True(restored.Success, restored.Message);
            Assert.True(WaitForIconic(handle, false), "还原后窗口仍为最小化");

            ProcessOperationResult closed = service.Control(processId, handle.ToInt64(),
                Kernel.Abstractions.ProcessWindowAction.Close, current.StartTime);
            Assert.True(closed.Success, closed.Message);
        }
        finally
        {
            if (IsWindow(handle))
            {
                DestroyWindow(handle);
            }
        }
    }

    /// <summary>等待窗口处理显示消息；测试线程需要主动取消息，ShowWindowAsync 的请求才会被处理。</summary>
    private static bool WaitForIconic(IntPtr handle, bool expected)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            Message message;
            while (PeekMessage(out message, IntPtr.Zero, 0, 0, PmRemove))
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
            if (IsIconic(handle) == expected)
            {
                return true;
            }
            Thread.Sleep(50);
        }
        return false;
    }

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);

    private const uint PmRemove = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out Rect rectangle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WordParameter;
        public IntPtr LongParameter;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Message message);

    private const uint WsOverlappedWindow = 0x00CF0000;
    private const int SwShow = 5;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint extendedStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr handle);
}
