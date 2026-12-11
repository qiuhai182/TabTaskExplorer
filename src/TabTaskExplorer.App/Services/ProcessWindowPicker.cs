using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using TabTaskExplorer.Kernel.Abstractions;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 跨进程窗口拾取：Windows 使用低级鼠标钩子与 Esc 轮询，不激活目标窗口；
/// 其他平台通过同一接口返回不支持，由界面明确提示。
/// </summary>
public sealed class ProcessWindowPicker : IDisposable
{
    private const int WhMouseHookLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int VkEscape = 0x1B;

    private readonly IProcessWindowService windowService;
    private LowLevelMouseProc? mouseProc;
    private IntPtr mouseHook;
    private DispatcherTimer? escapeTimer;
    private Action<int, string>? completed;

    /// <summary>创建拾取器。</summary>
    /// <param name="windowService">平台窗口查询服务。</param>
    public ProcessWindowPicker(IProcessWindowService windowService)
    {
        this.windowService = windowService;
    }

    /// <summary>当前是否正在拾取。</summary>
    public bool IsPicking { get; private set; }

    /// <summary>开始全局拾取；重复调用会取消旧会话。</summary>
    /// <param name="onPicked">完成回调，在 UI 线程执行。</param>
    public void Start(Action<int, string> onPicked)
    {
        this.Stop(false);
        this.completed = onPicked;
        if (!this.windowService.IsSupported || !OperatingSystem.IsWindows())
        {
            UiLogger.Log("进程监控", "窗口拾取不可用：当前平台不支持全局窗口查询");
            onPicked(0, "当前平台不支持窗口拾取");
            return;
        }
        this.mouseProc = this.MouseHookCallback;
        using Process current = Process.GetCurrentProcess();
        using ProcessModule? module = current.MainModule;
        IntPtr moduleHandle = module == null ? IntPtr.Zero : GetModuleHandle(module.ModuleName);
        this.mouseHook = SetWindowsHookEx(WhMouseHookLl, this.mouseProc, moduleHandle, 0);
        if (this.mouseHook == IntPtr.Zero)
        {
            int errorCode = Marshal.GetLastWin32Error();
            UiLogger.Log("进程监控", "窗口拾取启动失败：无法安装鼠标钩子 Win32错误码=" + errorCode);
            onPicked(0, "窗口拾取启动失败，错误码=" + errorCode);
            return;
        }
        this.IsPicking = true;
        this.escapeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        this.escapeTimer.Tick += this.OnEscapeTimerTick;
        this.escapeTimer.Start();
        UiLogger.Log("进程监控", "窗口拾取已开始：请单击目标窗口，按 Esc 取消");
    }

    /// <summary>取消拾取并卸载钩子。</summary>
    public void Cancel()
    {
        this.Stop(true);
    }

    /// <summary>停止计时和钩子。</summary>
    /// <param name="logCancel">是否记录用户取消。</param>
    private void Stop(bool logCancel)
    {
        if (this.escapeTimer != null)
        {
            this.escapeTimer.Stop();
            this.escapeTimer.Tick -= this.OnEscapeTimerTick;
            this.escapeTimer = null;
        }
        if (this.mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(this.mouseHook);
            this.mouseHook = IntPtr.Zero;
        }
        this.mouseProc = null;
        this.IsPicking = false;
        this.completed = null;
        if (logCancel)
        {
            UiLogger.Log("进程监控", "窗口拾取已取消并卸载鼠标钩子");
        }
    }

    private void OnEscapeTimerTick(object? sender, EventArgs e)
    {
        if ((GetAsyncKeyState(VkEscape) & 0x8000) != 0)
        {
            Action<int, string>? callback = this.completed;
            this.Stop(true);
            callback?.Invoke(0, "已取消窗口拾取");
        }
    }

    private IntPtr MouseHookCallback(int code, IntPtr wordParameter, IntPtr longParameter)
    {
        if (code >= 0 && wordParameter == (IntPtr)WmLButtonDown && this.IsPicking)
        {
            MsLLHookStruct data = Marshal.PtrToStructure<MsLLHookStruct>(longParameter);
            int processId;
            ProcessWindowInfo? window;
            bool picked = this.windowService.TryPickWindow(data.Point.X, data.Point.Y, out processId, out window);
            Action<int, string>? callback = this.completed;
            this.Stop(false);
            if (picked && processId > 0)
            {
                string title = window?.Title ?? string.Empty;
                UiLogger.Log("进程监控", "窗口拾取命中：进程编号=" + processId + " 窗口标题=" + title
                    + " 屏幕横坐标=" + data.Point.X + " 纵坐标=" + data.Point.Y);
                callback?.Invoke(processId, title);
            }
            else
            {
                UiLogger.Log("进程监控", "窗口拾取未命中顶层窗口：屏幕横坐标=" + data.Point.X + " 纵坐标=" + data.Point.Y);
                callback?.Invoke(0, "未找到该位置的顶层窗口");
            }
            // 吞掉本次单击，避免把目标应用带到前台或触发其按钮。
            return (IntPtr)1;
        }
        return CallNextHookEx(this.mouseHook, code, wordParameter, longParameter);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this.Stop(false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLLHookStruct
    {
        public Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wordParameter, IntPtr longParameter);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookEx(int hookType, LowLevelMouseProc callback, IntPtr moduleHandle, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wordParameter, IntPtr longParameter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
