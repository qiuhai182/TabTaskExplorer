using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>历史写入状态。</summary>
public enum CommandHistoryWriteStatus
{
    /// <summary>已写入并原子替换。</summary>
    Saved = 0,

    /// <summary>检测到可能的敏感参数，已主动跳过持久化；不代表命令执行失败。</summary>
    SkippedSensitive = 1,

    /// <summary>写入失败，具体原因在 <see cref="CommandHistoryWriteResult.Message"/>。</summary>
    Failed = 2,
}

/// <summary>历史写入结果。</summary>
public sealed class CommandHistoryWriteResult
{
    private CommandHistoryWriteResult(CommandHistoryWriteStatus status, string? message)
    {
        this.Status = status;
        this.Message = message;
    }

    /// <summary>写入状态。</summary>
    public CommandHistoryWriteStatus Status { get; }

    /// <summary>失败原因或跳过说明；成功时为 null。</summary>
    public string? Message { get; }

    internal static CommandHistoryWriteResult Saved()
    {
        return new CommandHistoryWriteResult(CommandHistoryWriteStatus.Saved, null);
    }

    internal static CommandHistoryWriteResult Skipped(string message)
    {
        return new CommandHistoryWriteResult(CommandHistoryWriteStatus.SkippedSensitive, message);
    }

    /// <summary>创建写入失败结果，供应用层捕获异常时统一返回。</summary>
    /// <param name="message">失败原因。</param>
    /// <returns>失败结果。</returns>
    public static CommandHistoryWriteResult Fail(string message)
    {
        return new CommandHistoryWriteResult(CommandHistoryWriteStatus.Failed, message);
    }
}

/// <summary>
/// 本项目自己的命令运行历史：最多 100 条，JSON 保存到
/// %APPDATA%\TabTaskExplorer\command-history.json。实例内与同路径实例之间通过共享锁串行化，
/// 写入采用同目录临时文件加 File.Move(..., overwrite: true) 原子替换。
/// 不读取、不导入 WinRust 或其他程序的历史。
/// </summary>
public sealed class CommandHistoryStore
{
    /// <summary>最多保留的历史条数。</summary>
    public const int MaxEntries = 100;

    /// <summary>单条命令最大保存长度；超长输入不写历史。</summary>
    public const int MaxCommandLength = 2048;

    /// <summary>历史文件名。</summary>
    public const string FileName = "command-history.json";

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, object> PathGates =
        new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

    private readonly object gate;
    private readonly List<CommandHistoryEntry> entries = new List<CommandHistoryEntry>();
    private bool loadFailed;

    /// <summary>使用默认数据目录创建历史存储并立即读取已有记录。</summary>
    public CommandHistoryStore() : this(null)
    {
    }

    /// <summary>使用指定目录创建历史存储；测试可传入临时目录。</summary>
    /// <param name="directory">历史目录；为空时使用 %APPDATA%\TabTaskExplorer。</param>
    public CommandHistoryStore(string? directory)
    {
        this.DirectoryPath = string.IsNullOrWhiteSpace(directory)
            ? GetDefaultDirectory()
            : Path.GetFullPath(directory.Trim());
        this.FilePath = Path.Combine(this.DirectoryPath, FileName);
        string gateKey = this.FilePath;
        lock (PathGates)
        {
            if (!PathGates.TryGetValue(gateKey, out object? sharedGate))
            {
                sharedGate = new object();
                PathGates.Add(gateKey, sharedGate);
            }

            this.gate = sharedGate;
        }

        lock (this.gate)
        {
            this.LoadIntoMemory();
        }
    }

    /// <summary>历史文件完整路径。</summary>
    public string FilePath { get; }

    /// <summary>历史所在目录。</summary>
    public string DirectoryPath { get; }

    /// <summary>读取或解析历史时的警告；没有警告为 null。界面可记录中文日志。</summary>
    public string? LoadWarning { get; private set; }

    /// <summary>获取按最近使用时间倒序排列的历史副本，避免调用方直接修改内部列表。</summary>
    public IReadOnlyList<CommandHistoryEntry> GetRecent(int maxCount = MaxEntries)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<CommandHistoryEntry>();
        }

        lock (this.gate)
        {
            int count = Math.Min(maxCount, this.entries.Count);
            List<CommandHistoryEntry> result = new List<CommandHistoryEntry>(count);
            for (int i = 0; i < count; i++)
            {
                result.Add(Clone(this.entries[i]));
            }

            return result;
        }
    }

    /// <summary>记录一次使用：相同文本去重、累计次数并置顶；最多保留 100 条。</summary>
    /// <param name="commandText">要保存的命令文本；可能含敏感参数时跳过持久化。</param>
    /// <param name="kind">类型，例如 run、expression、action。</param>
    public CommandHistoryWriteResult Record(string commandText, string kind = "run")
    {
        string command = (commandText ?? string.Empty).Trim();
        if (command.Length == 0)
        {
            return CommandHistoryWriteResult.Fail("命令为空，未保存历史");
        }

        if (command.Length > MaxCommandLength)
        {
            return CommandHistoryWriteResult.Fail("命令超过 " + MaxCommandLength + " 个字符，未保存历史");
        }

        if (ContainsSensitiveParameters(command))
        {
            return CommandHistoryWriteResult.Skipped(
                "命令包含可能的密码、令牌或授权参数，为保护隐私未保存到历史");
        }

        lock (this.gate)
        {
            try
            {
                // 合并其他窗口或同路径实例刚写入的内容，避免后写者覆盖先写者。
                this.LoadIntoMemory();
                DateTime now = DateTime.Now;
                CommandHistoryEntry? existing = this.entries.FirstOrDefault(e =>
                    string.Equals(e.CommandText, command, StringComparison.Ordinal));
                if (existing == null)
                {
                    existing = new CommandHistoryEntry
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        CommandText = command,
                        Kind = NormalizeKind(kind),
                        LastUsedAt = now,
                        UseCount = 1,
                    };
                    this.entries.Insert(0, existing);
                }
                else
                {
                    existing.LastUsedAt = now;
                    existing.UseCount = Math.Max(1, existing.UseCount) + 1;
                    existing.Kind = NormalizeKind(kind);
                    this.entries.Remove(existing);
                    this.entries.Insert(0, existing);
                }

                this.TrimToLimit();
                this.SaveAtomically();
                this.LoadWarning = null;
                return CommandHistoryWriteResult.Saved();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return CommandHistoryWriteResult.Fail("历史保存失败：" + error.Message);
            }
            catch (Exception error)
            {
                return CommandHistoryWriteResult.Fail("历史保存失败：" + error.Message);
            }
        }
    }

    /// <summary>按标识删除单条历史并立即落盘；记录不存在时视为已删除。</summary>
    public bool Delete(string id, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "历史记录标识为空";
            return false;
        }

        lock (this.gate)
        {
            try
            {
                this.LoadIntoMemory();
                int removed = this.entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                if (removed == 0)
                {
                    return true;
                }

                this.SaveAtomically();
                return true;
            }
            catch (Exception ex)
            {
                error = "删除历史失败：" + ex.Message;
                return false;
            }
        }
    }

    /// <summary>清空全部历史并立即写入空列表。</summary>
    public bool Clear(out string? error)
    {
        error = null;
        lock (this.gate)
        {
            try
            {
                this.LoadIntoMemory();
                this.entries.Clear();
                this.SaveAtomically();
                return true;
            }
            catch (Exception ex)
            {
                error = "清空历史失败：" + ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// 保守识别明显的敏感参数。命中时只跳过历史持久化，不阻止用户本次运行；
    /// 这样不会把密码、令牌或 Authorization 原样写入 JSON。
    /// </summary>
    public static bool ContainsSensitiveParameters(string commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return false;
        }

        // 例如 https://user:password@example.com/path；不能把 URL 用户信息写入历史。
        int schemeSeparator = commandText.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator > 0)
        {
            int authorityStart = schemeSeparator + 3;
            int authorityEnd = commandText.IndexOfAny(new[] { '/', '?', '#' }, authorityStart);
            if (authorityEnd < 0)
            {
                authorityEnd = commandText.Length;
            }

            if (commandText.IndexOf('@', authorityStart, authorityEnd - authorityStart) >= 0)
            {
                return true;
            }
        }

        string lower = commandText.ToLowerInvariant();
        string[] markers =
        {
            "password", "passwd", "pwd=", "pwd:", "secret", "token", "apikey", "api_key",
            "access-key", "authorization", "bearer ", "credential", "cookie=",
            "密码=", "密码:", "令牌=", "令牌:", "密钥=", "密钥:", "凭证=", "凭证:",
        };
        foreach (string marker in markers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>取得默认目录：%APPDATA%\TabTaskExplorer。</summary>
    public static string GetDefaultDirectory()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
        }

        return Path.Combine(appData, "TabTaskExplorer");
    }

    private void LoadIntoMemory()
    {
        this.entries.Clear();
        this.loadFailed = false;
        this.LoadWarning = null;
        if (!File.Exists(this.FilePath))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(this.FilePath, Encoding.UTF8);
            HistoryDocument? document = JsonSerializer.Deserialize<HistoryDocument>(json, JsonOptions);
            if (document?.Entries == null)
            {
                this.LoadWarning = "历史文件内容为空或格式不受支持，将在下次保存时重建";
                this.loadFailed = true;
                return;
            }

            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> commands = new HashSet<string>(StringComparer.Ordinal);
            foreach (CommandHistoryEntry? item in document.Entries)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.CommandText))
                {
                    continue;
                }

                string command = item.CommandText.Trim();
                if (command.Length > MaxCommandLength || ContainsSensitiveParameters(command))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                {
                    item.Id = Guid.NewGuid().ToString("N");
                    ids.Add(item.Id);
                }

                if (!commands.Add(command))
                {
                    continue;
                }

                item.CommandText = command;
                item.UseCount = Math.Max(1, item.UseCount);
                item.Kind = NormalizeKind(item.Kind);
                if (item.LastUsedAt == default)
                {
                    item.LastUsedAt = DateTime.Now;
                }

                this.entries.Add(item);
            }

            this.entries.Sort((left, right) => right.LastUsedAt.CompareTo(left.LastUsedAt));
            this.TrimToLimit();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or JsonException or NotSupportedException)
        {
            this.loadFailed = true;
            this.LoadWarning = "历史文件无法读取，已暂时使用空历史：" + error.Message;
        }
    }

    private void SaveAtomically()
    {
        Directory.CreateDirectory(this.DirectoryPath);
        if (this.loadFailed && File.Exists(this.FilePath))
        {
            // 损坏文件先保留一份，避免下一次正常保存把唯一的损坏证据直接覆盖。
            string backup = this.FilePath + ".corrupt";
            try
            {
                File.Copy(this.FilePath, backup, true);
            }
            catch (IOException)
            {
                // 备份失败不阻断新历史保存；原文件仍会被本次原子替换。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上，权限问题会在下面的正式写入中返回给调用方。
            }
        }

        HistoryDocument document = new HistoryDocument
        {
            Version = 1,
            Entries = this.entries.Select(Clone).ToList(),
        };
        string json = JsonSerializer.Serialize(document, JsonOptions);
        string temporaryPath = this.FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
            File.Move(temporaryPath, this.FilePath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException)
                {
                    // 残留临时文件不影响主历史；下次保存使用新的唯一文件名。
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上。
                }
            }
        }
    }

    private void TrimToLimit()
    {
        if (this.entries.Count <= MaxEntries)
        {
            return;
        }

        this.entries.RemoveRange(MaxEntries, this.entries.Count - MaxEntries);
    }

    private static string NormalizeKind(string? kind)
    {
        string value = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            return "run";
        }

        return value.Length <= 32 ? value : value.Substring(0, 32);
    }

    private static CommandHistoryEntry Clone(CommandHistoryEntry source)
    {
        return new CommandHistoryEntry
        {
            Id = source.Id,
            CommandText = source.CommandText,
            LastUsedAt = source.LastUsedAt,
            UseCount = source.UseCount,
            Kind = source.Kind,
        };
    }

    private sealed class HistoryDocument
    {
        public int Version { get; set; } = 1;

        public List<CommandHistoryEntry> Entries { get; set; } = new List<CommandHistoryEntry>();
    }
}
