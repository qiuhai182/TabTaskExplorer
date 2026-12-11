using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>
/// 清理执行与隔离恢复测试。每个用例只在独立临时目录中构造规则根和隔离区，
/// 不扫描、不修改真实用户临时目录、文档或系统目录。
/// </summary>
public sealed class CleanupQuarantineTests
{
    [Fact]
    public async Task 扫描项隔离后索引与哈希完整_可恢复内容和原修改时间()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("nested/report.tmp", "cleanup-content-中文");
        DateTime originalWrite = File.GetLastWriteTimeUtc(source);
        CleanupScanner scanner = new CleanupScanner(new[] { workspace.Rule }, workspace.Policy,
            new[] { workspace.QuarantineRoot });
        CleanupScanResult scan = scanner.Scan();
        CleanupItem item = Assert.Single(scan.Items);
        Assert.True(item.Selected);

        List<CleanupLogMessage> logs = new List<CleanupLogMessage>();
        CleanupOperationResult cleaned = await workspace.Service.QuarantineAsync(
            new[] { item }, CancellationToken.None, null, logs.Add);

        Assert.Equal(1, cleaned.TotalCount);
        Assert.Equal(1, cleaned.Succeeded);
        Assert.Equal(0, cleaned.Failed);
        Assert.Equal(0, cleaned.Skipped);
        Assert.False(File.Exists(source));
        CleanupRecord record = Assert.Single(workspace.Service.GetRecords());
        Assert.Equal(CleanupRecordStatus.Quarantined, record.Status);
        Assert.True(File.Exists(record.QuarantinePath));
        Assert.Equal(Sha256(record.QuarantinePath), record.Sha256);
        Assert.Equal(originalWrite, record.OriginalLastWriteTimeUtc);
        Assert.Contains(logs, entry => entry.EventName == "清理" && entry.Detail.Contains("成功", StringComparison.Ordinal));

        string indexJson = File.ReadAllText(Path.Combine(workspace.QuarantineRoot, "index.json"));
        using JsonDocument index = JsonDocument.Parse(indexJson);
        Assert.Equal(1, index.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(record.Sha256, index.RootElement.GetProperty("entries")[0].GetProperty("sha256").GetString());

        CleanupQuarantineService reloaded = new CleanupQuarantineService(
            workspace.QuarantineRoot, workspace.Policy);
        CleanupRecord reloadedRecord = Assert.Single(reloaded.GetRecords());
        CleanupOperationResult restored = await reloaded.RestoreAsync(new[] { reloadedRecord });

        Assert.Equal(1, restored.Succeeded);
        Assert.Equal(0, restored.Failed);
        Assert.True(File.Exists(source));
        Assert.Equal("cleanup-content-中文", await File.ReadAllTextAsync(source));
        Assert.Equal(record.Sha256, Sha256(source));
        Assert.True(Math.Abs((File.GetLastWriteTimeUtc(source) - originalWrite).TotalSeconds) <= 2,
            "恢复后应保留原最后写入时间，实际=" + File.GetLastWriteTimeUtc(source).ToString("O")
            + "，预期=" + originalWrite.ToString("O"));
        Assert.False(File.Exists(record.QuarantinePath));
        Assert.Equal(CleanupRecordStatus.Restored, Assert.Single(reloaded.GetRecords()).Status);
    }

    [Fact]
    public async Task 占用文件跳过且原文件保留_不产生成功记录()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("locked.tmp", "locked-content");
        using FileStream locked = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.None, 4096, FileOptions.None);

        CleanupOperationResult result = await workspace.Service.QuarantineAsync(
            new[] { workspace.CreateItem(source) });

        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Succeeded);
        Assert.True(File.Exists(source));
        Assert.DoesNotContain(workspace.Service.GetRecords(),
            record => record.OriginalPath == source && record.Status == CleanupRecordStatus.Quarantined);
    }

    [Fact]
    public async Task 清空仅处理传入的选中记录_其他隔离文件保留()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string firstSource = workspace.CreateOldFile("purge-selected.tmp", "selected");
        string secondSource = workspace.CreateOldFile("purge-untouched.tmp", "untouched");
        CleanupRecord first = await workspace.QuarantineSingleAsync(firstSource);
        CleanupRecord second = await workspace.QuarantineSingleAsync(secondSource);
        workspace.ModifySingleRecordById(first.Id,
            record => record.QuarantinedAtUtc = DateTime.UtcNow.AddDays(-31));
        workspace.ModifySingleRecordById(second.Id,
            record => record.QuarantinedAtUtc = DateTime.UtcNow.AddDays(-31));
        first = Assert.Single(workspace.Service.GetRecords(), record => record.Id == first.Id);
        second = Assert.Single(workspace.Service.GetRecords(), record => record.Id == second.Id);

        CleanupOperationResult result = await workspace.Service.PurgeAsync(
            new[] { first }, true);

        Assert.Equal(1, result.Succeeded);
        Assert.False(File.Exists(first.QuarantinePath));
        Assert.True(File.Exists(second.QuarantinePath));
        Assert.Equal(CleanupRecordStatus.Quarantined,
            Assert.Single(workspace.Service.GetRecords(), record => record.Id == second.Id).Status);
    }

    [Fact]
    public async Task 恢复目标已存在时跳过且不覆盖_隔离文件保留()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("occupied-target.tmp", "original");
        CleanupRecord record = await workspace.QuarantineSingleAsync(source);

        await File.WriteAllTextAsync(source, "newer-conflict");
        DateTime conflictWrite = DateTime.UtcNow.AddMinutes(-1);
        File.SetLastWriteTimeUtc(source, conflictWrite);

        CleanupOperationResult restored = await workspace.Service.RestoreAsync(new[] { record });

        Assert.Equal(1, restored.TotalCount);
        Assert.Equal(1, restored.Skipped);
        Assert.Equal(0, restored.Succeeded);
        Assert.True(restored.Results[0].Skipped);
        Assert.Contains("不覆盖", restored.Results[0].Message);
        Assert.Equal("newer-conflict", await File.ReadAllTextAsync(source));
        Assert.True(File.Exists(record.QuarantinePath));
        Assert.Equal(CleanupRecordStatus.Quarantined, record.Status);
    }

    [Fact]
    public async Task 隔离哈希被篡改时恢复失败_不写出目标文件()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("hash-check.tmp", "expected");
        CleanupRecord record = await workspace.QuarantineSingleAsync(source);
        await File.AppendAllTextAsync(record.QuarantinePath, "tampered");

        CleanupOperationResult restored = await workspace.Service.RestoreAsync(new[] { record });

        Assert.Equal(1, restored.Failed);
        Assert.Equal(0, restored.Succeeded);
        Assert.Contains("SHA-256", restored.Results[0].Message);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(record.QuarantinePath));
    }

    [Fact]
    public async Task 未确认清空返回ConfirmationRequired_未到期也不清空_确认且到期后才删除()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("purge.tmp", "purge-me");
        CleanupRecord record = await workspace.QuarantineSingleAsync(source);

        CleanupOperationResult unconfirmed = await workspace.Service.PurgeAsync(
            new[] { record }, false);
        Assert.True(unconfirmed.ConfirmationRequired);
        Assert.Equal(0, unconfirmed.Succeeded);
        Assert.True(File.Exists(record.QuarantinePath));
        Assert.Equal(CleanupRecordStatus.Quarantined, record.Status);

        CleanupOperationResult early = await workspace.Service.PurgeAsync(new[] { record }, true);
        Assert.Equal(1, early.Skipped);
        Assert.Equal(0, early.Succeeded);
        Assert.Contains("保留期", early.Results[0].Message);
        Assert.True(File.Exists(record.QuarantinePath));

        record = workspace.ModifySingleRecord(stored =>
            stored.QuarantinedAtUtc = DateTime.UtcNow.AddDays(-31));
        CleanupOperationResult purged = await workspace.Service.PurgeAsync(new[] { record }, true);
        Assert.Equal(1, purged.Succeeded);
        Assert.False(File.Exists(record.QuarantinePath));
        Assert.Equal(CleanupRecordStatus.Purged, purged.Results[0].Record!.Status);
        Assert.Equal(CleanupRecordStatus.Purged,
            Assert.Single(workspace.Service.GetRecords()).Status);
    }

    [Fact]
    public async Task 取消后逐项返回取消计数_原文件均保留()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string first = workspace.CreateOldFile("cancel-1.tmp", "first");
        string second = workspace.CreateOldFile("cancel-2.tmp", "second");
        CleanupItem[] items =
        {
            workspace.CreateItem(first),
            workspace.CreateItem(second),
        };
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        CleanupOperationResult result = await workspace.Service.QuarantineAsync(
            items, cancellation.Token);

        Assert.True(result.CancelledBatch);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Results.Count);
        Assert.Equal(2, result.Cancelled);
        Assert.Equal(0, result.Succeeded);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Empty(Directory.GetFiles(workspace.QuarantineRoot, "*.quarantine"));
    }

    [Fact]
    public async Task 第一项完成后请求取消_后续项计为取消且不移动()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string first = workspace.CreateOldFile("cancel-after-1.tmp", "first");
        string second = workspace.CreateOldFile("cancel-after-2.tmp", "second");
        CleanupItem[] items =
        {
            workspace.CreateItem(first),
            workspace.CreateItem(second),
        };
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        CancellingAfterFirstProgress progress = new CancellingAfterFirstProgress(cancellation);

        CleanupOperationResult result = await workspace.Service.QuarantineAsync(
            items, cancellation.Token, progress);

        Assert.True(result.CancelledBatch);
        Assert.Equal(2, result.Results.Count);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(1, result.Cancelled);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Single(workspace.Service.GetRecords());
    }

    [Fact]
    public async Task 容量不足只失败超限项_同批较小文件仍真实成功()
    {
        using TempWorkspace workspace = new TempWorkspace(maxQuarantineBytes: 64);
        string tooLarge = workspace.CreateOldFile("too-large.tmp", new string('x', 128));
        string small = workspace.CreateOldFile("small.tmp", "ok");
        CleanupItem[] items =
        {
            workspace.CreateItem(tooLarge),
            workspace.CreateItem(small),
        };

        CleanupOperationResult result = await workspace.Service.QuarantineAsync(items);

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Succeeded);
        Assert.True(File.Exists(tooLarge));
        Assert.False(File.Exists(small));
        Assert.Contains("容量保护", result.Results[0].Message);
        Assert.Single(workspace.Service.GetRecords());
    }

    [Fact]
    public async Task 恢复原路径被改成越界位置时拒绝_隔离文件和外部文件不动()
    {
        using TempWorkspace workspace = new TempWorkspace();
        string source = workspace.CreateOldFile("boundary.tmp", "boundary");
        CleanupRecord record = await workspace.QuarantineSingleAsync(source);
        string outsideTarget = Path.Combine(workspace.OutsideRoot, "escape.txt");
        record = workspace.ModifySingleRecord(stored => stored.OriginalPath = outsideTarget);

        CleanupOperationResult restored = await workspace.Service.RestoreAsync(new[] { record });

        Assert.Equal(1, restored.Skipped);
        Assert.Equal(0, restored.Succeeded);
        Assert.False(File.Exists(outsideTarget));
        Assert.True(File.Exists(record.QuarantinePath));
        Assert.Contains("白名单根", restored.Results[0].Message);
    }

    [Fact]
    public async Task 损坏索引先备份并进入保护状态_不静默覆盖且禁止清理()
    {
        using TempWorkspace workspace = new TempWorkspace(initializeService: false);
        Directory.CreateDirectory(workspace.QuarantineRoot);
        string indexPath = Path.Combine(workspace.QuarantineRoot, "index.json");
        const string brokenJson = "{ this is not valid json";
        await File.WriteAllTextAsync(indexPath, brokenJson);
        workspace.CreateService();

        Assert.True(workspace.Service.IsIndexFaulted);
        Assert.False(string.IsNullOrWhiteSpace(workspace.Service.LastIndexBackupPath));
        Assert.True(File.Exists(workspace.Service.LastIndexBackupPath));
        Assert.Equal(brokenJson, await File.ReadAllTextAsync(indexPath));

        string source = workspace.CreateOldFile("must-stay.tmp", "stay");
        CleanupOperationResult result = await workspace.Service.QuarantineAsync(
            new[] { workspace.CreateItem(source) });

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Succeeded);
        Assert.True(File.Exists(source));
        Assert.Equal(brokenJson, await File.ReadAllTextAsync(indexPath));
        Assert.Contains("索引", result.Results[0].Message);
    }

    [Fact]
    public async Task 视图模型扫描后按规则分组_全选安全项不会勾选谨慎项()
    {
        using TempWorkspace workspace = new TempWorkspace();
        workspace.CreateOldFile("safe.tmp", "safe");
        workspace.CreateOldFile("caution.tmp", "caution", workspace.CautionRoot);
        CleanupRule cautionRule = new CleanupRule
        {
            Id = "caution-test",
            DisplayName = "谨慎缓存测试",
            RootPath = workspace.CautionRoot,
            MinimumAgeDays = 30,
            Risk = CleanupRisk.Caution,
            DefaultSelected = false,
            IsDeveloperCache = true,
        };
        CleanupScanner scanner = new CleanupScanner(new[] { workspace.Rule, cautionRule },
            workspace.Policy, new[] { workspace.QuarantineRoot });

        App.ViewModels.CleanupCenterViewModel viewModel =
            new App.ViewModels.CleanupCenterViewModel(scanner, workspace.Service);
        Assert.Empty(viewModel.Groups);
        await viewModel.ScanAsync();
        Assert.Equal(2, viewModel.Groups.Count);
        viewModel.SelectNone();
        int selected = viewModel.SelectSafeItems();
        Assert.Equal(1, selected);
        List<CleanupItem> visibleItems = viewModel.Groups.SelectMany(group => group.Items).ToList();
        Assert.True(Assert.Single(visibleItems, item => item.Risk == CleanupRisk.Low).Selected);
        Assert.False(Assert.Single(visibleItems, item => item.Risk == CleanupRisk.Caution).Selected);
        Assert.Contains("已选择 1", viewModel.StatusText);
        Assert.Contains("可清理=2", viewModel.ScanSummary);
    }

    private sealed class CancellingAfterFirstProgress : IProgress<CleanupOperationProgress>
    {
        private readonly CancellationTokenSource cancellation;

        public CancellingAfterFirstProgress(CancellationTokenSource cancellation)
        {
            this.cancellation = cancellation;
        }

        public void Report(CleanupOperationProgress value)
        {
            if (value.Completed == 1 && value.Succeeded == 1)
            {
                this.cancellation.Cancel();
            }
        }
    }

    private static string Sha256(string path)
    {
        using SHA256 sha = SHA256.Create();
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private sealed class TempWorkspace : IDisposable
    {
        private readonly string root;

        public TempWorkspace(long maxQuarantineBytes = 10L * 1024 * 1024,
            bool initializeService = true)
        {
            this.root = Path.Combine(Path.GetTempPath(), "tte-cleanup-tests", Guid.NewGuid().ToString("N"));
            this.ScanRoot = Path.Combine(this.root, "scan");
            this.CautionRoot = Path.Combine(this.root, "caution");
            this.QuarantineRoot = Path.Combine(this.root, "quarantine");
            this.OutsideRoot = Path.Combine(this.root, "outside");
            Directory.CreateDirectory(this.ScanRoot);
            Directory.CreateDirectory(this.CautionRoot);
            Directory.CreateDirectory(this.OutsideRoot);
            this.Policy = new CleanupPathPolicy(new[] { this.OutsideRoot });
            this.Rule = new CleanupRule
            {
                Id = "test-temp",
                DisplayName = "测试临时文件",
                RootPath = this.ScanRoot,
                MinimumAgeDays = 30,
                Risk = CleanupRisk.Low,
                DefaultSelected = true,
                Recurse = true,
            };
            this.Options = new CleanupQuarantineOptions
            {
                MaxQuarantineBytes = maxQuarantineBytes,
                MinimumFreeBytes = 0,
                RetentionDays = 30,
            };
            if (initializeService)
            {
                this.CreateService();
            }
        }

        public string ScanRoot { get; }

        public string CautionRoot { get; }

        public string QuarantineRoot { get; }

        public string OutsideRoot { get; }

        public CleanupPathPolicy Policy { get; }

        public CleanupRule Rule { get; }

        public CleanupQuarantineOptions Options { get; }

        public CleanupQuarantineService Service { get; private set; } = null!;

        public void CreateService()
        {
            this.Service = new CleanupQuarantineService(this.QuarantineRoot, this.Options, this.Policy);
        }

        public string CreateOldFile(string relativePath, string content, string? root = null)
        {
            string path = Path.Combine(root ?? this.ScanRoot, relativePath);
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(path, content, new UTF8Encoding(false));
            DateTime oldTime = DateTime.UtcNow.AddDays(-45);
            File.SetLastWriteTimeUtc(path, oldTime);
            return path;
        }

        public CleanupItem CreateItem(string path)
        {
            FileInfo info = new FileInfo(path);
            return new CleanupItem
            {
                Id = path,
                FullPath = path,
                RuleId = this.Rule.Id,
                RuleName = this.Rule.DisplayName,
                RuleRootPath = this.ScanRoot,
                SizeBytes = info.Length,
                LastWriteTimeUtc = info.LastWriteTimeUtc,
                Risk = CleanupRisk.Low,
                IsRecommended = true,
                IsEligible = true,
                Selected = true,
            };
        }

        public async Task<CleanupRecord> QuarantineSingleAsync(string source)
        {
            CleanupOperationResult result = await this.Service.QuarantineAsync(
                new[] { this.CreateItem(source) });
            Assert.Equal(1, result.Succeeded);
            return result.Results[0].Record!;
        }

        public CleanupRecord ModifySingleRecord(Action<CleanupRecord> change)
        {
            return this.ModifySingleRecordById(null, change);
        }

        public CleanupRecord ModifySingleRecordById(string? id, Action<CleanupRecord> change)
        {
            string indexPath = Path.Combine(this.QuarantineRoot, "index.json");
            JsonSerializerOptions readOptions = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };
            CleanupIndexDocument document = JsonSerializer.Deserialize<CleanupIndexDocument>(
                File.ReadAllText(indexPath), readOptions)
                ?? throw new InvalidDataException("测试索引为空");
            CleanupRecord record = id == null
                ? Assert.Single(document.Entries)
                : Assert.Single(document.Entries, entry => entry.Id == id);
            change(record);
            JsonSerializerOptions writeOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };
            File.WriteAllText(indexPath, JsonSerializer.Serialize(document, writeOptions));
            Assert.True(this.Service.TryReloadIndex(out string error), error);
            return record;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(this.root))
                {
                    Directory.Delete(this.root, recursive: true);
                }
            }
            catch
            {
                // 测试清理失败不应掩盖断言；残留仅位于系统临时测试目录。
            }
        }
    }
}
