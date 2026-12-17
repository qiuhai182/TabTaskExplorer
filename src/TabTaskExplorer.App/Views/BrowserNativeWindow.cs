using System.Runtime.InteropServices;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// WebView2 原生子窗口辅助：在指定父窗口下创建一个无边框子 HWND，并负责移动 / 显示 / 隐藏与销毁。
/// WebView2 控制器挂在这个子窗口上，由 BrowserPanel 按面板在窗口中的位置同步 bounds。
/// </summary>
internal sealed class BrowserNativeWindow
{
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    private IntPtr handle;

    /// <summary>子窗口句柄；未创建时为 IntPtr.Zero。</summary>
    public IntPtr Handle
    {
        get { return this.handle; }
    }

    /// <summary>在父窗口下创建子窗口；失败返回 false。</summary>
    public bool Create(IntPtr parentHandle)
    {
        if (!OperatingSystem.IsWindows() || parentHandle == IntPtr.Zero)
        {
            return false;
        }
        if (this.handle != IntPtr.Zero)
        {
            return true;
        }
        this.handle = CreateWindowExW(0, "static", string.Empty,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, 16, 16, parentHandle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (this.handle != IntPtr.Zero)
        {
            ShowWindow(this.handle, SwHide);
            return true;
        }
        return false;
    }

    /// <summary>同步位置与可见性（物理像素，相对父窗口客户区）。</summary>
    public void SetBounds(int x, int y, int width, int height, bool visible)
    {
        if (this.handle == IntPtr.Zero || !OperatingSystem.IsWindows())
        {
            return;
        }
        if (!visible || width <= 0 || height <= 0)
        {
            ShowWindow(this.handle, SwHide);
            return;
        }
        SetWindowPos(this.handle, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate | SwpShowWindow);
    }

    /// <summary>隐藏子窗口。</summary>
    public void Hide()
    {
        if (this.handle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            ShowWindow(this.handle, SwHide);
        }
    }

    /// <summary>销毁子窗口。</summary>
    public void Destroy()
    {
        if (this.handle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            DestroyWindow(this.handle);
        }
        this.handle = IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
