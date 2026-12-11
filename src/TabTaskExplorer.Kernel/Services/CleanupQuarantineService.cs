using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>隔离区容量、保留期与复制保护参数。</summary>
public sealed class CleanupQuarantineOptions
{
    /// <summary>默认保留天数。只影响允许 explicit purge 的时间，不会触发自动删除。</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>隔离区文件总字节上限；超过上限的新清理项会失败且不会移动原文件。</summary>
    public long MaxQuarantineBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>跨卷复制时目标盘至少保留的可用空间。</summary>
    public long MinimumFreeBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>复制缓冲区大小，最小 64 KB。</summary>
    public int CopyBufferSize { get; set; } = 1024 * 1024;
}

/// <summary>
/// 可恢复清理的执行服务：隔离索引原子写入、同卷移动、跨卷校验复制、恢复、保留期清空、
/// 取消、逐项进度和中文日志回调。所有公开批次均在后台执行，单文件失败不会中断整批。
/// </summary>
public sealed class CleanupQuarantineService
{
    /// <summary>默认保留天数。</summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>索引文件名。</summary>
    public const string IndexFileName = "index.json";

    /// <summary>隔离数据文件扩展名。</summary>
    public const string QuarantineFileExtension = ".quarantine";

    private const int CurrentIndexVersion = 1;
    private const int ErrorNotSameDevice = unchecked((int)0x80070011);
    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    private static readonly JsonSerializerOptions IndexJsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, object> PathGates =
        new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

    private readonly object pathGate;
    private readonly object operationGate;
    private readonly CleanupQuarantineOptions options;
    private readonly List<CleanupRecord> records = new List<CleanupRecord>();

    private bool loaded;
    private bool indexFaulted;
    private DateTime indexLastWriteUtc;
    private long indexLength = -1;
    private bool indexExistedAtLoad;

    /// <summary>使用默认隔离区和路径策略创建服务，并立即尝试读取索引。</summary>
    public CleanupQuarantineService()
        : this(null, null, null)
    {
    }

    /// <summary>使用指定隔离目录创建服务，主要供测试和便携数据目录使用。</summary>
    public CleanupQuarantineService(string? quarantineDirectory, CleanupPathPolicy? pathPolicy = null)
        : this(quarantineDirectory, null, pathPolicy)
    {
    }

    /// <summary>使用完整选项和默认隔离目录创建服务。</summary>
    public CleanupQuarantineService(CleanupQuarantineOptions? options, CleanupPathPolicy? pathPolicy = null)
        : this(null, options, pathPolicy)
    {
    }

    /// <summary>同时指定隔离目录、容量选项和路径策略，主要用于测试。</summary>
    public CleanupQuarantineService(string? quarantineDirectory, CleanupQuarantineOptions? options,
        CleanupPathPolicy? pathPolicy = null)
    {
        this.options = options ?? new CleanupQuarantineOptions();
        this.options.RetentionDays = Math.Max(0, this.options.RetentionDays);
        this.options.MaxQuarantineBytes = Math.Max(0, this.options.MaxQuarantineBytes);
        this.options.MinimumFreeBytes = Math.Max(0, this.options.MinimumFreeBytes);
        this.options.CopyBufferSize = Math.Max(64 * 1024, this.options.CopyBufferSize);
        this.PathPolicy = pathPolicy ?? new CleanupPathPolicy();
        this.QuarantineDirectory = string.IsNullOrWhiteSpace(quarantineDirectory)
            ? GetDefaultQuarantineDirectory()
            : this.PathPolicy.TryNormalizePath(quarantineDirectory, out string normalizedDirectory,
                out string directoryReason)
                ? normalizedDirectory
                : throw new ArgumentException("隔离目录无效：" + directoryReason, nameof(quarantineDirectory));
        this.IndexPath = Path.Combine(this.QuarantineDirectory, IndexFileName);

        lock (PathGates)
        {
            string key = this.IndexPath;
            if (!PathGates.TryGetValue(key, out object? gate))
            {
                gate = new object();
                PathGates.Add(key, gate);
            }

            this.pathGate = gate;
        }

        // 同一路径的实例共享操作锁；Monitor 可重入，索引保存仍使用同一把锁。
        this.operationGate = this.pathGate;
        this.TryReloadIndex(out _);
    }

    /// <summary>隔离区完整目录。</summary>
    public string QuarantineDirectory { get; }

    /// <summary>索引完整路径。</summary>
    public string IndexPath { get; }

    /// <summary>执行前再次使用的路径安全策略。</summary>
    public CleanupPathPolicy PathPolicy { get; }

    /// <summary>默认保留天数；不会据此自动删除任何文件。</summary>
    public int RetentionDays => this.options.RetentionDays;

    /// <summary>最近一次索引读取/写入错误；为空表示当前索引可用。</summary>
    public string? IndexError { get; private set; }

    /// <summary>损坏索引成功备份后的完整路径。</summary>
    public string? LastIndexBackupPath { get; private set; }

    /// <summary>索引是否处于故障保护状态；故障期间禁止任何文件变更。</summary>
    public bool IsIndexFaulted => this.indexFaulted;

    /// <summary>重新读取索引。损坏 JSON 会先复制为唯一备份，然后保持故障状态，绝不静默重建。</summary>
    public bool TryReloadIndex(out string error)
    {
        lock (this.pathGate)
        {
            try
            {
                this.LoadIndexLocked();
                this.IndexError = null;
                error = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Security.SecurityException or JsonException or InvalidDataException
                or NotSupportedException or ArgumentException)
            {
                this.records.Clear();
                this.indexFaulted = true;
                this.loaded = true;
                this.IndexError = ex.Message;

                if (ex is JsonException or InvalidDataException or NotSupportedException)
                {
                    this.BackupCorruptIndexLocked(ex);
                }

                error = this.IndexError;
                return false;
            }
        }
    }

    /// <summary>获取当前索引记录的快照列表；记录对象本身供界面显示状态。</summary>
    public IReadOnlyList<CleanupRecord> GetRecords()
    {
        lock (this.pathGate)
        {
            // 返回副本，防止界面/调用方篡改内部保留时间、哈希或路径后影响后续执行。
            return this.records.Select(CloneRecord).ToList();
        }
    }

    /// <summary>获取可恢复记录。</summary>
    public IReadOnlyList<CleanupRecord> GetQuarantinedRecords()
    {
        return this.GetRecords().Where(record => record.Status == CleanupRecordStatus.Quarantined).ToList();
    }

    /// <summary>判断记录是否已超过保留期。该判断只用于显式清空，不会触发后台清理。</summary>
    public bool IsPurgeDue(CleanupRecord record, DateTime? nowUtc = null)
    {
        if (record == null || record.QuarantinedAtUtc == default)
        {
            return false;
        }

        DateTime now = nowUtc ?? DateTime.UtcNow;
        return record.QuarantinedAtUtc <= now.AddDays(-this.options.RetentionDays);
    }

    /// <summary>距离可清空还剩多少天；已到期返回 0。</summary>
    public int GetPurgeRemainingDays(CleanupRecord record, DateTime? nowUtc = null)
    {
        if (record == null || record.QuarantinedAtUtc == default)
        {
            return this.options.RetentionDays;
        }

        DateTime due = record.QuarantinedAtUtc.AddDays(this.options.RetentionDays);
        TimeSpan remaining = due - (nowUtc ?? DateTime.UtcNow);
        return remaining <= TimeSpan.Zero ? 0 : Math.Max(1, (int)Math.Ceiling(remaining.TotalDays));
    }

    /// <summary>计算隔离数据文件的实际总字节数，不包含索引和损坏备份。</summary>
    public bool TryGetQuarantineUsageBytes(out long bytes, out string error)
    {
        bytes = 0;
        try
        {
            this.EnsureQuarantineDirectory();
            foreach (string file in Directory.EnumerateFiles(this.QuarantineDirectory,
                         "*" + QuarantineFileExtension, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = "无法统计隔离区文件大小：" + file + "；原因=" + ex.Message;
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            error = "无法访问隔离区：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把调用方明确传入的扫描项移入隔离区。是否勾选由调用方决定，但路径、资格、占用、容量和索引会重新校验。
    /// </summary>
    public Task<CleanupOperationResult> QuarantineAsync(
        IEnumerable<CleanupItem> items,
        CancellationToken cancellationToken = default,
        IProgress<CleanupOperationProgress>? progress = null,
        Action<CleanupLogMessage>? log = null)
    {
        if (items == null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        List<CleanupItem> batch = items.ToList();
        return Task.Run(() => this.QuarantineBatch(batch, cancellationToken, progress, log), CancellationToken.None);
    }

    /// <summary><see cref="QuarantineAsync"/> 的语义化别名。</summary>
    public Task<CleanupOperationResult> CleanAsync(
        IEnumerable<CleanupItem> items,
        CancellationToken cancellationToken = default,
        IProgress<CleanupOperationProgress>? progress = null,
        Action<CleanupLogMessage>? log = null)
    {
        return this.QuarantineAsync(items, cancellationToken, progress, log);
    }

    /// <summary>恢复指定隔离记录。目标存在、被占用、无权限或路径不再安全时绝不覆盖。</summary>
    public Task<CleanupOperationResult> RestoreAsync(
        IEnumerable<CleanupRecord> records,
        CancellationToken cancellationToken = default,
        IProgress<CleanupOperationProgress>? progress = null,
        Action<CleanupLogMessage>? log = null)
    {
        if (records == null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        List<CleanupRecord> batch = records.ToList();
        return Task.Run(() => this.RestoreBatch(batch, cancellationToken, progress, log), CancellationToken.None);
    }

    /// <summary>
    /// 永久清空调用方传入的记录。confirmed=false 时立即返回 ConfirmationRequired，不读取/修改索引，也不删除文件。
    /// confirmed=true 时仍只处理索引中状态为 Quarantined 且已到保留期的记录；不会自动选择其他文件。
    /// </summary>
    public Task<CleanupOperationResult> PurgeAsync(
        IEnumerable<CleanupRecord> records,
        bool confirmed,
        CancellationToken cancellationToken = default,
        IProgress<CleanupOperationProgress>? progress = null,
        Action<CleanupLogMessage>? log = null)
    {
        if (records == null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        List<CleanupRecord> batch = records.ToList();
        if (!confirmed)
        {
            CleanupOperationResult confirmation = CreateResult("清空", batch.Count);
            confirmation.ConfirmationRequired = true;
            confirmation.Messages.Add("清空隔离文件需要用户二次确认；本次未删除任何文件。");
            Emit(log, "Warn", "清空确认", confirmation.Messages[0]);
            return Task.FromResult(confirmation);
        }

        return Task.Run(() => this.PurgeBatch(batch, cancellationToken, progress, log), CancellationToken.None);
    }

    /// <summary>显式清空当前所有到期记录；仍必须 confirmed=true，且没有任何自动调用。</summary>
    public Task<CleanupOperationResult> PurgeExpiredAsync(
        bool confirmed,
        CancellationToken cancellationToken = default,
        IProgress<CleanupOperationProgress>? progress = null,
        Action<CleanupLogMessage>? log = null)
    {
        List<CleanupRecord> expired = this.GetRecords()
            .Where(record => record.Status == CleanupRecordStatus.Quarantined && this.IsPurgeDue(record))
            .ToList();
        return this.PurgeAsync(expired, confirmed, cancellationToken, progress, log);
    }

    private static string GetDefaultQuarantineDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            appData = string.IsNullOrWhiteSpace(profile)
                ? Path.GetTempPath()
                : Path.Combine(profile, ".config");
        }

        return Path.GetFullPath(Path.Combine(appData, "TabTaskExplorer", "quarantine"));
    }

    private CleanupOperationResult QuarantineBatch(List<CleanupItem> batch,
        CancellationToken cancellationToken, IProgress<CleanupOperationProgress>? progress,
        Action<CleanupLogMessage>? log)
    {
        return this.ExecuteExclusive("清理", batch.Count, cancellationToken, progress, log,
            (result, index) =>
            {
                CleanupItem? item = batch[index];
                if (item == null)
                {
                    return SkipItem(result, string.Empty, string.Empty, 0, "扫描项为 null，已拒绝清理。");
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    result.CancelledBatch = true;
                    return CancelItem(result, item.Id, item.FullPath, item.SizeBytes,
                        "清理已取消，文件未移动。");
                }

                if (!this.EnsureIndexUsableForItem(out string indexError))
                {
                    return FailItem(result, item.Id, item.FullPath, item.SizeBytes, indexError);
                }

                if (!item.IsEligible)
                {
                    return SkipItem(result, item.Id, item.FullPath, item.SizeBytes,
                        "扫描项未通过安全资格检查，已拒绝清理。");
                }

                if (!this.PathPolicy.ValidateExistingFile(item.RuleRootPath, item.FullPath,
                        out string sourcePath, out string pathReason))
                {
                    return SkipItem(result, item.Id, item.FullPath, item.SizeBytes,
                        "执行前路径复核未通过：" + pathReason);
                }

                FileStream? sourceStream = null;
                CleanupRecord? record = null;
                bool quarantineMoveCompleted = false;
                try
                {
                    sourceStream = OpenExclusiveRead(sourcePath);
                    long actualLength = sourceStream.Length;
                    if (!this.TryGetQuarantineUsageBytes(out long usedBytes, out string usageError))
                    {
                        return FailItem(result, item.Id, sourcePath, actualLength, usageError);
                    }

                    if (usedBytes > this.options.MaxQuarantineBytes
                        || actualLength > this.options.MaxQuarantineBytes - usedBytes)
                    {
                        return FailItem(result, item.Id, sourcePath, actualLength,
                            "隔离区容量保护：当前=" + CleanupItem.FormatBytes(usedBytes)
                            + "，上限=" + CleanupItem.FormatBytes(this.options.MaxQuarantineBytes)
                            + "，本次需要=" + CleanupItem.FormatBytes(actualLength) + "；原文件未移动。");
                    }

                    if (!this.HasEnoughFreeSpaceForCopy(sourcePath, actualLength, out string freeError))
                    {
                        return FailItem(result, item.Id, sourcePath, actualLength, freeError);
                    }

                    string sourceHash;
                    using (SHA256 sha = SHA256.Create())
                    {
                        sourceStream.Position = 0;
                        sourceHash = Convert.ToHexString(sha.ComputeHash(sourceStream)).ToLowerInvariant();
                    }

                    DateTime originalWriteUtc = File.GetLastWriteTimeUtc(sourcePath);
                    record = new CleanupRecord
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        OriginalPath = sourcePath,
                        RuleRootPath = Path.GetFullPath(item.RuleRootPath),
                        RuleId = item.RuleId,
                        QuarantinePath = Path.Combine(this.QuarantineDirectory,
                            Guid.NewGuid().ToString("N") + QuarantineFileExtension),
                        SizeBytes = actualLength,
                        Sha256 = sourceHash,
                        QuarantinedAtUtc = DateTime.UtcNow,
                        OriginalLastWriteTimeUtc = originalWriteUtc,
                        Status = CleanupRecordStatus.Moving,
                        ErrorMessage = string.Empty,
                    };

                    this.AddAndSaveRecord(record);
                    sourceStream.Dispose();
                    sourceStream = null;

                    this.MoveToQuarantine(sourcePath, record.QuarantinePath, sourceHash, actualLength,
                        originalWriteUtc, cancellationToken);

                    string finalHash = ComputeFileHash(record.QuarantinePath);
                    if (!string.Equals(sourceHash, finalHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("移动后 SHA-256 与原文件不一致，已保留隔离文件并标记失败。");
                    }

                    quarantineMoveCompleted = true;
                    record.Sha256 = finalHash;
                    record.SizeBytes = actualLength;
                    record.Status = CleanupRecordStatus.Quarantined;
                    record.ErrorMessage = string.Empty;
                    this.SaveExistingRecord(record);
                    return SucceedItem(result, record.Id, sourcePath, actualLength, CloneRecord(record),
                        "已移入隔离区，SHA-256 校验通过，可恢复。");
                }
                catch (OperationCanceledException)
                {
                    if (record != null)
                    {
                        record.Status = CleanupRecordStatus.Failed;
                        record.ErrorMessage = "复制/移动过程中已取消；请核对原文件与临时隔离文件。";
                        this.TrySaveAfterFailure(record);
                    }

                    result.CancelledBatch = true;
                    return CancelItem(result, item.Id, sourcePath, item.SizeBytes,
                        "清理已取消；跨卷副本未删除原文件。");
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (record != null)
                    {
                        this.MarkFailed(record, ex.Message);
                    }

                    return SkipItem(result, item.Id, sourcePath, item.SizeBytes,
                        (quarantineMoveCompleted
                            ? "原文件已移入隔离区，但后续读取/索引更新无权限："
                            : "文件无访问权限，已跳过且未移动：") + ex.Message);
                }
                catch (IOException ex) when (IsOccupancyIOException(ex))
                {
                    if (record != null)
                    {
                        this.MarkFailed(record, ex.Message);
                    }

                    return SkipItem(result, item.Id, sourcePath, item.SizeBytes,
                        "文件正在使用或被锁定，已跳过：" + ex.Message);
                }
                catch (Exception ex)
                {
                    if (record != null)
                    {
                        this.MarkFailed(record, ex.Message);
                    }

                    return FailItem(result, item.Id, sourcePath, item.SizeBytes,
                        (quarantineMoveCompleted
                            ? "原文件已移入隔离区，但最终状态或索引更新失败，请勿按“原件仍在”处理："
                            : "移入隔离失败，原文件通常仍在原处：") + ex.Message);
                }
                finally
                {
                    sourceStream?.Dispose();
                }
            });
    }

    private CleanupOperationResult RestoreBatch(List<CleanupRecord> batch,
        CancellationToken cancellationToken, IProgress<CleanupOperationProgress>? progress,
        Action<CleanupLogMessage>? log)
    {
        return this.ExecuteExclusive("恢复", batch.Count, cancellationToken, progress, log,
            (result, index) =>
            {
                CleanupRecord input = batch[index];
                if (cancellationToken.IsCancellationRequested)
                {
                    result.CancelledBatch = true;
                    return CancelItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, "恢复已取消，未更改目标。");
                }

                if (!this.EnsureIndexUsableForItem(out string indexError))
                {
                    return FailItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, indexError);
                }

                CleanupRecord? record = this.ResolveKnownRecord(input);
                if (record == null)
                {
                    return SkipItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, "记录不在当前索引中，拒绝根据外部提供的路径恢复。");
                }

                if (record.Status != CleanupRecordStatus.Quarantined)
                {
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "仅隔离中的记录可以恢复；当前状态=" + record.StatusText + "。");
                }

                string destination = string.Empty;
                bool moveCompleted = false;
                try
                {
                    if (!this.PathPolicy.TryValidateRoot(record.RuleRootPath, out string rootFull,
                            out string rootReason))
                    {
                        return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                            "原白名单根当前不可用：" + rootReason);
                    }

                    if (!this.PathPolicy.ValidateRestoreDestination(rootFull, record.OriginalPath,
                            out destination, out string destinationReason))
                    {
                        if (!this.TryCreateMissingParents(rootFull, record.OriginalPath,
                                out string parentError))
                        {
                            return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                                "恢复目标校验未通过：" + destinationReason + "；父目录处理：" + parentError);
                        }

                        if (!this.PathPolicy.ValidateRestoreDestination(rootFull, record.OriginalPath,
                                out destination, out destinationReason))
                        {
                            return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                                "恢复目标校验未通过：" + destinationReason);
                        }
                    }

                    if (!this.TryValidateQuarantineFile(record, out string quarantinePath,
                            out string quarantineReason))
                    {
                        return FailItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                            "隔离文件校验失败：" + quarantineReason);
                    }

                    string actualHash = ComputeFileHash(quarantinePath);
                    if (string.IsNullOrWhiteSpace(record.Sha256)
                        || !string.Equals(record.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
                    {
                        record.ErrorMessage = "恢复前 SHA-256 校验失败，隔离文件未移动或删除。";
                        this.TrySaveAfterFailure(record);
                        return FailItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                            "隔离文件 SHA-256 与索引不一致，已停止恢复；目标未被覆盖。");
                    }

                    this.MoveToRestore(quarantinePath, destination, record.Sha256,
                        record.OriginalLastWriteTimeUtc, cancellationToken);
                    moveCompleted = true;

                    try
                    {
                        if (record.OriginalLastWriteTimeUtc != default)
                        {
                            File.SetLastWriteTimeUtc(destination, record.OriginalLastWriteTimeUtc);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        record.ErrorMessage = "文件已恢复，但最后写入时间保留失败：" + ex.Message;
                        this.TrySaveAfterFailure(record);
                        return SucceedItem(result, record.Id, destination, record.SizeBytes, CloneRecord(record),
                            "文件已恢复且哈希一致，但最后写入时间设置失败：" + ex.Message);
                    }

                    record.Status = CleanupRecordStatus.Restored;
                    record.RestoredAtUtc = DateTime.UtcNow;
                    record.ErrorMessage = string.Empty;
                    this.SaveExistingRecord(record);
                    return SucceedItem(result, record.Id, destination, record.SizeBytes, CloneRecord(record),
                        "已恢复到原路径，SHA-256 校验通过，未覆盖任何现有文件。");
                }
                catch (OperationCanceledException)
                {
                    result.CancelledBatch = true;
                    record.ErrorMessage = "恢复复制已取消；已创建的未校验目标副本已清理。";
                    this.TrySaveAfterFailure(record);
                    return CancelItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "恢复已取消；隔离文件仍保留。");
                }
                catch (IOException ex) when (!moveCompleted && File.Exists(destination))
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "恢复目标已出现同名文件或无法独占写入，已停止且不覆盖：" + ex.Message);
                }
                catch (UnauthorizedAccessException ex) when (!moveCompleted)
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "恢复目标或隔离文件无访问权限，未覆盖：" + ex.Message);
                }
                catch (IOException ex) when (!moveCompleted
                    && (IsOccupancyIOException(ex) || File.Exists(record.OriginalPath)))
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "恢复目标被占用或已出现同名文件，已跳过且不覆盖：" + ex.Message);
                }
                catch (Exception ex)
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return FailItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        (moveCompleted ? "文件已移动到恢复位置，但后续状态/索引更新失败：" : "恢复失败：")
                        + ex.Message);
                }
            });
    }

    private CleanupOperationResult PurgeBatch(List<CleanupRecord> batch,
        CancellationToken cancellationToken, IProgress<CleanupOperationProgress>? progress,
        Action<CleanupLogMessage>? log)
    {
        return this.ExecuteExclusive("清空", batch.Count, cancellationToken, progress, log,
            (result, index) =>
            {
                CleanupRecord input = batch[index];
                if (cancellationToken.IsCancellationRequested)
                {
                    result.CancelledBatch = true;
                    return CancelItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, "清空已取消，文件未删除。");
                }

                if (!this.EnsureIndexUsableForItem(out string indexError))
                {
                    return FailItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, indexError);
                }

                CleanupRecord? record = this.ResolveKnownRecord(input);
                if (record == null)
                {
                    return SkipItem(result, input?.Id ?? string.Empty, input?.OriginalPath ?? string.Empty,
                        input?.SizeBytes ?? 0, "记录不在当前索引中，拒绝删除外部指定文件。");
                }

                if (record.Status != CleanupRecordStatus.Quarantined)
                {
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "仅隔离中的记录可以清空；当前状态=" + record.StatusText + "。");
                }

                if (!this.IsPurgeDue(record))
                {
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "未到默认 " + this.options.RetentionDays + " 天保留期，还需约 "
                        + this.GetPurgeRemainingDays(record) + " 天；文件未删除。");
                }

                try
                {
                    if (!this.TryValidateQuarantineFile(record, out string quarantinePath,
                            out string pathReason))
                    {
                        return FailItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                            "拒绝清空：" + pathReason);
                    }

                    File.Delete(quarantinePath);
                    if (File.Exists(quarantinePath))
                    {
                        throw new IOException("删除后隔离文件仍存在。");
                    }

                    record.Status = CleanupRecordStatus.Purged;
                    record.PurgedAtUtc = DateTime.UtcNow;
                    record.ErrorMessage = string.Empty;
                    this.SaveExistingRecord(record);
                    return SucceedItem(result, record.Id, record.OriginalPath, record.SizeBytes, CloneRecord(record),
                        "隔离文件已永久删除，索引保留清空历史。");
                }
                catch (OperationCanceledException)
                {
                    result.CancelledBatch = true;
                    return CancelItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "清空已取消。");
                }
                catch (UnauthorizedAccessException ex)
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "隔离文件无删除权限，已跳过：" + ex.Message);
                }
                catch (IOException ex) when (IsOccupancyIOException(ex))
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return SkipItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "隔离文件被占用，已跳过：" + ex.Message);
                }
                catch (Exception ex)
                {
                    record.ErrorMessage = ex.Message;
                    this.TrySaveAfterFailure(record);
                    return FailItem(result, record.Id, record.OriginalPath, record.SizeBytes,
                        "清空失败：" + ex.Message);
                }
            });
    }

    private CleanupOperationResult ExecuteExclusive(string operation, int total,
        CancellationToken cancellationToken, IProgress<CleanupOperationProgress>? progress,
        Action<CleanupLogMessage>? log,
        Func<CleanupOperationResult, int, CleanupItemResult> executeOne)
    {
        lock (this.operationGate)
        {
            // 同目录的另一实例可能刚提交索引；在执行任何单项动作前重新读取，避免按过期状态恢复/清空。
            // 已故障时不自动重试，尤其避免每个失败项重复备份同一个损坏文件。
            if (!this.indexFaulted)
            {
                this.TryReloadIndex(out _);
            }

            CleanupOperationResult result = CreateResult(operation, total);
            Report(progress, operation, result, 0, string.Empty);
            try
            {
                for (int index = 0; index < total; index++)
                {
                    CleanupItemResult itemResult;
                    try
                    {
                        itemResult = executeOne(result, index);
                    }
                    catch (OperationCanceledException)
                    {
                        result.CancelledBatch = true;
                        itemResult = new CleanupItemResult
                        {
                            Id = string.Empty,
                            Succeeded = false,
                            Cancelled = true,
                            Message = "操作已取消。",
                        };
                    }
                    catch (Exception ex)
                    {
                        itemResult = new CleanupItemResult
                        {
                            Id = string.Empty,
                            Failed = true,
                            Message = "单项操作发生未预期错误：" + ex.Message,
                        };
                    }

                    AddResult(result, itemResult);
                    Report(progress, operation, result, index + 1, itemResult.OriginalPath);
                    Emit(log, itemResult.Failed ? "Error" : itemResult.Skipped ? "Warn" : "Info",
                        operation, itemResult.Message + "；原路径=" + itemResult.OriginalPath);

                    if (result.CancelledBatch && !cancellationToken.IsCancellationRequested)
                    {
                        // 非取消令牌导致的中止异常不应继续处理后续文件；令牌取消则继续循环，
                        // 由各批次为剩余项生成带真实 Id/路径的“未执行/已取消”结果。
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                result.Messages.Add("批次发生全局错误：" + ex.Message);
                Emit(log, "Error", operation, result.Messages[result.Messages.Count - 1]);
            }

            string summary = operation + "结束：总数=" + result.TotalCount
                + "，成功=" + result.Succeeded + "，失败=" + result.Failed
                + "，跳过=" + result.Skipped + "，取消=" + result.Cancelled
                + "，成功字节=" + result.Bytes
                + (result.CancelledBatch ? "，批次已取消" : string.Empty);
            result.Messages.Add(summary);
            Emit(log, result.Failed > 0 ? "Warn" : "Info", operation, summary);
            Report(progress, operation, result, result.Results.Count, string.Empty);
            return result;
        }
    }

    private bool EnsureIndexUsableForItem(out string error)
    {
        lock (this.pathGate)
        {
            if (!this.loaded)
            {
                this.TryReloadIndex(out _);
            }

            if (!this.indexFaulted)
            {
                error = string.Empty;
                return true;
            }

            error = "索引处于保护状态，已禁止移动、恢复或清空，避免覆盖损坏/冲突索引："
                + this.IndexError + "。请备份并修复 index.json 后调用 TryReloadIndex。";
            return false;
        }
    }

    private CleanupRecord? ResolveKnownRecord(CleanupRecord? input)
    {
        if (input == null || string.IsNullOrWhiteSpace(input.Id))
        {
            return null;
        }

        lock (this.pathGate)
        {
            return this.records.FirstOrDefault(record =>
                string.Equals(record.Id, input.Id, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void AddAndSaveRecord(CleanupRecord record)
    {
        lock (this.pathGate)
        {
            this.records.Add(record);
        }

        this.SaveExistingRecord(record);
    }

    private void SaveExistingRecord(CleanupRecord record)
    {
        try
        {
            lock (this.pathGate)
            {
                this.SaveIndexLocked();
            }
        }
        catch (Exception ex)
        {
            this.IndexError = "索引保存失败，后续文件操作已暂停：" + ex.Message;
            this.indexFaulted = true;
            throw new IOException(this.IndexError, ex);
        }
    }

    private void TrySaveAfterFailure(CleanupRecord record)
    {
        try
        {
            record.ErrorMessage = TrimError(record.ErrorMessage);
            this.SaveExistingRecord(record);
        }
        catch
        {
            // 原始异常更重要；IndexError 已记录保存失败并阻止后续操作。
        }
    }

    private void MarkFailed(CleanupRecord record, string error)
    {
        record.Status = CleanupRecordStatus.Failed;
        record.ErrorMessage = TrimError(error);
        this.TrySaveAfterFailure(record);
    }

    private void LoadIndexLocked()
    {
        this.EnsureQuarantineDirectory();
        bool indexExists = File.Exists(this.IndexPath);
        bool previouslyExisted = this.indexExistedAtLoad;
        this.indexExistedAtLoad = indexExists;
        if (!indexExists)
        {
            if (this.loaded && previouslyExisted)
            {
                throw new IOException("index.json 在运行期间被删除；为避免覆盖历史记录，已进入保护状态。");
            }

            bool hasOrphanData = Directory.EnumerateFiles(this.QuarantineDirectory,
                "*" + QuarantineFileExtension, SearchOption.TopDirectoryOnly).Any();
            if (hasOrphanData)
            {
                throw new InvalidDataException(
                    "index.json 缺失，但隔离区仍有数据文件；已拒绝以空索引启动，请从备份恢复索引。");
            }

            this.records.Clear();
            this.indexFaulted = false;
            this.loaded = true;
            this.indexLastWriteUtc = default;
            this.indexLength = -1;
            return;
        }

        string json = File.ReadAllText(this.IndexPath, Encoding.UTF8);
        CleanupIndexDocument? document = JsonSerializer.Deserialize<CleanupIndexDocument>(json, IndexJsonOptions);
        if (document == null)
        {
            throw new InvalidDataException("index.json 内容为 null，无法识别为有效清理索引。");
        }

        if (document.Version != CurrentIndexVersion)
        {
            throw new InvalidDataException("不支持的清理索引版本=" + document.Version + "，当前支持版本=1。");
        }

        if (document.Entries == null)
        {
            throw new InvalidDataException("index.json 缺少 entries 列表。");
        }

        HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CleanupRecord? record in document.Entries)
        {
            ValidateStoredRecord(record, ids);
        }

        this.records.Clear();
        this.records.AddRange(document.Entries);
        this.indexFaulted = false;
        this.loaded = true;
        FileInfo info = new FileInfo(this.IndexPath);
        this.indexLastWriteUtc = info.LastWriteTimeUtc;
        this.indexLength = info.Length;
    }

    private void ValidateStoredRecord(CleanupRecord? record, HashSet<string> ids)
    {
        if (record == null)
        {
            throw new InvalidDataException("索引包含 null 记录。");
        }

        if (string.IsNullOrWhiteSpace(record.Id) || !ids.Add(record.Id))
        {
            throw new InvalidDataException("索引记录 Id 为空或重复：" + record.Id);
        }

        if (string.IsNullOrWhiteSpace(record.OriginalPath)
            || string.IsNullOrWhiteSpace(record.RuleRootPath)
            || string.IsNullOrWhiteSpace(record.QuarantinePath))
        {
            throw new InvalidDataException("索引记录缺少原路径、规则根或隔离路径：" + record.Id);
        }

        if (!this.PathPolicy.TryNormalizePath(record.QuarantinePath, out string quarantinePath, out string reason)
            || !this.PathPolicy.IsWithinRoot(this.QuarantineDirectory, quarantinePath, false)
            || !string.Equals(Path.GetDirectoryName(quarantinePath), this.QuarantineDirectory,
                this.PathPolicy.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("索引隔离路径越界或不在隔离区首层：" + record.Id + "；" + reason);
        }

        if (record.Status == CleanupRecordStatus.Quarantined
            && (string.IsNullOrWhiteSpace(record.Sha256) || record.SizeBytes < 0))
        {
            throw new InvalidDataException("隔离中记录缺少 SHA-256 或大小无效：" + record.Id);
        }
    }

    private void SaveIndexLocked()
    {
        if (this.indexFaulted)
        {
            throw new IOException("索引处于故障保护状态，拒绝覆盖 index.json。");
        }

        this.EnsureNoExternalIndexChanges();
        this.EnsureQuarantineDirectory();
        CleanupIndexDocument document = new CleanupIndexDocument
        {
            Version = CurrentIndexVersion,
            Entries = this.records.ToList(),
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, IndexJsonOptions);
        string tempPath = this.IndexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }

            File.Move(tempPath, this.IndexPath, overwrite: true);
            FileInfo info = new FileInfo(this.IndexPath);
            this.indexLastWriteUtc = info.LastWriteTimeUtc;
            this.indexLength = info.Length;
            this.indexExistedAtLoad = true;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 遗留 .tmp 不是有效索引，也不计入隔离容量；不覆盖主索引。
            }
        }
    }

    private void EnsureNoExternalIndexChanges()
    {
        bool exists = File.Exists(this.IndexPath);
        if (exists != this.indexExistedAtLoad)
        {
            throw new IOException(exists
                ? "索引在本实例读取后被其他进程创建；为避免覆盖，已停止写入，请重新加载。"
                : "索引在本实例读取后被其他进程删除；为避免覆盖，已停止写入，请重新加载。");
        }

        if (!exists)
        {
            return;
        }

        FileInfo info = new FileInfo(this.IndexPath);
        if (this.indexLength >= 0
            && (info.Length != this.indexLength
                || info.LastWriteTimeUtc != this.indexLastWriteUtc))
        {
            throw new IOException("index.json 在本实例读取后已被其他进程修改；为避免覆盖，已停止写入，请重新加载。");
        }
    }

    private void BackupCorruptIndexLocked(Exception originalError)
    {
        try
        {
            if (!File.Exists(this.IndexPath))
            {
                return;
            }

            string backup = Path.Combine(this.QuarantineDirectory,
                "index.corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
            File.Copy(this.IndexPath, backup, overwrite: false);
            this.LastIndexBackupPath = backup;
            this.IndexError = "索引损坏，已备份到 " + backup + "；原 index.json 保留且不会被覆盖。原因="
                + originalError.Message;
        }
        catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
        {
            this.IndexError = "索引损坏且备份失败：" + backupError.Message
                + "；原 index.json 保留，所有文件操作已禁止。原始错误=" + originalError.Message;
        }
    }

    private void EnsureQuarantineDirectory()
    {
        if (this.PathPolicy.IsProtectedPath(this.QuarantineDirectory))
        {
            throw new IOException("隔离区位于受保护或系统目录，已拒绝：" + this.QuarantineDirectory);
        }

        Directory.CreateDirectory(this.QuarantineDirectory);
        string? root = Path.GetPathRoot(this.QuarantineDirectory);
        if (string.IsNullOrEmpty(root))
        {
            throw new IOException("无法确定隔离区路径根：" + this.QuarantineDirectory);
        }

        string relative = Path.GetRelativePath(root, this.QuarantineDirectory);
        string current = root;
        if (relative != "." && relative != "..")
        {
            foreach (string part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("隔离区路径包含 junction/symlink/重解析点，已拒绝：" + current);
                }
            }
        }
    }

    private bool TryValidateQuarantineFile(CleanupRecord record, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (!this.PathPolicy.TryNormalizePath(record.QuarantinePath, out string normalized, out reason))
        {
            return false;
        }

        if (!this.PathPolicy.IsWithinRoot(this.QuarantineDirectory, normalized, false)
            || !string.Equals(Path.GetDirectoryName(normalized), this.QuarantineDirectory,
                this.PathPolicy.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            reason = "隔离路径越界，必须位于隔离区首层";
            return false;
        }

        if (!this.PathPolicy.PathExistsWithoutFollowing(normalized, out bool exists, out reason))
        {
            return false;
        }

        if (!exists)
        {
            reason = "隔离文件不存在；索引保持不变以便人工核对";
            return false;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(normalized);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                reason = "隔离文件是 symlink/重解析点，已拒绝";
                return false;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                reason = "隔离路径是目录而不是普通文件";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = "隔离文件属性无法读取：" + ex.Message;
            return false;
        }

        fullPath = normalized;
        reason = string.Empty;
        return true;
    }

    private bool TryCreateMissingParents(string ruleRoot, string originalPath, out string error)
    {
        error = string.Empty;
        try
        {
            if (!this.PathPolicy.TryNormalizePath(originalPath, out string fullPath, out error))
            {
                return false;
            }

            string? parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(parent) || Directory.Exists(parent))
            {
                return true;
            }

            return this.PathPolicy.CreateSafeParentDirectories(ruleRoot, fullPath, out _, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool HasEnoughFreeSpaceForCopy(string sourcePath, long bytes, out string error)
    {
        error = string.Empty;
        if (string.Equals(Path.GetPathRoot(sourcePath), Path.GetPathRoot(this.QuarantineDirectory),
                this.PathPolicy.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            string? destinationRoot = Path.GetPathRoot(this.QuarantineDirectory);
            if (string.IsNullOrWhiteSpace(destinationRoot))
            {
                return true;
            }

            DriveInfo drive = new DriveInfo(destinationRoot);
            long available = drive.AvailableFreeSpace;
            if (bytes > available || available - bytes < this.options.MinimumFreeBytes)
            {
                error = "目标盘可用空间不足：可用=" + CleanupItem.FormatBytes(available)
                    + "，复制需要=" + CleanupItem.FormatBytes(bytes)
                    + "，保留余量=" + CleanupItem.FormatBytes(this.options.MinimumFreeBytes)
                    + "；原文件未移动。";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // 无法查询剩余空间时不伪造“空间足够”；继续执行，真实写入失败会逐项报告且不会删除原文件。
            error = "无法预先读取目标盘剩余空间：" + ex.Message;
            Emit(null, "Warn", "空间检查", error);
        }

        return true;
    }

    private void MoveToQuarantine(string source, string destination, string expectedHash,
        long expectedLength, DateTime originalWriteUtc, CancellationToken cancellationToken)
    {
        bool sameRoot = string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination),
            this.PathPolicy.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (sameRoot)
        {
            try
            {
                File.Move(source, destination);
                TryPreserveWriteTime(destination, originalWriteUtc);
                return;
            }
            catch (IOException ex) when (ex.HResult == ErrorNotSameDevice)
            {
                // 挂载点可能在同一路径根下但实际跨卷，回退到已校验复制。
            }
        }

        this.CopyToQuarantineAndDeleteSource(source, destination, expectedHash, expectedLength,
            originalWriteUtc, cancellationToken);
    }

    private void CopyToQuarantineAndDeleteSource(string source, string destination, string expectedHash,
        long expectedLength, DateTime originalWriteUtc, CancellationToken cancellationToken)
    {
        bool sourceDeleted = false;
        try
        {
            using (FileStream input = OpenExclusiveRead(source))
            using (FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, this.options.CopyBufferSize, FileOptions.WriteThrough))
            {
                if (input.Length != expectedLength)
                {
                    throw new IOException("文件大小在清理过程中发生变化，已停止复制。");
                }

                CopyStream(input, output, this.options.CopyBufferSize, cancellationToken);
                output.Flush(true);
            }

            string copiedHash = ComputeFileHash(destination);
            if (!string.Equals(expectedHash, copiedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("跨卷复制后的 SHA-256 与源文件不一致，原文件未删除。");
            }

            TryPreserveWriteTime(destination, originalWriteUtc);
            File.Delete(source);
            sourceDeleted = true;
        }
        finally
        {
            if (!sourceDeleted)
            {
                TryDeleteCreatedDestination(destination);
            }
        }
    }

    private void MoveToRestore(string source, string destination, string expectedHash,
        DateTime originalWriteUtc, CancellationToken cancellationToken)
    {
        bool sameRoot = string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination),
            this.PathPolicy.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (sameRoot)
        {
            try
            {
                File.Move(source, destination);
                // 移动前已对隔离文件完成 SHA-256 校验；同卷 Move 成功后不再读取目标，
                // 避免把移动后的读取/权限异常误报为“未恢复”。
                return;
            }
            catch (IOException ex) when (ex.HResult == ErrorNotSameDevice)
            {
                // 继续走跨卷恢复复制。
            }
        }

        bool sourceDeleted = false;
        try
        {
            using (FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read,
                       FileShare.None, this.options.CopyBufferSize, FileOptions.SequentialScan))
            using (FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, this.options.CopyBufferSize, FileOptions.WriteThrough))
            {
                CopyStream(input, output, this.options.CopyBufferSize, cancellationToken);
                output.Flush(true);
            }

            string restoredHash = ComputeFileHash(destination);
            if (!string.Equals(expectedHash, restoredHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("跨卷恢复后的 SHA-256 与索引不一致；隔离副本未删除。");
            }

            TryPreserveWriteTime(destination, originalWriteUtc);
            File.Delete(source);
            sourceDeleted = true;
        }
        finally
        {
            if (!sourceDeleted)
            {
                TryDeleteCreatedDestination(destination);
            }
        }
    }

    private static void CopyStream(Stream input, Stream output, int bufferSize,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[Math.Max(64 * 1024, bufferSize)];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
        }
    }

    private static FileStream OpenExclusiveRead(string path)
    {
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None,
            64 * 1024, FileOptions.SequentialScan);
    }

    private static string ComputeFileHash(string path)
    {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        using SHA256 sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static void TryPreserveWriteTime(string path, DateTime utc)
    {
        if (utc == default)
        {
            return;
        }

        try
        {
            File.SetLastWriteTimeUtc(path, utc);
        }
        catch
        {
            // 调用方在恢复结果中补充说明；移动本身通常已保留时间，不能因此误报文件未恢复。
        }
    }

    private static void TryDeleteCreatedDestination(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删除部分副本失败时保留现场并由逐项错误报告，绝不能继续删除源文件。
        }
    }

    private static bool IsOccupancyIOException(IOException error)
    {
        return error.HResult == ErrorSharingViolation || error.HResult == ErrorLockViolation
            || error.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("另一个进程", StringComparison.Ordinal)
            || error.Message.Contains("正由另一进程", StringComparison.Ordinal);
    }

    private static CleanupRecord CloneRecord(CleanupRecord record)
    {
        return new CleanupRecord
        {
            Id = record.Id,
            OriginalPath = record.OriginalPath,
            RuleRootPath = record.RuleRootPath,
            RuleId = record.RuleId,
            QuarantinePath = record.QuarantinePath,
            SizeBytes = record.SizeBytes,
            Sha256 = record.Sha256,
            QuarantinedAtUtc = record.QuarantinedAtUtc,
            OriginalLastWriteTimeUtc = record.OriginalLastWriteTimeUtc,
            Status = record.Status,
            ErrorMessage = record.ErrorMessage,
            RestoredAtUtc = record.RestoredAtUtc,
            PurgedAtUtc = record.PurgedAtUtc,
            IsSelected = record.IsSelected,
        };
    }

    private static string TrimError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return string.Empty;
        }

        return error.Length <= 2000 ? error : error.Substring(0, 2000);
    }

    private static CleanupOperationResult CreateResult(string operation, int total)
    {
        return new CleanupOperationResult
        {
            Operation = operation,
            TotalCount = total,
        };
    }

    private static CleanupItemResult SucceedItem(CleanupOperationResult result, string id,
        string path, long bytes, CleanupRecord? record, string message)
    {
        return new CleanupItemResult
        {
            Id = id,
            OriginalPath = path,
            SizeBytes = Math.Max(0, bytes),
            Succeeded = true,
            Failed = false,
            Skipped = false,
            Record = record,
            Message = message,
        };
    }

    private static CleanupItemResult SkipItem(CleanupOperationResult result, string id,
        string path, long bytes, string message)
    {
        return new CleanupItemResult
        {
            Id = id,
            OriginalPath = path,
            SizeBytes = Math.Max(0, bytes),
            Succeeded = false,
            Skipped = true,
            Failed = false,
            Message = message,
        };
    }

    private static CleanupItemResult FailItem(CleanupOperationResult result, string id,
        string path, long bytes, string message)
    {
        return new CleanupItemResult
        {
            Id = id,
            OriginalPath = path,
            SizeBytes = Math.Max(0, bytes),
            Succeeded = false,
            Skipped = false,
            Failed = true,
            Message = message,
        };
    }

    private static CleanupItemResult CancelItem(CleanupOperationResult result, string id,
        string path, long bytes, string message)
    {
        return new CleanupItemResult
        {
            Id = id,
            OriginalPath = path,
            SizeBytes = Math.Max(0, bytes),
            Succeeded = false,
            Skipped = false,
            Failed = false,
            Cancelled = true,
            Message = message,
        };
    }

    private static void AddResult(CleanupOperationResult total, CleanupItemResult item)
    {
        total.Results.Add(item);
        if (item.Succeeded)
        {
            total.Succeeded++;
            total.Bytes += Math.Max(0, item.SizeBytes);
        }
        else if (item.Cancelled)
        {
            total.Cancelled++;
        }
        else if (item.Skipped)
        {
            total.Skipped++;
        }
        else if (item.Failed)
        {
            total.Failed++;
        }
    }

    private static void Report(IProgress<CleanupOperationProgress>? progress, string operation,
        CleanupOperationResult result, int completed, string currentPath)
    {
        if (progress == null)
        {
            return;
        }

        progress.Report(new CleanupOperationProgress
        {
            Operation = operation,
            Completed = completed,
            Total = result.TotalCount,
            Succeeded = result.Succeeded,
            Failed = result.Failed,
            Skipped = result.Skipped,
            Bytes = result.Bytes,
            CurrentPath = currentPath,
        });
    }

    private static void Emit(Action<CleanupLogMessage>? log, string level, string eventName, string detail)
    {
        if (log == null)
        {
            return;
        }

        try
        {
            log(new CleanupLogMessage
            {
                Level = level,
                EventName = eventName,
                Detail = detail,
                AtUtc = DateTime.UtcNow,
            });
        }
        catch
        {
            // 日志回调失败不能影响文件操作或批次结果。
        }
    }
}
