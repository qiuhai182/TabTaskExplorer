using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// Windows 原生外壳右键菜单弹窗：先放本程序命令，再把 IContextMenu 生成的系统静态动词与全部第三方扩展
/// 插入同一张原生菜单，用 TrackPopupMenuEx 显示，并转发 WM_INITMENUPOPUP / WM_DRAWITEM /
/// WM_MEASUREITEM / WM_MENUCHAR 给 IContextMenu2 / IContextMenu3。
/// 多选时把同一目录下的全部选中项一起交给外壳，扩展的批量命令据此一次处理全部对象。
/// 构建在专用 STA 线程里进行，超时或出错立即降级返回，绝不阻塞界面线程。
/// </summary>
internal static class WindowsShellMenuPopup
{
    /// <summary>本程序命令编号起点（十六进制 0x8000），避开外壳菜单 1 到 0x7FFF 的编号段。</summary>
    private const int OwnCommandBase = 0x8000;

    /// <summary>外壳菜单命令编号起点；0 保留给“用户取消”。</summary>
    private const int ShellCommandFirst = 1;

    /// <summary>外壳菜单命令编号上界。</summary>
    private const int ShellCommandLast = 0x7FFF;

    /// <summary>Shell 视图背景对象编号（SVGIO_BACKGROUND）。</summary>
    private const uint ShellViewBackground = 0;

    /// <summary>唤起命令时 ptInvoke 坐标有效。</summary>
    private const int InvokeMaskPtInvoke = 0x20000000;

    /// <summary>菜单项：级联子菜单。</summary>
    private const uint MenuPopup = 0x00000010;

    /// <summary>窗口消息：取消当前菜单模式。</summary>
    private const uint WmCancelMode = 0x001F;

    /// <summary>窗口消息：空消息，TrackPopupMenu 结束后用来修正前台激活状态。</summary>
    private const uint WmNull = 0x0000;

    /// <summary>TrackPopupMenuEx：返回用户选择的命令编号而不是发送 WM_COMMAND。</summary>
    private const uint TrackPopupReturnCommand = 0x0100;

    /// <summary>TrackPopupMenuEx：允许在菜单上用右键选择。</summary>
    private const uint TrackPopupRightButton = 0x0002;

    /// <summary>菜单项：普通文本项。</summary>
    private const uint MenuString = 0x00000000;

    /// <summary>菜单项：分隔线。</summary>
    private const uint MenuSeparator = 0x00000800;

    /// <summary>MENUITEMINFO.fMask：状态。</summary>
    private const uint MiiMState = 0x00000001;

    /// <summary>MENUITEMINFO.fMask：命令编号。</summary>
    private const uint MiiMId = 0x00000002;

    /// <summary>MENUITEMINFO.fMask：子菜单句柄。</summary>
    private const uint MiiMSubMenu = 0x00000004;

    /// <summary>MENUITEMINFO.fMask：扩展数据。</summary>
    private const uint MiiMData = 0x00000020;

    /// <summary>MENUITEMINFO.fMask：显示文字。</summary>
    private const uint MiiMString = 0x00000040;

    /// <summary>MENUITEMINFO.fMask：位图。</summary>
    private const uint MiiMBitmap = 0x00000080;

    /// <summary>MENUITEMINFO.fMask：类型标志。</summary>
    private const uint MiiMFType = 0x00000100;

    /// <summary>MENUITEMINFO 读取/恢复时关注的全部字段。</summary>
    private const uint MiiMFull = MiiMState | MiiMId | MiiMSubMenu | MiiMData | MiiMString | MiiMBitmap | MiiMFType;

    /// <summary>按位置读取/删除菜单项。</summary>
    private const uint MenuByPosition = 0x00000400;

    /// <summary>菜单项：灰化不可用。</summary>
    private const uint MenuGrayed = 0x00000001;

    /// <summary>菜单项：禁用。</summary>
    private const uint MenuDisabled = 0x00000002;

    /// <summary>窗口消息：绘制所有者绘制菜单项。</summary>
    private const uint WmDrawItem = 0x002B;

    /// <summary>窗口消息：测量所有者绘制菜单项。</summary>
    private const uint WmMeasureItem = 0x002C;

    /// <summary>窗口消息：弹出子菜单前通知所有者填充动态项。</summary>
    private const uint WmInitMenuPopup = 0x0117;

    /// <summary>窗口消息：菜单字符查找。</summary>
    private const uint WmMenuChar = 0x0120;

    /// <summary>所有者窗口类名：用于接收菜单消息并转发给外壳扩展。</summary>
    private const string OwnerClassName = "TabTaskExplorerShellMenuOwner";

    /// <summary>当前正在显示菜单的会话，供窗口过程转发消息时取用（同一时刻只允许一个菜单）。</summary>
    private static MenuSession? activeSession;

    /// <summary>保护 activeSession 的锁。</summary>
    private static readonly object SessionLock = new object();

    /// <summary>窗口过程委托实例，注册窗口类后必须长期持有，避免被回收。</summary>
    private static WindowProcDelegate? ownerWindowProc;

    /// <summary>窗口类是否已注册。</summary>
    private static bool ownerClassRegistered;

    /// <summary>是否已按系统深色主题初始化原生菜单；只初始化一次。</summary>
    private static bool menuThemeInitialized;

    /// <summary>uxtheme!SetPreferredAppMode 的函数指针；系统不支持时为 Zero。</summary>
    private static IntPtr setPreferredAppModePointer;

    /// <summary>uxtheme!FlushMenuThemes 的函数指针；系统不支持时为 Zero。</summary>
    private static IntPtr flushMenuThemesPointer;

    /// <summary>构建外壳菜单的等待上限（毫秒）：TortoiseGit / TortoiseSVN 等重型扩展首次初始化可能超过 2.5 秒，
    /// 上限设为 8 秒；超时即降级回自有菜单，等待期间不占用界面线程。</summary>
    private const int BuildTimeoutMilliseconds = 8000;

    /// <summary>弹出原生外壳右键菜单；构建超时或失败时返回未弹出，由调用方退回自有菜单。</summary>
    public static async Task<NativeContextMenuResult> ShowAsync(NativeContextMenuRequest request)
    {
        NativeContextMenuResult immediate = new NativeContextMenuResult();
        immediate.Supported = true;
        immediate.MenuShown = false;
        if (request == null || (request.Paths.Count == 0 && !request.IsBackground))
        {
            immediate.Message = "原生右键菜单请求为空（没有目标路径）";
            return immediate;
        }
        MenuSession session = new MenuSession(request);
        lock (SessionLock)
        {
            if (activeSession != null)
            {
                // 上一张菜单仍在构建或显示：本次请求直接吞掉，绝不能再弹一张降级菜单叠加。
                immediate.SuppressFallback = true;
                immediate.Message = "已有原生右键菜单正在构建或显示，本次重复请求已忽略";
                return immediate;
            }
            activeSession = session;
        }
        Thread worker = new Thread(session.Run);
        worker.SetApartmentState(ApartmentState.STA);
        worker.IsBackground = true;
        worker.Name = "TabTaskExplorerShellMenu";
        worker.Start();
        Task ready = session.BuiltTask;
        Task completed = await Task.WhenAny(ready, Task.Delay(BuildTimeoutMilliseconds));
        if (completed != ready)
        {
            // 超时降级：让工作线程在显示菜单前自行放弃，避免再弹出一张菜单
            session.RequestCancel();
            ReportBuildTimeout(request, session.BuildStage);
            lock (SessionLock)
            {
                if (activeSession == session)
                {
                    // 本次会话已被调用方放弃：释放全局占用，允许降级菜单和后续右键；
                    // 工作线程在真正显示前还会再次检查 cancelled，不会补弹原生菜单。
                    activeSession = null;
                }
            }
            NativeContextMenuResult degraded = new NativeContextMenuResult();
            degraded.Supported = true;
            degraded.MenuShown = false;
            degraded.Message = "外壳菜单构建超时（" + BuildTimeoutMilliseconds + "毫秒内未就绪），已退回本程序菜单";
            return degraded;
        }
        if (session.BuildError.Length > 0)
        {
            NativeContextMenuResult failed = new NativeContextMenuResult();
            failed.Supported = true;
            failed.MenuShown = false;
            failed.Message = "外壳菜单构建失败：" + session.BuildError;
            return failed;
        }
        return await session.Completion;
    }

    /// <summary>关闭当前原生菜单：向其所有者窗口投递 WM_CANCELMODE，使 TrackPopupMenuEx 返回。</summary>
    public static void CloseActive()
    {
        MenuSession? session;
        lock (SessionLock)
        {
            session = activeSession;
        }
        session?.RequestClose();
    }

    /// <summary>按 Windows 应用深浅色设置初始化原生菜单主题；不支持的版本保持系统默认。</summary>
    private static void InitializeMenuTheme()
    {
        if (menuThemeInitialized)
        {
            return;
        }

        try
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            int light = key?.GetValue("AppsUseLightTheme", 1) is int value ? value : 1;
            int mode = light > 0 ? 3 : 2; // 3=ForceLight，2=ForceDark；仅影响本进程的非客户区/菜单主题选择。
            IntPtr uxTheme = GetModuleHandle("uxtheme.dll");
            if (uxTheme == IntPtr.Zero)
            {
                uxTheme = LoadLibrary("uxtheme.dll");
            }
            if (uxTheme == IntPtr.Zero)
            {
                return;
            }
            if (setPreferredAppModePointer == IntPtr.Zero)
            {
                setPreferredAppModePointer = GetProcAddress(uxTheme, new IntPtr(135));
            }
            if (flushMenuThemesPointer == IntPtr.Zero)
            {
                flushMenuThemesPointer = GetProcAddress(uxTheme, new IntPtr(136));
            }
            if (setPreferredAppModePointer != IntPtr.Zero)
            {
                SetPreferredAppModeDelegate setMode =
                    Marshal.GetDelegateForFunctionPointer<SetPreferredAppModeDelegate>(setPreferredAppModePointer);
                setMode(mode);
            }
            if (flushMenuThemesPointer != IntPtr.Zero)
            {
                FlushMenuThemesDelegate flush =
                    Marshal.GetDelegateForFunctionPointer<FlushMenuThemesDelegate>(flushMenuThemesPointer);
                flush();
            }
            menuThemeInitialized = true;
        }
        catch (Exception)
        {
            // 未公开主题导出在不同 Windows 版本可能缺失或序号不同：失败时保持系统默认外观。
        }
    }

    /// <summary>把原生菜单构建超时写入应用日志；未注入时仅写跟踪。</summary>
    private static void ReportBuildTimeout(NativeContextMenuRequest request, string stage)
    {
        string message = "原生外壳菜单构建超时：上限=" + BuildTimeoutMilliseconds
            + "ms 最后阶段=" + stage + " 目标数=" + request.Paths.Count
            + " 空白处=" + request.IsBackground + "；本次不补弹原生菜单，调用方降级";
        Action<string>? reporter = WindowsSystemContextMenuService.TimeoutReporter;
        if (reporter != null)
        {
            try { reporter(message); } catch (Exception) { }
        }
        Trace.TraceWarning(message);
    }

    /// <summary>取本程序命令显示用的菜单标识：条目自带编号优先，否则按序号分配。</summary>
    private static uint OwnMenuId(NativeContextMenuCommand command, int index)
    {
        if (command.CommandId >= OwnCommandBase)
        {
            return (uint)command.CommandId;
        }
        return (uint)(OwnCommandBase + index);
    }

    /// <summary>注册所有者窗口类（只注册一次），供 CreateWindowEx 创建隐藏窗口。</summary>
    private static bool EnsureOwnerClassRegistered()
    {
        lock (SessionLock)
        {
            if (ownerClassRegistered)
            {
                return true;
            }
            ownerWindowProc = new WindowProcDelegate(OwnerWindowProc);
            WNDCLASSEX windowClass = new WNDCLASSEX();
            windowClass.cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>();
            windowClass.style = 0;
            windowClass.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ownerWindowProc);
            windowClass.cbClsExtra = 0;
            windowClass.cbWndExtra = 0;
            windowClass.hInstance = GetModuleHandle(null);
            windowClass.hIcon = IntPtr.Zero;
            windowClass.hCursor = IntPtr.Zero;
            windowClass.hbrBackground = IntPtr.Zero;
            windowClass.lpszMenuName = null;
            windowClass.lpszClassName = OwnerClassName;
            windowClass.hIconSm = IntPtr.Zero;
            ushort atom = RegisterClassEx(ref windowClass);
            if (atom == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                // 1410 表示类已注册，其他错误视为注册失败
                return false;
            }
            ownerClassRegistered = true;
            return true;
        }
    }

    /// <summary>一次弹窗会话：持有 COM 对象、菜单句柄与所有者窗口，负责构建、显示、唤起与清理。</summary>
    private sealed class MenuSession
    {
        private readonly NativeContextMenuRequest request;

        private readonly TaskCompletionSource<bool> builtSignal = new TaskCompletionSource<bool>();

        private readonly TaskCompletionSource<NativeContextMenuResult> completion =
            new TaskCompletionSource<NativeContextMenuResult>();

        /// <summary>构建阶段失败原因；为空表示构建成功。</summary>
        private volatile string buildError = string.Empty;

        private volatile bool cancelled;

        private volatile string buildStage = "初始化 COM";

        private IntPtr window;

        private IntPtr menu;

        private IContextMenu? contextMenu;

        private IContextMenu2? contextMenu2;

        private IContextMenu3? contextMenu3;

        private IShellFolder? parentFolderObject;

        private IShellView? shellViewObject;

        /// <summary>应用真实顶层窗口，作为 Shell 命令与扩展对话框的 owner。</summary>
        private IntPtr applicationOwnerWindow;

        private readonly List<IntPtr> allocatedPidls = new List<IntPtr>();

        /// <summary>应用增强子菜单句柄；销毁顶层菜单时由系统一并释放，这里只保留用于显式清理。</summary>
        private readonly List<IntPtr> ownedSubmenus = new List<IntPtr>();

        private readonly List<uint> ownMenuIds = new List<uint>();

        private readonly List<NativeContextMenuCommand> ownCommands = new List<NativeContextMenuCommand>();

        public Task<NativeContextMenuResult> Completion
        {
            get { return this.completion.Task; }
        }

        /// <summary>当前构建阶段，仅供超时日志定位卡在哪个 COM 调用。</summary>
        public string BuildStage
        {
            get { return this.buildStage; }
        }

        /// <summary>构建阶段是否已结束（成功或失败），用于在不阻塞界面线程的前提下等待。</summary>
        public Task BuiltTask
        {
            get { return this.builtSignal.Task; }
        }

        /// <summary>构建阶段失败原因；为空表示没有失败。</summary>
        public string BuildError
        {
            get { return this.buildError; }
        }

        public MenuSession(NativeContextMenuRequest request)
        {
            this.request = request;
        }

        /// <summary>请求取消：工作线程在显示菜单前检查该标记并退出。</summary>
        public void RequestCancel()
        {
            this.cancelled = true;
        }

        /// <summary>请求关闭已显示的菜单：向接收菜单消息的隐藏窗口投递取消模式消息。</summary>
        public void RequestClose()
        {
            // 构建阶段收到关闭/失焦请求时，BuildMenu 完成后的 cancelled 检查会阻止补弹。
            this.cancelled = true;
            IntPtr target = this.window;
            if (target != IntPtr.Zero)
            {
                PostMessage(target, WmCancelMode, IntPtr.Zero, IntPtr.Zero);
            }
        }

        /// <summary>工作线程主体：初始化 COM、构建菜单、显示菜单、唤起选择并清理。</summary>
        public void Run()
        {
            NativeContextMenuResult result = new NativeContextMenuResult();
            result.Supported = true;
            int comResult = OleInitialize(IntPtr.Zero);
            bool comInitialized = comResult >= 0;
            bool oleInitialized = comInitialized;
            if (!comInitialized)
            {
                // 极少数环境 OleInitialize 失败时仍尝试 STA，避免整个右键功能不可用；
                // 依赖 OLE 的扩展可能缺失，但至少普通文件菜单可显示。
                comResult = CoInitializeEx(IntPtr.Zero, 2);
                comInitialized = comResult >= 0;
            }
            try
            {
                try
                {
                    this.BuildMenu();
                }
                catch (Exception buildFailure)
                {
                    // 构建阶段失败：立刻唤醒等待方并带回原因，界面层据此退回自有菜单
                    this.buildError = buildFailure.Message;
                    this.builtSignal.TrySetResult(false);
                    result.MenuShown = false;
                    result.Message = "原生外壳菜单构建失败：" + buildFailure.Message;
                    this.completion.TrySetResult(result);
                    return;
                }
                this.builtSignal.TrySetResult(true);
                if (this.cancelled)
                {
                    result.Message = "界面已判定构建超时并降级，本次原生菜单未显示";
                    this.completion.TrySetResult(result);
                    return;
                }
                IntPtr owner = this.request.OwnerWindow != IntPtr.Zero
                    ? this.request.OwnerWindow : GetForegroundWindow();
                if (owner != IntPtr.Zero)
                {
                    SetForegroundWindow(owner);
                }
                uint chosen = TrackPopupMenuEx(this.menu, TrackPopupReturnCommand | TrackPopupRightButton,
                    this.request.ScreenX, this.request.ScreenY, this.window, IntPtr.Zero);
                result.MenuShown = true;
                if (owner != IntPtr.Zero)
                {
                    PostMessage(owner, WmNull, IntPtr.Zero, IntPtr.Zero);
                }
                if (chosen == 0)
                {
                    result.Message = "用户在原生菜单外取消，未执行任何命令";
                    this.completion.TrySetResult(result);
                    return;
                }
                int ownIndex = this.ownMenuIds.IndexOf(chosen);
                if (ownIndex >= 0)
                {
                    NativeContextMenuCommand command = this.ownCommands[ownIndex];
                    result.OwnCommandId = command.CommandId;
                    result.Message = "用户选择了本程序命令：" + command.DisplayName;
                    this.completion.TrySetResult(result);
                    return;
                }
                if (chosen < (uint)ShellCommandFirst || chosen > (uint)ShellCommandLast)
                {
                    result.Message = "原生菜单返回了未知命令编号：" + chosen;
                    this.completion.TrySetResult(result);
                    return;
                }
                int shellOffset = (int)chosen - ShellCommandFirst;
                bool invoked = this.InvokeShellCommand(shellOffset);
                result.ShellCommandInvoked = invoked;
                result.Message = invoked
                    ? "已把选择交给系统外壳命令（含第三方扩展），命令编号=" + chosen
                    : "系统外壳命令唤起失败，命令编号=" + chosen;
                this.completion.TrySetResult(result);
            }
            catch (Exception error)
            {
                result.MenuShown = false;
                result.Message = "原生外壳菜单构建或显示失败：" + error.Message;
                this.completion.TrySetResult(result);
            }
            finally
            {
                lock (SessionLock)
                {
                    if (activeSession == this)
                    {
                        activeSession = null;
                    }
                }
                this.Cleanup();
                if (comInitialized)
                {
                    if (oleInitialized)
                    {
                        OleUninitialize();
                    }
                    else
                    {
                        CoUninitialize();
                    }
                }
            }
        }

        /// <summary>构建菜单：创建所有者窗口、取 IContextMenu、放入本程序命令并插入外壳菜单。</summary>
        private void BuildMenu()
        {
            InitializeMenuTheme();
            this.buildStage = "注册菜单所有者窗口";
            if (!EnsureOwnerClassRegistered())
            {
                throw new InvalidOperationException("注册原生菜单所有者窗口类失败");
            }
            this.applicationOwnerWindow = this.request.OwnerWindow != IntPtr.Zero
                ? this.request.OwnerWindow : GetForegroundWindow();
            IntPtr instance = GetModuleHandle(null);
            this.window = CreateWindowEx(0, OwnerClassName, OwnerClassName, 0, 0, 0, 0, 0,
                this.applicationOwnerWindow, IntPtr.Zero, instance, IntPtr.Zero);
            if (this.window == IntPtr.Zero)
            {
                throw new InvalidOperationException("创建原生菜单所有者窗口失败，错误码=" + Marshal.GetLastWin32Error());
            }
            Guid shellFolderIid = typeof(IShellFolder).GUID;
            this.buildStage = this.request.IsBackground ? "获取空白处外壳 IContextMenu" : "获取条目外壳 IContextMenu";
            if (this.request.IsBackground)
            {
                this.CreateBackgroundContextMenu(this.window, shellFolderIid);
            }
            else
            {
                this.CreateItemsContextMenu(this.window, shellFolderIid);
            }
            if (this.contextMenu == null)
            {
                throw new InvalidOperationException("系统外壳没有返回右键菜单接口");
            }
            this.menu = CreatePopupMenu();
            if (this.menu == IntPtr.Zero)
            {
                throw new InvalidOperationException("创建弹出菜单失败，错误码=" + Marshal.GetLastWin32Error());
            }
            uint flags = WindowsShellMenuQueryFlags.Resolve(this.request.IsBackground,
                this.request.CanRename, this.request.ExtendedVerbs);
            // 必须从位置 0 构建 Shell 菜单：应用项只能在全部 Shell 项之后追加，
            // 否则 Shell 返回的命令 offset 与实际菜单项位置不一致，可能唤起错误动词。
            this.buildStage = "QueryContextMenu 构建系统菜单项";
            int queryResult = this.contextMenu.QueryContextMenu(this.menu, 0,
                (uint)ShellCommandFirst, (uint)ShellCommandLast, flags);
            if (queryResult < 0)
            {
                throw new InvalidOperationException("系统外壳构建右键菜单失败，错误码=" + queryResult);
            }
            this.SortShellMenuByGroups();
            this.AppendOwnCommands();
        }

        /// <summary>条目菜单：同一目录下的全部选中项一起取 IContextMenu，批量扩展命令据此处理完整选择。</summary>
        private void CreateItemsContextMenu(IntPtr ownerWindow, Guid shellFolderIid)
        {
            List<string> orderedPaths = new List<string>();
            string? commonDirectory = null;
            foreach (string candidate in this.request.Paths)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }
                string directory;
                try
                {
                    directory = Path.GetDirectoryName(candidate) ?? string.Empty;
                }
                catch (Exception)
                {
                    continue;
                }
                if (commonDirectory == null)
                {
                    commonDirectory = directory;
                }
                if (string.Equals(commonDirectory, directory, StringComparison.OrdinalIgnoreCase))
                {
                    orderedPaths.Add(candidate);
                }
            }
            if (orderedPaths.Count == 0)
            {
                throw new InvalidOperationException("没有可解析的右键目标路径");
            }
            List<IntPtr> childPidls = new List<IntPtr>();
            IntPtr parentPointer = IntPtr.Zero;
            for (int index = 0; index < orderedPaths.Count; index++)
            {
                IntPtr pidl = IntPtr.Zero;
                if (SHParseDisplayName(orderedPaths[index], IntPtr.Zero, out pidl, 0, out uint _) != 0 || pidl == IntPtr.Zero)
                {
                    continue;
                }
                this.allocatedPidls.Add(pidl);
                IntPtr itemParent = IntPtr.Zero;
                IntPtr childPidl = IntPtr.Zero;
                int bindResult = SHBindToParent(pidl, ref shellFolderIid, out itemParent, out childPidl);
                if (bindResult != 0 || itemParent == IntPtr.Zero || childPidl == IntPtr.Zero)
                {
                    continue;
                }
                if (parentPointer == IntPtr.Zero)
                {
                    parentPointer = itemParent;
                }
                else
                {
                    Marshal.Release(itemParent);
                }
                childPidls.Add(childPidl);
            }
            if (childPidls.Count == 0 || parentPointer == IntPtr.Zero)
            {
                throw new InvalidOperationException("右键目标路径全部解析失败");
            }
            this.parentFolderObject = GetInterface<IShellFolder>(parentPointer);
            if (this.parentFolderObject == null)
            {
                throw new InvalidOperationException("取父目录外壳接口失败");
            }
            Guid contextMenuIid = typeof(IContextMenu).GUID;
            IntPtr pidlArray = Marshal.AllocHGlobal(IntPtr.Size * childPidls.Count);
            try
            {
                for (int index = 0; index < childPidls.Count; index++)
                {
                    Marshal.WriteIntPtr(pidlArray, index * IntPtr.Size, childPidls[index]);
                }
                int objectResult = this.parentFolderObject.GetUIObjectOf(ownerWindow, (uint)childPidls.Count,
                    pidlArray, ref contextMenuIid, 0, out IntPtr contextPointer);
                if (objectResult != 0 || contextPointer == IntPtr.Zero)
                {
                    throw new InvalidOperationException("取条目右键菜单接口失败，错误码=" + objectResult);
                }
                this.AttachContextMenu(contextPointer);
            }
            finally
            {
                Marshal.FreeHGlobal(pidlArray);
            }
        }

        /// <summary>空白处菜单：取目录的 IShellFolder，再用 CreateViewObject 取文件夹背景右键菜单。</summary>
        private void CreateBackgroundContextMenu(IntPtr ownerWindow, Guid shellFolderIid)
        {
            string directory = this.request.Paths.Count > 0 ? this.request.Paths[0] : string.Empty;
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                throw new InvalidOperationException("空白处菜单的目标目录不存在：" + directory);
            }
            IntPtr directoryPidl = IntPtr.Zero;
            if (SHParseDisplayName(directory, IntPtr.Zero, out directoryPidl, 0, out uint _) != 0 || directoryPidl == IntPtr.Zero)
            {
                throw new InvalidOperationException("解析目录标识失败：" + directory);
            }
            this.allocatedPidls.Add(directoryPidl);
            IntPtr parentPointer = IntPtr.Zero;
            IntPtr childPidl = IntPtr.Zero;
            int bindResult = SHBindToParent(directoryPidl, ref shellFolderIid, out parentPointer, out childPidl);
            if (bindResult != 0 || parentPointer == IntPtr.Zero || childPidl == IntPtr.Zero)
            {
                throw new InvalidOperationException("取目录父外壳接口失败，错误码=" + bindResult);
            }
            this.parentFolderObject = GetInterface<IShellFolder>(parentPointer);
            if (this.parentFolderObject == null)
            {
                throw new InvalidOperationException("父外壳接口为空");
            }
            IntPtr folderPointer = IntPtr.Zero;
            this.parentFolderObject.BindToObject(childPidl, IntPtr.Zero, ref shellFolderIid, out folderPointer);
            if (folderPointer == IntPtr.Zero)
            {
                throw new InvalidOperationException("取目录外壳接口失败");
            }
            IShellFolder? folder = GetInterface<IShellFolder>(folderPointer);
            if (folder == null)
            {
                throw new InvalidOperationException("目录外壳接口为空");
            }
            Guid contextMenuIid = typeof(IContextMenu).GUID;
            IntPtr contextPointer = IntPtr.Zero;
            this.buildStage = "CreateViewObject 构建空白处菜单";
            // 与已通过多选/空白处验证的枚举读取器保持一致：未创建并 UIActivate 的 IShellView
            // 不应作为首选，否则某些 Shell 视图会在 GetItemObject 内等待视图消息循环。
            folder.CreateViewObject(ownerWindow, ref contextMenuIid, out contextPointer);
            if (contextPointer == IntPtr.Zero)
            {
                this.buildStage = "IShellView.GetItemObject 降级构建空白处菜单";
                Guid shellViewIid = typeof(IShellView).GUID;
                IntPtr viewPointer = IntPtr.Zero;
                folder.CreateViewObject(ownerWindow, ref shellViewIid, out viewPointer);
                if (viewPointer != IntPtr.Zero)
                {
                    this.shellViewObject = GetInterface<IShellView>(viewPointer);
                    Marshal.Release(viewPointer);
                    if (this.shellViewObject != null)
                    {
                        int itemResult = this.shellViewObject.GetItemObject(ShellViewBackground,
                            ref contextMenuIid, out contextPointer);
                        if (itemResult != 0)
                        {
                            contextPointer = IntPtr.Zero;
                        }
                    }
                }
            }
            ReleaseComObject(folder);
            if (contextPointer == IntPtr.Zero)
            {
                throw new InvalidOperationException("取目录背景右键菜单接口失败");
            }
            this.AttachContextMenu(contextPointer);
        }

        /// <summary>把接口指针绑定成 IContextMenu，并尝试取得 IContextMenu2 / IContextMenu3 用于消息转发。</summary>
        private void AttachContextMenu(IntPtr contextPointer)
        {
            this.contextMenu = GetInterface<IContextMenu>(contextPointer);
            if (this.contextMenu == null)
            {
                throw new InvalidOperationException("系统外壳返回的对象不支持 IContextMenu");
            }
            this.contextMenu2 = QueryInterface<IContextMenu2>(contextPointer);
            this.contextMenu3 = QueryInterface<IContextMenu3>(contextPointer);
            Marshal.Release(contextPointer);
        }

        /// <summary>
        /// 按自然含义分组重排系统菜单项：打开类 → Git/SVN/Tortoise → 工具类 → 新建 → 权限/属性/管理 → 其它。
        /// 重建时逐项保留外壳分配的 wID、类型标志、状态、子菜单句柄与扩展数据，
        /// 因此 InvokeCommand 的 offset 与 WM_INITMENUPOPUP 消息转发仍对应原扩展项。
        /// 分组之间只保留一条分隔线；同组内部保持外壳原始相对顺序。
        /// </summary>
        private void SortShellMenuByGroups()
        {
            int count = GetMenuItemCount(this.menu);
            if (count <= 1)
            {
                return;
            }
            List<NativeMenuItemSnapshot> items = new List<NativeMenuItemSnapshot>();
            // 必须用原始指针缓冲读取菜单文字：分隔线 / 所有者绘制项在 MiiMString 下不会写入文本，
            // 若使用 StringBuilder 封送，Windows 置 cch=0 时 CLR 会抛出 ArgumentException 导致原生菜单构建失败
            IntPtr textBuffer = Marshal.AllocHGlobal(2048);
            try
            {
                for (uint position = 0; position < (uint)count; position++)
                {
                    Marshal.WriteInt16(textBuffer, 0, 0);
                    MENUITEMINFOW info = new MENUITEMINFOW();
                    info.cbSize = (uint)Marshal.SizeOf<MENUITEMINFOW>();
                    info.fMask = MiiMFull;
                    info.dwTypeData = textBuffer;
                    info.cch = 512;
                    if (!GetMenuItemInfoW(this.menu, position, true, ref info))
                    {
                        // 任一项读取失败即放弃重排，原样显示外壳菜单，避免破坏命令映射
                        return;
                    }
                    NativeMenuItemSnapshot snapshot = new NativeMenuItemSnapshot();
                    snapshot.Info = info;
                    snapshot.IsSeparator = (info.fType & MenuSeparator) != 0;
                    bool isTextItem = (info.fType & (MenuSeparator | 0x00000100 | 0x00000004)) == 0;
                    snapshot.Text = isTextItem ? (Marshal.PtrToStringUni(textBuffer) ?? string.Empty) : string.Empty;
                    snapshot.Group = snapshot.IsSeparator ? -1 : NativeMenuGrouping.GetGroupOrder(snapshot.Text);
                    items.Add(snapshot);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(textBuffer);
            }

            // 稳定排序：同组保持外壳原有相对顺序，分隔线不参与排序
            List<NativeMenuItemSnapshot> ordered = new List<NativeMenuItemSnapshot>();
            for (int group = 0; group <= 5; group++)
            {
                for (int index = 0; index < items.Count; index++)
                {
                    if (!items[index].IsSeparator && items[index].Group == group)
                    {
                        ordered.Add(items[index]);
                    }
                }
            }
            if (ordered.Count == 0)
            {
                return;
            }

            for (int position = count - 1; position >= 0; position--)
            {
                DeleteMenu(this.menu, (uint)position, MenuByPosition);
            }
            int written = 0;
            int previousGroup = -1;
            foreach (NativeMenuItemSnapshot item in ordered)
            {
                if (previousGroup >= 0 && item.Group != previousGroup)
                {
                    AppendMenuW(this.menu, MenuSeparator, UIntPtr.Zero, null);
                }
                MENUITEMINFOW info = item.Info;
                uint appendFlags = info.fType & ~MenuSeparator;
                bool isOwnerDraw = (appendFlags & 0x00000100) != 0;
                string? display = isOwnerDraw ? null :
                    (string.IsNullOrEmpty(item.Text) ? null : item.Text);
                bool appended;
                if ((appendFlags & MenuPopup) != 0 && info.hSubMenu != IntPtr.Zero)
                {
                    // 子菜单必须用 hSubMenu 作为菜单句柄追加，否则动态子菜单的句柄会丢失
                    appended = AppendMenuW(this.menu, appendFlags, (UIntPtr)info.hSubMenu.ToInt64(), display);
                }
                else if (isOwnerDraw || (appendFlags & 0x00000004) != 0)
                {
                    // 所有者绘制 / 位图项的 lpNewItem 是 itemData 数值而非字符串
                    appended = AppendMenuW(this.menu, appendFlags, (UIntPtr)info.dwItemData.ToInt64(), null);
                }
                else
                {
                    appended = AppendMenuW(this.menu, appendFlags, new UIntPtr(info.wID), display);
                }
                if (!appended)
                {
                    // 追加失败时至少保留可见文字与命令编号，避免后续项的索引整体错位
                    AppendMenuW(this.menu, MenuString, new UIntPtr(info.wID), item.Text);
                }
                // 不再回写 MiiMString：文字已由 AppendMenuW 写入，回写指针缓冲可能破坏菜单项
                info.fMask = MiiMFull & ~MiiMString;
                info.dwTypeData = IntPtr.Zero;
                info.cch = 0;
                SetMenuItemInfoW(this.menu, (uint)written, true, ref info);
                written++;
                previousGroup = item.Group;
            }
            string diagnostic = "右键菜单按分组自然排序：项目数=" + ordered.Count
                + " 分组=打开类→Git/SVN/Tortoise→工具→新建→权限/属性→其它"
                + " 结果=已保留各命令编号与子菜单句柄";
            Action<string>? reporter = WindowsSystemContextMenuService.MenuDiagnosticsReporter;
            if (reporter != null)
            {
                try { reporter(diagnostic); } catch (Exception) { }
            }
            Trace.TraceInformation(diagnostic);
        }

        /// <summary>
        /// 在全部 Shell 项之后追加分隔线与 TabTaskExplorer 增强子菜单。
        /// 应用命令使用独立的顺序编号，选择后再映射回上层固定命令号，避免与 Shell offset 冲突。
        /// </summary>
        private void AppendOwnCommands()
        {
            if (this.request.Commands.Count == 0)
            {
                return;
            }
            int shellItemCount = GetMenuItemCount(this.menu);
            while (shellItemCount > 0)
            {
                uint state = GetMenuState(this.menu, (uint)(shellItemCount - 1), MenuByPosition);
                if ((state & MenuSeparator) == 0)
                {
                    break;
                }
                DeleteMenu(this.menu, (uint)(shellItemCount - 1), MenuByPosition);
                shellItemCount--;
            }
            IntPtr ownMenu = CreatePopupMenu();
            if (ownMenu == IntPtr.Zero)
            {
                return;
            }
            this.ownedSubmenus.Add(ownMenu);
            bool hasCommand = false;
            foreach (NativeContextMenuCommand command in this.request.Commands)
            {
                if (command.IsSeparator)
                {
                    if (hasCommand)
                    {
                        AppendMenuW(ownMenu, MenuSeparator, UIntPtr.Zero, null);
                    }
                    continue;
                }
                uint menuId = (uint)(OwnCommandBase + this.ownCommands.Count);
                uint flags = MenuString;
                if (!command.IsEnabled)
                {
                    flags |= MenuGrayed | MenuDisabled;
                }
                AppendMenuW(ownMenu, flags, menuId, command.DisplayName);
                this.ownMenuIds.Add(menuId);
                this.ownCommands.Add(command);
                hasCommand = true;
                if (command.IsDefault)
                {
                    SetMenuDefaultItem(ownMenu, menuId, 0);
                }
            }
            if (!hasCommand)
            {
                return;
            }
            if (shellItemCount > 0)
            {
                AppendMenuW(this.menu, MenuSeparator, UIntPtr.Zero, null);
            }
            AppendMenuW(this.menu, MenuPopup | MenuString, (UIntPtr)ownMenu, "TabTaskExplorer");
        }

        /// <summary>按命令偏移唤起外壳命令（静态动词或第三方扩展）。</summary>
        private bool InvokeShellCommand(int shellOffset)
        {
            if (this.contextMenu == null)
            {
                return false;
            }
            CMINVOKECOMMANDINFOEX info = new CMINVOKECOMMANDINFOEX();
            info.cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>();
            info.fMask = InvokeMaskPtInvoke;
            info.hwnd = this.applicationOwnerWindow != IntPtr.Zero
                ? this.applicationOwnerWindow : GetForegroundWindow();
            info.nShow = 1;
            GetCursorPos(out POINT point);
            info.ptInvokeX = point.X;
            info.ptInvokeY = point.Y;
            info.lpVerb = new IntPtr(shellOffset);
            try
            {
                return this.contextMenu.InvokeCommand(ref info) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>释放菜单、窗口与 COM 对象；单项失败不影响其余释放。</summary>
        private void Cleanup()
        {
            if (this.menu != IntPtr.Zero)
            {
                DestroyMenu(this.menu);
                this.menu = IntPtr.Zero;
            }
            if (this.window != IntPtr.Zero)
            {
                DestroyWindow(this.window);
                this.window = IntPtr.Zero;
            }
            ReleaseComObject(this.contextMenu3);
            ReleaseComObject(this.contextMenu2);
            ReleaseComObject(this.contextMenu);
            ReleaseComObject(this.shellViewObject);
            ReleaseComObject(this.parentFolderObject);
            this.contextMenu3 = null;
            this.contextMenu2 = null;
            this.contextMenu = null;
            this.shellViewObject = null;
            this.parentFolderObject = null;
            foreach (IntPtr pidl in this.allocatedPidls)
            {
                if (pidl != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pidl);
                }
            }
            this.allocatedPidls.Clear();
        }

        /// <summary>转发菜单消息给 IContextMenu3 / IContextMenu2，让动态动词、图标与所有者绘制项正常工作。</summary>
        public IntPtr HandleMenuMessage(uint message, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (this.contextMenu3 != null)
                {
                    int result3 = this.contextMenu3.HandleMenuMsg2(message, wParam, lParam, out IntPtr menuResult);
                    if (result3 >= 0)
                    {
                        return menuResult;
                    }
                }
                if (this.contextMenu2 != null)
                {
                    this.contextMenu2.HandleMenuMsg(message, wParam, lParam);
                }
            }
            catch (Exception)
            {
                // 扩展抛异常时忽略，交给系统默认处理，保证菜单仍可显示
            }
            return IntPtr.Zero;
        }
    }

    /// <summary>原生菜单所有者窗口的窗口过程：只把菜单相关消息转给当前会话。</summary>
    private static IntPtr OwnerWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmInitMenuPopup || message == WmDrawItem || message == WmMeasureItem || message == WmMenuChar)
        {
            MenuSession? session;
            lock (SessionLock)
            {
                session = activeSession;
            }
            if (session != null)
            {
                return session.HandleMenuMessage(message, wParam, lParam);
            }
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    /// <summary>把 COM 接口指针转换成指定接口，失败返回空。</summary>
    private static T? GetInterface<T>(IntPtr pointer) where T : class
    {
        if (pointer == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return Marshal.GetObjectForIUnknown(pointer) as T;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>从原始接口指针查询另一个接口，失败返回空。</summary>
    private static T? QueryInterface<T>(IntPtr pointer) where T : class
    {
        if (pointer == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            Guid iid = typeof(T).GUID;
            IntPtr queried = IntPtr.Zero;
            int result = Marshal.QueryInterface(pointer, ref iid, out queried);
            if (result != 0 || queried == IntPtr.Zero)
            {
                return null;
            }
            T? instance = Marshal.GetObjectForIUnknown(queried) as T;
            Marshal.Release(queried);
            return instance;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>释放 COM 对象，失败时忽略。</summary>
    private static void ReleaseComObject(object? instance)
    {
        if (instance == null || !Marshal.IsComObject(instance))
        {
            return;
        }
        try
        {
            Marshal.FinalReleaseComObject(instance);
        }
        catch (Exception)
        {
            // 已释放或对象不支持释放时忽略
        }
    }

    /// <summary>重排前快照的单条原生菜单项：保留外壳命令编号、类型、状态、子菜单与扩展数据。</summary>
    private struct NativeMenuItemSnapshot
    {
        public MENUITEMINFOW Info;
        public bool IsSeparator;
        public string Text;
        public int Group;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MENUITEMINFOW
    {
        public uint cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public IntPtr hSubMenu;
        public IntPtr hbmpChecked;
        public IntPtr hbmpUnchecked;
        public IntPtr dwItemData;
        public IntPtr dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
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

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public int fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
        public IntPtr lpTitle;
        public IntPtr lpVerbW;
        public IntPtr lpParametersW;
        public IntPtr lpDirectoryW;
        public IntPtr lpTitleW;
        public int ptInvokeX;
        public int ptInvokeY;
    }

    /// <summary>窗口过程委托。</summary>
    private delegate IntPtr WindowProcDelegate(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    /// <summary>外壳文件夹接口：只使用 BindToObject、CreateViewObject 与 GetUIObjectOf。</summary>
    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName();

        void EnumObjects();

        void BindToObject(IntPtr pidl, IntPtr bindContext, ref Guid riid, out IntPtr result);

        void BindToStorage();

        void CompareIDs();

        [PreserveSig]
        int CreateViewObject(IntPtr ownerWindow, ref Guid riid, out IntPtr result);

        void GetAttributesOf();

        [PreserveSig]
        int GetUIObjectOf(IntPtr ownerWindow, uint itemCount,
            IntPtr pidlArray, ref Guid riid, uint reserved, out IntPtr result);
    }

    /// <summary>Shell 视图：只使用 GetItemObject 取背景菜单，前面的方法仅占据 COM vtable 槽位。</summary>
    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void TranslateAccelerator();
        void EnableModeless();
        void UIActivate();
        void Refresh();
        void CreateViewWindow();
        void DestroyViewWindow();
        void GetCurrentInfo();
        void AddPropertySheetPages();
        void SaveViewState();
        void SelectItem();

        [PreserveSig]
        int GetItemObject(uint item, ref Guid riid, out IntPtr result);
    }

    /// <summary>系统外壳右键菜单接口。</summary>
    [ComImport]
    [Guid("000214E4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig]
        int QueryContextMenu(IntPtr menuHandle, uint indexMenu, uint commandFirst, uint commandLast, uint flags);

        [PreserveSig]
        int InvokeCommand(ref CMINVOKECOMMANDINFOEX invokeInfo);

        [PreserveSig]
        int GetCommandString(IntPtr commandId, uint type, IntPtr reserved, IntPtr name, uint nameLength);
    }

    /// <summary>带菜单消息转发的右键菜单接口（IContextMenu2）。</summary>
    [ComImport]
    [Guid("000214F4-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig]
        int QueryContextMenu(IntPtr menuHandle, uint indexMenu, uint commandFirst, uint commandLast, uint flags);

        [PreserveSig]
        int InvokeCommand(ref CMINVOKECOMMANDINFOEX invokeInfo);

        [PreserveSig]
        int GetCommandString(IntPtr commandId, uint type, IntPtr reserved, IntPtr name, uint nameLength);

        [PreserveSig]
        int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
    }

    /// <summary>带结果返回的菜单消息转发接口（IContextMenu3）。</summary>
    [ComImport]
    [Guid("BCE01918-3B1B-11D2-B8D8-00C04FB92419")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig]
        int QueryContextMenu(IntPtr menuHandle, uint indexMenu, uint commandFirst, uint commandLast, uint flags);

        [PreserveSig]
        int InvokeCommand(ref CMINVOKECOMMANDINFOEX invokeInfo);

        [PreserveSig]
        int GetCommandString(IntPtr commandId, uint type, IntPtr reserved, IntPtr name, uint nameLength);

        [PreserveSig]
        int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);

        [PreserveSig]
        int HandleMenuMsg2(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, IntPtr procedureName);

    /// <summary>uxtheme 未公开导出 135：设置进程首选应用主题模式。</summary>
    private delegate int SetPreferredAppModeDelegate(int mode);

    /// <summary>uxtheme 未公开导出 136：刷新菜单主题。</summary>
    private delegate void FlushMenuThemesDelegate();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menuHandle, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menuHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    private static extern bool AppendMenuW(IntPtr menuHandle, uint flags, UIntPtr itemId, string? text);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr menuHandle, uint itemId, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr menuHandle);

    [DllImport("user32.dll")]
    private static extern uint GetMenuState(IntPtr menuHandle, uint itemId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DeleteMenu(IntPtr menuHandle, uint position, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMenuItemInfoW")]
    private static extern bool GetMenuItemInfoW(IntPtr menuHandle, uint item, bool byPosition, ref MENUITEMINFOW info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetMenuItemInfoW")]
    private static extern bool SetMenuItemInfoW(IntPtr menuHandle, uint item, bool byPosition, ref MENUITEMINFOW info);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr reserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr menuHandle, uint flags, int x, int y, IntPtr owner, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int apartmentType);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl,
        uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr shellFolder, out IntPtr childPidl);
}
