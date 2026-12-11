using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace TabTaskExplorer.App.Services;

/// <summary>启动弹出屏幕的模式常量。</summary>
public static class StartupScreenModes
{
    /// <summary>主屏幕（默认）。</summary>
    public const string Primary = "Primary";

    /// <summary>程序启动时鼠标指针所在的屏幕。</summary>
    public const string Mouse = "Mouse";

    /// <summary><see cref="AppSettings.StartupScreenKey"/> 指定的屏幕。</summary>
    public const string Screen = "Screen";
}

/// <summary>设置窗口中一个可选的显示器条目。</summary>
public sealed class StartupScreenOption
{
    /// <summary>持久化用的屏幕标识。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>下拉框中显示的文字。</summary>
    public string DisplayText { get; set; } = string.Empty;

    /// <summary>对应的 Avalonia 屏幕对象。</summary>
    public Screen Screen { get; set; } = null!;
}

/// <summary>
/// 启动弹出屏幕：枚举当前显示器、解析设置里的目标屏幕，并在窗口显示前把它居中放到目标屏幕的工作区。
/// 屏幕被拔掉或配置失效时一律回退主屏幕，不阻断程序启动。
/// </summary>
public static class StartupScreenService
{
    /// <summary>枚举当前所有显示器，按屏幕坐标从左到右、从上到下排序。</summary>
    public static IReadOnlyList<StartupScreenOption> GetOptions(Window window)
    {
        List<StartupScreenOption> options = new List<StartupScreenOption>();
        try
        {
            List<Screen> sorted = new List<Screen>(window.Screens.All);
            sorted.Sort(delegate (Screen a, Screen b)
            {
                int byX = a.Bounds.X.CompareTo(b.Bounds.X);
                return byX != 0 ? byX : a.Bounds.Y.CompareTo(b.Bounds.Y);
            });
            for (int i = 0; i < sorted.Count; i++)
            {
                Screen screen = sorted[i];
                string text = "屏幕 " + (i + 1) + " · " + screen.Bounds.Width + "×" + screen.Bounds.Height
                    + (screen.IsPrimary ? "（主屏）" : string.Empty);
                options.Add(new StartupScreenOption
                {
                    Key = BuildKey(screen),
                    DisplayText = text,
                    Screen = screen,
                });
            }
        }
        catch (Exception error)
        {
            UiLogger.LogError("启动屏幕", "枚举显示器失败，启动屏幕设置将回退到主屏幕", error);
        }
        return options;
    }

    /// <summary>生成显示器标识：名称 + 当前分辨率与位置，热插拔后可据此找回同一块屏幕。</summary>
    public static string BuildKey(Screen screen)
    {
        return screen.DisplayName + "|" + screen.Bounds.X + "," + screen.Bounds.Y + ","
            + screen.Bounds.Width + "," + screen.Bounds.Height;
    }

    /// <summary>按设置解析目标屏幕；无法解析时返回 null，由调用方保持系统默认位置。</summary>
    public static Screen? Resolve(Window window, AppSettings settings)
    {
        try
        {
            Screens screens = window.Screens;
            if (screens == null)
            {
                return null;
            }
            string mode = string.IsNullOrWhiteSpace(settings.StartupScreenMode)
                ? StartupScreenModes.Primary
                : settings.StartupScreenMode;
            if (string.Equals(mode, StartupScreenModes.Mouse, StringComparison.Ordinal))
            {
                PixelPoint? cursor = TryGetCursorPosition();
                Screen? cursorScreen = cursor.HasValue ? screens.ScreenFromPoint(cursor.Value) : null;
                return cursorScreen ?? screens.Primary;
            }
            if (string.Equals(mode, StartupScreenModes.Screen, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(settings.StartupScreenKey))
            {
                foreach (StartupScreenOption option in GetOptions(window))
                {
                    if (string.Equals(option.Key, settings.StartupScreenKey, StringComparison.Ordinal))
                    {
                        return option.Screen;
                    }
                }
                // 分辨率变了但显示器还在时，按名称再找一次，避免用户的屏幕选择白白失效
                string displayName = settings.StartupScreenKey.Split('|')[0];
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    foreach (Screen screen in screens.All)
                    {
                        if (string.Equals(screen.DisplayName, displayName, StringComparison.Ordinal))
                        {
                            return screen;
                        }
                    }
                }
                UiLogger.Log("启动屏幕", "配置的屏幕已不可用，已回退到主屏幕：配置标识=" + settings.StartupScreenKey);
            }
            return screens.Primary;
        }
        catch (Exception error)
        {
            UiLogger.LogError("启动屏幕", "解析目标屏幕失败，保持系统默认窗口位置", error);
            return null;
        }
    }

    /// <summary>把窗口居中放到设置指定的屏幕工作区；显示前调用决定启动位置，显示后调用可立即生效。</summary>
    public static void Apply(Window window, AppSettings settings)
    {
        Screen? screen = Resolve(window, settings);
        if (screen == null)
        {
            UiLogger.Log("启动屏幕", "应用启动屏幕跳过：没有可用的屏幕信息");
            return;
        }
        PixelRect area = screen.WorkingArea;
        double scaling = screen.Scaling > 0.1 ? screen.Scaling : 1;
        double width = double.IsNaN(window.Width) || window.Width <= 0 ? 1200 : window.Width;
        double height = double.IsNaN(window.Height) || window.Height <= 0 ? 800 : window.Height;
        int pixelWidth = (int)Math.Round(width * scaling);
        int pixelHeight = (int)Math.Round(height * scaling);
        int x = area.X + Math.Max(0, (area.Width - pixelWidth) / 2);
        int y = area.Y + Math.Max(0, (area.Height - pixelHeight) / 2);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint(x, y);
        UiLogger.Log("启动屏幕", "窗口已定位到目标屏幕：模式=" + settings.StartupScreenMode
            + " 屏幕=" + screen.DisplayName + " 主屏幕=" + screen.IsPrimary
            + " 目标标识=" + BuildKey(screen) + " 工作区=" + area
            + " 窗口物理尺寸=" + pixelWidth + "×" + pixelHeight + " 位置=" + x + "," + y);
    }

    /// <summary>获取鼠标指针的物理屏幕坐标；目前仅 Windows 支持，其他平台返回 null 并回退主屏幕。</summary>
    private static PixelPoint? TryGetCursorPosition()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            return GetCursorPos(out NativePoint point) ? new PixelPoint(point.X, point.Y) : null;
        }
        catch (Exception error)
        {
            UiLogger.LogError("启动屏幕", "读取鼠标位置失败，回退到主屏幕", error);
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [SupportedOSPlatform("windows")]
    private static extern bool GetCursorPos(out NativePoint point);
}
