using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>扫描资源上限与限流参数。</summary>
public sealed class CleanupScanOptions
{
    /// <summary>最多检查文件数，防止误指巨大目录导致长时间扫描。</summary>
    public int MaxFiles { get; set; } = 100_000;

    /// <summary>最多检查目录数。</summary>
    public int MaxDirectories { get; set; } = 20_000;

    /// <summary>进度事件最小间隔（毫秒）。</summary>
    public int ProgressIntervalMilliseconds { get; set; } = 200;

    /// <summary>每处理多少文件让出一次后台线程。</summary>
    public int YieldEveryFiles { get; set; } = 256;

    /// <summary>每批之间短暂休眠毫秒数；0 表示不休眠。</summary>
    public int BatchDelayMilliseconds { get; set; } = 1;
}

/// <summary>
/// 后台安全扫描器：只枚举白名单规则中的普通文件，按年龄、风险、占用和路径策略筛选。
/// 扫描本身绝不删除、移动或修改任何文件。
/// </summary>
public sealed class CleanupScanner
{
    private readonly List<CleanupRule> rules;
    private readonly CleanupPathPolicy pathPolicy;
    private readonly List<string> excludedRoots;

    /// <summary>创建扫描器。</summary>
    /// <param name="rules">规则集合；空集合返回空结果。</param>
    /// <param name="pathPolicy">路径策略；为空时使用默认保护目录。</param>
    /// <param name="excludedRoots">额外排除目录，例如隔离区本身。</param>
    public CleanupScanner(IEnumerable<CleanupRule> rules, CleanupPathPolicy? pathPolicy = null,
        IEnumerable<string>? excludedRoots = null)
    {
        this.rules = rules?.Where(rule => rule != null).ToList() ?? throw new ArgumentNullException(nameof(rules));
        this.pathPolicy = pathPolicy ?? new CleanupPathPolicy();
        this.excludedRoots = new List<string>();
        if (excludedRoots != null)
        {
            foreach (string root in excludedRoots)
            {
                if (this.pathPolicy.TryNormalizePath(root, out string? normalized, out _))
                {
                    this.excludedRoots.Add(normalized);
                }
            }
        }
    }

    /// <summary>当前规则的只读副本。</summary>
    public IReadOnlyList<CleanupRule> Rules => this.rules;

    /// <summary>路径策略，供执行前复核。</summary>
    public CleanupPathPolicy PathPolicy => this.pathPolicy;

    /// <summary>异步后台扫描；取消会保留已扫描结果摘要并标记 Cancelled，不抛出取消异常。</summary>
    public Task<CleanupScanResult> ScanAsync(CancellationToken cancellationToken = default,
        IProgress<CleanupScanProgress>? progress = null, CleanupScanOptions? options = null)
    {
        CleanupScanOptions safeOptions = options ?? new CleanupScanOptions();
        return Task.Run(() => this.Scan(safeOptions, progress, cancellationToken), CancellationToken.None);
    }

    /// <summary>同步扫描入口，主要供测试和已有后台任务调用。</summary>
    public CleanupScanResult Scan(CleanupScanOptions? options = null,
        IProgress<CleanupScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CleanupScanOptions settings = options ?? new CleanupScanOptions();
        int maxFiles = Math.Clamp(settings.MaxFiles, 1, 1_000_000);
        int maxDirectories = Math.Clamp(settings.MaxDirectories, 1, 200_000);
        int progressInterval = Math.Clamp(settings.ProgressIntervalMilliseconds, 20, 5000);
        int yieldEvery = Math.Clamp(settings.YieldEveryFiles, 1, 10_000);
        int batchDelay = Math.Clamp(settings.BatchDelayMilliseconds, 0, 100);

        CleanupScanResult result = new CleanupScanResult { StartedAtUtc = DateTime.UtcNow };
        CleanupScanProgress current = new CleanupScanProgress();
        Stopwatch progressWatch = Stopwatch.StartNew();
        DateTime nowUtc = DateTime.UtcNow;
        HashSet<string> seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int filesSinceYield = 0;

        void Report(bool force)
        {
            if (!force && progressWatch.ElapsedMilliseconds < progressInterval)
            {
                return;
            }

            current.FilesScanned = result.FilesScanned;
            current.DirectoriesScanned = result.DirectoriesScanned;
            current.EligibleFiles = result.Items.Count;
            current.EligibleBytes = result.TotalBytes;
            progress?.Report(current);
            progressWatch.Restart();
        }

        try
        {
            foreach (CleanupRule rule in this.rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!this.pathPolicy.TryValidateRoot(rule.RootPath, out string rootFull, out string rootReason))
                {
                    string message = "跳过规则「" + rule.DisplayName + "」：" + rootReason + "；根=" + rule.RootPath;
                    result.Errors.Add(message);
                    result.Messages.Add(message);
                    continue;
                }

                if (this.IsExcludedRoot(rootFull))
                {
                    string message = "跳过规则「" + rule.DisplayName + "」：该根是隔离区或其排除子目录";
                    result.Errors.Add(message);
                    result.Messages.Add(message);
                    continue;
                }

                // 每个目录只做一次源码项目判断，避免对每个文件重复枚举祖先项目标记。
                Dictionary<string, bool> sourceByDirectory = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                Stack<string> pendingDirectories = new Stack<string>();
                pendingDirectories.Push(rootFull);

                while (pendingDirectories.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.DirectoriesScanned >= maxDirectories || result.FilesScanned >= maxFiles)
                    {
                        result.LimitReached = true;
                        result.Messages.Add("已达到扫描安全上限，提前停止；请缩小规则根或分批扫描。");
                        Report(true);
                        break;
                    }

                    string directory = pendingDirectories.Pop();
                    result.DirectoriesScanned++;
                    current.CurrentDirectory = directory;
                    bool sourceProtected;
                    if (!sourceByDirectory.TryGetValue(directory, out sourceProtected))
                    {
                        sourceProtected = this.pathPolicy.IsInSourceProject(Path.Combine(directory, "__cleanup_probe__"));
                        sourceByDirectory[directory] = sourceProtected;
                    }

                    if (sourceProtected)
                    {
                        result.Messages.Add("已跳过源码项目目录：" + directory);
                        continue;
                    }

                    string[] entries;
                    try
                    {
                        entries = Directory.GetFileSystemEntries(directory);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        string message = "无权限，已跳过目录：" + directory;
                        result.Errors.Add(message);
                        continue;
                    }
                    catch (IOException error)
                    {
                        string message = "目录读取失败，已跳过：" + directory + "；原因=" + error.Message;
                        result.Errors.Add(message);
                        continue;
                    }

                    foreach (string entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (result.FilesScanned >= maxFiles)
                        {
                            result.LimitReached = true;
                            break;
                        }

                        FileAttributes attributes;
                        try
                        {
                            attributes = File.GetAttributes(entry);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            result.Errors.Add("无法读取属性，已跳过：" + entry + "；原因=" + error.Message);
                            continue;
                        }

                        bool reparse = (attributes & FileAttributes.ReparsePoint) != 0;
                        bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                        if (isDirectory)
                        {
                            if (reparse)
                            {
                                result.Messages.Add("已拒绝跟随 junction/symlink：" + entry);
                                continue;
                            }

                            if (rule.Recurse && result.DirectoriesScanned + pendingDirectories.Count < maxDirectories)
                            {
                                pendingDirectories.Push(entry);
                            }
                            else if (!rule.Recurse)
                            {
                                // 顶层文件规则不需要进入子目录。
                                continue;
                            }

                            continue;
                        }

                        if (reparse)
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, entry, 0, DateTime.MinValue,
                                "文件是 symlink/重解析点，已拒绝"));
                            continue;
                        }

                        result.FilesScanned++;
                        filesSinceYield++;
                        if (filesSinceYield >= yieldEvery)
                        {
                            filesSinceYield = 0;
                            if (batchDelay > 0)
                            {
                                Thread.Sleep(batchDelay);
                            }
                        }

                        FileInfo info;
                        try
                        {
                            info = new FileInfo(entry);
                            if (!info.Exists)
                            {
                                continue;
                            }
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            result.Errors.Add("无法读取文件信息，已跳过：" + entry + "；原因=" + error.Message);
                            continue;
                        }

                        DateTime lastWriteUtc;
                        long size;
                        try
                        {
                            lastWriteUtc = info.LastWriteTimeUtc;
                            size = info.Length;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, entry, 0, DateTime.MinValue,
                                "文件无权限或状态不可读：" + error.Message));
                            continue;
                        }

                        double ageDays = (nowUtc - lastWriteUtc).TotalDays;
                        if (ageDays <= rule.MinimumAgeDays)
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, entry, size, lastWriteUtc,
                                "最近修改（未超过 " + rule.MinimumAgeDays + " 天）"));
                            continue;
                        }

                        if (this.IsExcludedPath(entry))
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, entry, size, lastWriteUtc,
                                "位于隔离区或额外保护目录"));
                            continue;
                        }

                        if (!this.pathPolicy.ValidateExistingFileAfterRootCheck(
                                rootFull, entry, false, out string fullPath, out string reason))
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, entry, size, lastWriteUtc, reason));
                            continue;
                        }

                        if (IsFileInUse(fullPath, out string occupancyReason))
                        {
                            result.ExcludedItems.Add(this.CreateExcluded(rule, fullPath, size, lastWriteUtc,
                                "正在使用或无法独占访问：" + occupancyReason));
                            continue;
                        }

                        if (!seenFiles.Add(fullPath))
                        {
                            continue;
                        }

                        CleanupItem item = new CleanupItem
                        {
                            Id = fullPath,
                            RuleId = rule.Id,
                            RuleName = rule.DisplayName,
                            RuleRootPath = rootFull,
                            FullPath = fullPath,
                            SizeBytes = size,
                            LastWriteTimeUtc = lastWriteUtc,
                            Risk = rule.Risk,
                            IsRecommended = rule.Risk == CleanupRisk.Low && !rule.IsDeveloperCache,
                            IsEligible = true,
                            Selected = rule.DefaultSelected && rule.Risk == CleanupRisk.Low && !rule.IsDeveloperCache,
                            ExclusionReason = string.Empty,
                        };
                        result.Items.Add(item);
                        Report(false);
                    }

                    Report(false);
                    if (result.LimitReached)
                    {
                        break;
                    }
                }

                if (result.LimitReached)
                {
                    break;
                }
            }

            result.Completed = true;
            result.Cancelled = false;
            result.Messages.Add("扫描完成：文件=" + result.FilesScanned + "，可清理=" + result.Items.Count
                + "，字节=" + result.TotalBytes + "，排除=" + result.ExcludedItems.Count
                + "，错误=" + result.Errors.Count + (result.LimitReached ? "，达到上限" : string.Empty));
            Report(true);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            result.Completed = false;
            result.Messages.Add("扫描已取消：已检查文件=" + result.FilesScanned
                + "，已发现可清理=" + result.Items.Count);
            Report(true);
            return result;
        }
        catch (Exception error)
        {
            result.Completed = false;
            result.ErrorMessage = "扫描发生未预期错误：" + error.Message;
            result.Errors.Add(result.ErrorMessage);
            result.Messages.Add(result.ErrorMessage);
            Report(true);
            return result;
        }
        finally
        {
            result.FinishedAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>对一批扫描结果重新应用保守默认选择；不会启用不合法项。</summary>
    public static void ApplySafeDefaults(IEnumerable<CleanupItem> items)
    {
        if (items == null)
        {
            return;
        }

        foreach (CleanupItem item in items)
        {
            item.Selected = item.IsEligible && item.IsRecommended && item.Risk == CleanupRisk.Low;
        }
    }

    /// <summary>按规则分组设置勾选；不合法项永远不会被选中。</summary>
    public static int SetRuleSelected(IEnumerable<CleanupItem> items, string ruleId, bool selected)
    {
        int changed = 0;
        if (items == null)
        {
            return 0;
        }

        foreach (CleanupItem item in items)
        {
            if (!item.IsEligible || !string.Equals(item.RuleId, ruleId, StringComparison.Ordinal))
            {
                item.Selected = false;
                continue;
            }

            item.Selected = selected;
            changed++;
        }

        return changed;
    }

    private CleanupItem CreateExcluded(CleanupRule rule, string path, long size, DateTime modifiedUtc, string reason)
    {
        return new CleanupItem
        {
            Id = path,
            RuleId = rule.Id,
            RuleName = rule.DisplayName,
            RuleRootPath = rule.RootPath,
            FullPath = path,
            SizeBytes = size,
            LastWriteTimeUtc = modifiedUtc,
            Risk = rule.Risk,
            IsRecommended = false,
            IsEligible = false,
            Selected = false,
            ExclusionReason = reason,
        };
    }

    private static bool IsFileInUse(string path, out string reason)
    {
        try
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None,
                4096, FileOptions.None);
            reason = string.Empty;
            return false;
        }
        catch (IOException error)
        {
            reason = error.Message;
            return true;
        }
        catch (UnauthorizedAccessException error)
        {
            reason = error.Message;
            return true;
        }
    }

    private bool IsExcludedRoot(string rootFull)
    {
        return this.excludedRoots.Any(root => this.pathPolicy.IsWithinRoot(root, rootFull, true));
    }

    private bool IsExcludedPath(string path)
    {
        return this.excludedRoots.Any(root => this.pathPolicy.IsWithinRoot(root, path, true));
    }
}
