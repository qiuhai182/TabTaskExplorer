using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>Windows 系统快速访问中的一个固定文件夹。</summary>
public sealed class WindowsQuickAccessEntry
{
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

/// <summary>Windows 系统快速访问读取结果（含来源与失败原因，便于日志说明）。</summary>
public sealed class WindowsQuickAccessResult
{
    public List<WindowsQuickAccessEntry> Entries { get; } = new List<WindowsQuickAccessEntry>();

    /// <summary>实际读取来源；仅当读取失败或为空时为空字符串。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>失败或回退原因（中文）。</summary>
    public string Reason { get; set; } = string.Empty;

    public bool Success
    {
        get { return this.Entries.Count > 0; }
    }
}

/// <summary>
/// 读取 Windows 真实「快速访问」中用户固定的文件夹列表，并监听系统固定项变化。
/// 主数据源为资源管理器专属跳转列表
/// （%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms）
/// 的 DestList 固定项：其中固定项与最近项使用不同标记，且 DestList 头部第 8 字节给出固定项总数。
/// 解析失败时回退到快速访问 Shell 命名空间（shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}）的文件夹项。
/// </summary>
public sealed class WindowsQuickAccessService : IDisposable
{
    private const string ExplorerJumpListFileName = "f01b4d95cf55d32a.automaticDestinations-ms";

    private const string QuickAccessNamespace = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";

    private const uint ShgfiDisplayname = 0x00000200;

    private const uint CoinitApartmentthreaded = 0x00000002;

    private FileSystemWatcher? automaticWatcher;

    private FileSystemWatcher? customWatcher;

    private Timer? debounceTimer;

    private int disposed;

    /// <summary>系统快速访问固定项发生变化时触发（已做 600ms 防抖，运行在线程池线程）。</summary>
    public event EventHandler? Changed;

    /// <summary>读取系统快速访问固定文件夹；不抛异常，失败原因写入结果。</summary>
    public WindowsQuickAccessResult ReadPinnedFolders()
    {
        WindowsQuickAccessResult result = new WindowsQuickAccessResult();
        string reason = string.Empty;
        try
        {
            this.ReadFromExplorerJumpList(result, ref reason);
            if (result.Success)
            {
                return result;
            }
        }
        catch (Exception error)
        {
            reason = "资源管理器跳转列表解析失败：" + error.Message;
        }
        try
        {
            this.ReadFromQuickAccessNamespace(result, ref reason);
        }
        catch (Exception error)
        {
            reason = (reason.Length > 0 ? reason + "；" : string.Empty)
                + "快速访问 Shell 命名空间读取失败：" + error.Message;
        }
        result.Reason = reason;
        return result;
    }

    /// <summary>开始监听系统快速访问跳转列表文件变化；重复调用安全。</summary>
    public void StartWatching()
    {
        if (this.automaticWatcher != null)
        {
            return;
        }
        string recent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Recent");
        string automaticDir = Path.Combine(recent, "AutomaticDestinations");
        string customDir = Path.Combine(recent, "CustomDestinations");
        try
        {
            if (Directory.Exists(automaticDir))
            {
                this.automaticWatcher = new FileSystemWatcher(automaticDir, ExplorerJumpListFileName);
                this.automaticWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                this.automaticWatcher.Changed += this.OnWatcherChanged;
                this.automaticWatcher.Created += this.OnWatcherChanged;
                this.automaticWatcher.Deleted += this.OnWatcherChanged;
                this.automaticWatcher.Renamed += this.OnWatcherRenamed;
                this.automaticWatcher.EnableRaisingEvents = true;
            }
            if (Directory.Exists(customDir))
            {
                this.customWatcher = new FileSystemWatcher(customDir, "*.customDestinations-ms");
                this.customWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                this.customWatcher.Changed += this.OnWatcherChanged;
                this.customWatcher.Created += this.OnWatcherChanged;
                this.customWatcher.Deleted += this.OnWatcherChanged;
                this.customWatcher.Renamed += this.OnWatcherRenamed;
                this.customWatcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception error)
        {
            this.WatchError = "监听系统快速访问变化失败：" + error.Message;
        }
    }

    /// <summary>监听启动时的错误说明（由应用层写入日志）。</summary>
    public string WatchError { get; private set; } = string.Empty;

    private void OnWatcherChanged(object sender, FileSystemEventArgs e)
    {
        this.ScheduleChanged();
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        this.ScheduleChanged();
    }

    private void ScheduleChanged()
    {
        Timer? timer = this.debounceTimer;
        if (timer != null)
        {
            timer.Change(600, Timeout.Infinite);
            return;
        }
        this.debounceTimer = new Timer(delegate
        {
            EventHandler? handler = this.Changed;
            if (handler != null && Volatile.Read(ref this.disposed) == 0)
            {
                handler(this, EventArgs.Empty);
            }
        }, null, 600, Timeout.Infinite);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }
        if (this.automaticWatcher != null)
        {
            this.automaticWatcher.Dispose();
            this.automaticWatcher = null;
        }
        if (this.customWatcher != null)
        {
            this.customWatcher.Dispose();
            this.customWatcher = null;
        }
        if (this.debounceTimer != null)
        {
            this.debounceTimer.Dispose();
            this.debounceTimer = null;
        }
    }

    private void ReadFromExplorerJumpList(WindowsQuickAccessResult result, ref string reason)
    {
        string recent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Recent");
        string jumpListPath = Path.Combine(recent, "AutomaticDestinations", ExplorerJumpListFileName);
        if (!File.Exists(jumpListPath))
        {
            reason = "未找到资源管理器跳转列表文件 " + jumpListPath;
            return;
        }
        byte[] bytes;
        using (FileStream stream = new FileStream(jumpListPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            bytes = new byte[stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0)
                {
                    break;
                }
                offset += read;
            }
            if (offset != bytes.Length)
            {
                reason = "跳转列表文件读取不完整";
                return;
            }
        }
        byte[]? destList = ReadCompoundStream(bytes, "DestList");
        if (destList == null || destList.Length < 128)
        {
            reason = "跳转列表缺少 DestList 流或流长度不足";
            return;
        }
        uint version = ReadUInt32(destList, 0);
        int pinnedCount = checked((int)ReadUInt32(destList, 8));
        if (version > 8 || pinnedCount < 0 || pinnedCount > 500)
        {
            reason = "DestList 头部格式不受支持（版本=" + version + " 固定数=" + pinnedCount + "）";
            return;
        }
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int start = 128;
        for (int i = start; i + 26 <= destList.Length && result.Entries.Count < pinnedCount; i++)
        {
            uint marker = ReadUInt32(destList, i);
            // 固定项标记不是 0xFFFFFFFF（最近项固定为该值），且数值很小
            if (marker == uint.MaxValue || marker > 100)
            {
                continue;
            }
            if (ReadUInt32(destList, i + 12) != 0 || ReadUInt32(destList, i + 16) != 0)
            {
                continue;
            }
            int charCount = ReadUInt16(destList, i + 20);
            if (charCount < 2 || charCount > 260 || i + 22 + charCount * 2 > destList.Length)
            {
                continue;
            }
            string raw = Encoding.Unicode.GetString(destList, i + 22, charCount * 2);
            if (raw.IndexOf('\0') >= 0)
            {
                continue;
            }
            string? path = ResolveKnownFolderPath(raw);
            if (string.IsNullOrEmpty(path))
            {
                path = raw;
            }
            if (!IsFolderLikePath(path) || !seen.Add(path))
            {
                continue;
            }
            result.Entries.Add(new WindowsQuickAccessEntry
            {
                Path = path,
                Name = GetDisplayName(path),
            });
            i += 22 + charCount * 2 - 1;
        }
        if (result.Entries.Count > 0)
        {
            result.Source = "资源管理器快速访问跳转列表（DestList 固定项 " + result.Entries.Count + "/" + pinnedCount + "）";
            if (result.Entries.Count < pinnedCount)
            {
                reason = "DestList 声明固定项 " + pinnedCount + " 个，成功解析 " + result.Entries.Count + " 个";
            }
        }
        else
        {
            reason = "DestList 未解析出固定项（声明 " + pinnedCount + " 个）";
        }
    }

    private static bool IsFolderLikePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        return path.IndexOf('\\') >= 0 || path.IndexOf('/') >= 0 || path.IndexOf(':') >= 0;
    }

    private static string? ResolveKnownFolderPath(string raw)
    {
        const string prefix = "knownfolder:";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }
        string guidText = raw.Substring(prefix.Length).Trim('{', '}');
        Guid guid;
        if (!Guid.TryParse(guidText, out guid))
        {
            return null;
        }
        IntPtr pathPointer;
        int hr = SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out pathPointer);
        if (hr != 0 || pathPointer == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(pathPointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPointer);
        }
    }

    private static string GetDisplayName(string path)
    {
        SHFileInfoW info = new SHFileInfoW();
        IntPtr result = SHGetFileInfoW(path, 0, out info, Marshal.SizeOf<SHFileInfoW>(), ShgfiDisplayname);
        if (result != IntPtr.Zero && !string.IsNullOrEmpty(info.DisplayName))
        {
            return info.DisplayName;
        }
        string trimmed = path.TrimEnd('\\', '/');
        int slash = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        return slash >= 0 ? trimmed.Substring(slash + 1) : trimmed;
    }

    /// <summary>回退：通过快速访问 Shell 命名空间枚举文件夹项（排除最近文件）。</summary>
    private void ReadFromQuickAccessNamespace(WindowsQuickAccessResult result, ref string reason)
    {
        Exception? error = null;
        Thread thread = new Thread(new ThreadStart(delegate
        {
            try
            {
                CoInitializeEx(IntPtr.Zero, CoinitApartmentthreaded);
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    return;
                }
                object shell = Activator.CreateInstance(shellType)!;
                try
                {
                    object? folder = shellType.InvokeMember("Namespace",
                        System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { QuickAccessNamespace });
                    if (folder == null)
                    {
                        return;
                    }
                    Type folderType = folder.GetType();
                    object? items = folderType.InvokeMember("Items",
                        System.Reflection.BindingFlags.GetProperty, null, folder, null);
                    if (items == null)
                    {
                        return;
                    }
                    int count = Convert.ToInt32(items.GetType().InvokeMember("Count",
                        System.Reflection.BindingFlags.GetProperty, null, items, null));
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < count; i++)
                    {
                        object? item = items.GetType().InvokeMember("Item",
                            System.Reflection.BindingFlags.InvokeMethod, null, items, new object[] { i });
                        if (item == null)
                        {
                            continue;
                        }
                        Type itemType = item.GetType();
                        bool isFolder = Convert.ToBoolean(itemType.InvokeMember("IsFolder",
                            System.Reflection.BindingFlags.GetProperty, null, item, null));
                        if (!isFolder)
                        {
                            continue;
                        }
                        string path = Convert.ToString(itemType.InvokeMember("Path",
                            System.Reflection.BindingFlags.GetProperty, null, item, null)) ?? string.Empty;
                        string name = Convert.ToString(itemType.InvokeMember("Name",
                            System.Reflection.BindingFlags.GetProperty, null, item, null)) ?? string.Empty;
                        if (!IsFolderLikePath(path) || !seen.Add(path))
                        {
                            continue;
                        }
                        result.Entries.Add(new WindowsQuickAccessEntry
                        {
                            Path = path,
                            Name = string.IsNullOrEmpty(name) ? GetDisplayName(path) : name,
                        });
                    }
                }
                finally
                {
                    if (Marshal.IsComObject(shell))
                    {
                        Marshal.ReleaseComObject(shell);
                    }
                }
            }
            catch (Exception caught)
            {
                error = caught;
            }
            finally
            {
                CoUninitialize();
            }
        }));
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(5000);
        if (error != null)
        {
            reason = (reason.Length > 0 ? reason + "；" : string.Empty) + error.Message;
        }
        if (result.Entries.Count > 0)
        {
            result.Source = "快速访问 Shell 命名空间（文件夹项 " + result.Entries.Count + " 个，含最近文件夹）";
        }
        else if (reason.Length == 0)
        {
            reason = "快速访问 Shell 命名空间未返回文件夹项";
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFileInfoW
    {
        public IntPtr IconHandle;

        public int IconIndex;

        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string path, uint attributes, out SHFileInfoW info, int infoSize, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private static ushort ReadUInt16(byte[] data, int offset)
    {
        return (ushort)(data[offset] | (data[offset + 1] << 8));
    }

    private static uint ReadUInt32(byte[] data, int offset)
    {
        return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
    }

    /// <summary>
    /// 读取 OLE 复合文档（CFB）中指定名称的流；只实现读取，不修改文件。
    /// </summary>
    private static byte[]? ReadCompoundStream(byte[] file, string streamName)
    {
        if (file.Length < 512 || ReadUInt64(file, 0) != 0xE11AB1A1E011CFD0UL)
        {
            return null;
        }
        int sectorSize = 1 << ReadUInt16(file, 30);
        int miniSectorSize = 1 << ReadUInt16(file, 32);
        int fatSectorCount = (int)ReadUInt32(file, 44);
        uint firstDirectorySector = ReadUInt32(file, 48);
        uint miniStreamCutoff = ReadUInt32(file, 56);
        uint firstMiniFatSector = ReadUInt32(file, 60);
        int miniFatSectorCount = (int)ReadUInt32(file, 64);
        uint firstDifatSector = ReadUInt32(file, 68);
        int difatSectorCount = (int)ReadUInt32(file, 72);

        List<uint> fatSectors = new List<uint>();
        for (int i = 0; i < 109 && fatSectors.Count < fatSectorCount; i++)
        {
            fatSectors.Add(ReadUInt32(file, 76 + i * 4));
        }
        uint difatSector = firstDifatSector;
        for (int s = 0; s < difatSectorCount && difatSector < 0xFFFFFFFA; s++)
        {
            int offset = SectorOffset(difatSector, sectorSize);
            if (offset + sectorSize > file.Length)
            {
                break;
            }
            int entries = sectorSize / 4 - 1;
            for (int i = 0; i < entries && fatSectors.Count < fatSectorCount; i++)
            {
                fatSectors.Add(ReadUInt32(file, offset + i * 4));
            }
            difatSector = ReadUInt32(file, offset + entries * 4);
        }
        uint[] fat = new uint[fatSectors.Count * (sectorSize / 4)];
        for (int s = 0; s < fatSectors.Count; s++)
        {
            int offset = SectorOffset(fatSectors[s], sectorSize);
            if (offset + sectorSize > file.Length)
            {
                return null;
            }
            for (int i = 0; i < sectorSize / 4; i++)
            {
                fat[s * (sectorSize / 4) + i] = ReadUInt32(file, offset + i * 4);
            }
        }

        byte[] directory = ReadChain(file, fat, sectorSize, firstDirectorySector, int.MaxValue);
        List<DirectoryEntry> directoryEntries = new List<DirectoryEntry>();
        DirectoryEntry? root = null;
        for (int offset = 0; offset + 128 <= directory.Length; offset += 128)
        {
            int nameLength = ReadUInt16(directory, offset + 64);
            if (nameLength < 2 || nameLength > 64)
            {
                continue;
            }
            string name = Encoding.Unicode.GetString(directory, offset, nameLength - 2);
            byte type = directory[offset + 66];
            uint start = ReadUInt32(directory, offset + 116);
            int size = (int)ReadUInt64(directory, offset + 120);
            DirectoryEntry entry = new DirectoryEntry(name, type, start, size);
            directoryEntries.Add(entry);
            if (type == 5)
            {
                root = entry;
            }
        }
        DirectoryEntry? target = directoryEntries.Find(e => e.Type == 2 && string.Equals(e.Name, streamName, StringComparison.OrdinalIgnoreCase));
        if (target == null || target.Size <= 0)
        {
            return null;
        }
        if (target.Size >= miniStreamCutoff)
        {
            byte[] large = ReadChain(file, fat, sectorSize, target.Start, target.Size);
            return large.Length >= target.Size ? TrimArray(large, target.Size) : null;
        }
        if (root == null)
        {
            return null;
        }
        byte[] miniStream = ReadChain(file, fat, sectorSize, root.Start, root.Size);
        byte[] miniFatBytes = ReadChain(file, fat, sectorSize, firstMiniFatSector, miniFatSectorCount * sectorSize);
        uint[] miniFat = new uint[miniFatBytes.Length / 4];
        for (int i = 0; i < miniFat.Length; i++)
        {
            miniFat[i] = ReadUInt32(miniFatBytes, i * 4);
        }
        byte[] small = ReadMiniChain(miniStream, miniFat, miniSectorSize, target.Start, target.Size);
        return small.Length >= target.Size ? TrimArray(small, target.Size) : null;
    }

    private static byte[] TrimArray(byte[] source, int length)
    {
        if (source.Length == length)
        {
            return source;
        }
        byte[] result = new byte[length];
        Buffer.BlockCopy(source, 0, result, 0, length);
        return result;
    }

    private static int SectorOffset(uint sector, int sectorSize)
    {
        return checked((int)((sector + 1) * (uint)sectorSize));
    }

    private static byte[] ReadChain(byte[] file, uint[] fat, int sectorSize, uint start, int expectedSize)
    {
        using (MemoryStream output = new MemoryStream())
        {
            uint sector = start;
            int visited = 0;
            int maxSectors = fat.Length + 1;
            while (sector < 0xFFFFFFFA && visited < maxSectors && output.Length < expectedSize)
            {
                int offset = SectorOffset(sector, sectorSize);
                if (offset < 0 || offset + sectorSize > file.Length)
                {
                    break;
                }
                output.Write(file, offset, sectorSize);
                sector = sector < fat.Length ? fat[sector] : 0xFFFFFFFE;
                visited++;
            }
            return output.ToArray();
        }
    }

    private static byte[] ReadMiniChain(byte[] miniStream, uint[] miniFat, int miniSectorSize, uint start, int expectedSize)
    {
        using (MemoryStream output = new MemoryStream())
        {
            uint sector = start;
            int visited = 0;
            int maxSectors = miniFat.Length + 1;
            while (sector < 0xFFFFFFFA && visited < maxSectors && output.Length < expectedSize)
            {
                int offset = checked((int)(sector * (uint)miniSectorSize));
                if (offset < 0 || offset + miniSectorSize > miniStream.Length)
                {
                    break;
                }
                output.Write(miniStream, offset, miniSectorSize);
                sector = sector < miniFat.Length ? miniFat[sector] : 0xFFFFFFFE;
                visited++;
            }
            return output.ToArray();
        }
    }

    private static ulong ReadUInt64(byte[] data, int offset)
    {
        return (uint)ReadUInt32(data, offset) | ((ulong)ReadUInt32(data, offset + 4) << 32);
    }

    private sealed class DirectoryEntry
    {
        public DirectoryEntry(string name, byte type, uint start, int size)
        {
            this.Name = name;
            this.Type = type;
            this.Start = start;
            this.Size = size;
        }

        public string Name { get; }

        public byte Type { get; }

        public uint Start { get; }

        public int Size { get; }
    }
}
