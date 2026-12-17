using System.Runtime.InteropServices;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// WebView2 原生子窗口辅助：在指定父窗口下创建一个无边框子 HWND，并负责移动 / 显示 / 隐藏与销毁。
/// WebView2 控制器挂在这个子窗口上，由 BrowserPanel 按面板在窗口中的位置同步 bounds。
/// 子窗口使用自绘主题背景色，避免在 WebView2 子窗口首帧绘制前露出系统默认白底。
/// </summary>
internal sealed class BrowserNativeWindow
{
    private const uint WsChild = 0x40000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint WmEraseBkgnd = 0x0014;
    private const string WindowClassName = "TabTaskExplorerBrowserHost";
    private const string FallbackWindowClassName = "static";

    private static readonly object ClassLock = new object();
    private static readonly object BrushLock = new object();
    private static ushort registeredClassAtom;
    private static WindowProcDelegate? windowProcKeepAlive;
    private static IntPtr themeBackgroundBrush = IntPtr.Zero;
    private static uint currentBackgroundColorRef;

    private IntPtr handle;

    static BrowserNativeWindow()
    {
        SetBackgroundColor(System.Drawing.Color.FromArgb(255, 25, 25, 25));
    }

    /// <summary>子窗口句柄；未创建时为 IntPtr.Zero。</summary>
    public IntPtr Handle
    {
        get { return this.handle; }
    }

    /// <summary>更新所有原生宿主子窗口的擦除背景色（与程序主题背景一致）。</summary>
    public static void SetBackgroundColor(System.Drawing.Color color)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        uint colorRef = (uint)(color.R | (color.G << 8) | (color.B << 16));
        IntPtr old = IntPtr.Zero;
        lock (BrushLock)
        {
            if (themeBackgroundBrush != IntPtr.Zero && currentBackgroundColorRef == colorRef)
            {
                return;
            }
            IntPtr created = CreateSolidBrush(colorRef);
            if (created == IntPtr.Zero)
            {
                return;
            }
            old = themeBackgroundBrush;
            themeBackgroundBrush = created;
            currentBackgroundColorRef = colorRef;
        }
        if (old != IntPtr.Zero)
        {
            try
            {
                DeleteObject(old);
            }
            catch
            {
                // 忽略旧画刷释放异常
            }
        }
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
        string className = EnsureWindowClass() != 0 ? WindowClassName : FallbackWindowClassName;
        IntPtr moduleHandle = GetModuleHandleW(IntPtr.Zero);
        // 创建时不带 WS_VISIBLE，避免显示 16x16 初始窗口时闪现系统默认底色
        this.handle = CreateWindowExW(0, className, string.Empty,
            WsChild | WsClipChildren | WsClipSiblings,
            0, 0, 16, 16, parentHandle, IntPtr.Zero, moduleHandle, IntPtr.Zero);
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

    private static ushort EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (registeredClassAtom != 0)
            {
                return registeredClassAtom;
            }
            WindowProcDelegate proc = WindowProc;
            WndClassEx windowClass = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = GetModuleHandleW(IntPtr.Zero),
                hIcon = IntPtr.Zero,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszMenuName = null,
                lpszClassName = WindowClassName,
                hIconSm = IntPtr.Zero,
            };
            ushort atom = RegisterClassExW(ref windowClass);
            if (atom != 0)
            {
                registeredClassAtom = atom;
                windowProcKeepAlive = proc;
            }
            return registeredClassAtom;
        }
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmEraseBkgnd)
        {
            IntPtr brush;
            lock (BrushLock)
            {
                brush = themeBackgroundBrush;
            }
            if (brush != IntPtr.Zero && wParam != IntPtr.Zero)
            {
                if (GetClientRect(hWnd, out Rect rect))
                {
                    FillRect(wParam, ref rect, brush);
                }
            }
            return new IntPtr(1);
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref Rect lprc, IntPtr hbr);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(IntPtr lpModuleName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
