using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Storage;

/// <summary>
/// 列顺序与可见性偏好存储；列宽按用户要求不持久化。
/// 读取时按当前代码中的有效列集合归一化：丢弃已删除列、补齐新增列、保证至少保留名称列由调用方约束。
/// </summary>
public sealed class TableColumnPreferenceStore
{
    /// <summary>JSON 序列化选项。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>存储目录。</summary>
    private readonly string directory;

    /// <summary>创建列偏好存储。</summary>
    /// <param name="directory">存放 columns.json 的目录。</param>
    public TableColumnPreferenceStore(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("列偏好目录不能为空", nameof(directory));
        }
        this.directory = directory;
    }

    /// <summary>读取指定表格的偏好；不存在或损坏时返回 null，由界面使用默认列。</summary>
    /// <param name="tableKey">表格键。</param>
    /// <param name="availableColumns">当前版本支持的全部列标识（默认顺序）。</param>
    /// <returns>归一化后的偏好；无有效内容时为 null。</returns>
    public TableColumnPreference? Load(string tableKey, IReadOnlyList<string> availableColumns)
    {
        string filePath = this.GetFilePath();
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }
            Dictionary<string, TableColumnPreference>? all = JsonSerializer.Deserialize<Dictionary<string, TableColumnPreference>>(
                File.ReadAllText(filePath, Encoding.UTF8), JsonOptions);
            if (all == null || !all.TryGetValue(tableKey, out TableColumnPreference? preference) || preference == null)
            {
                return null;
            }
            return Normalize(preference, availableColumns);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>保存一个表格的偏好，保留其他表格已有配置。</summary>
    /// <param name="preference">表格偏好。</param>
    /// <param name="availableColumns">当前有效列。</param>
    public void Save(TableColumnPreference preference, IReadOnlyList<string> availableColumns)
    {
        if (preference == null)
        {
            throw new ArgumentNullException(nameof(preference));
        }
        string filePath = this.GetFilePath();
        Dictionary<string, TableColumnPreference> all = new Dictionary<string, TableColumnPreference>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(filePath))
            {
                Dictionary<string, TableColumnPreference>? loaded = JsonSerializer.Deserialize<Dictionary<string, TableColumnPreference>>(
                    File.ReadAllText(filePath, Encoding.UTF8), JsonOptions);
                if (loaded != null)
                {
                    all = loaded;
                }
            }
        }
        catch (Exception)
        {
            // 原文件损坏时以本次保存为准，避免用户永远无法修复设置。
        }
        all[preference.TableKey] = Normalize(preference, availableColumns) ?? preference;
        Directory.CreateDirectory(this.directory);
        string temporaryPath = filePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(all, JsonOptions), new UTF8Encoding(true));
        File.Move(temporaryPath, filePath, true);
    }

    /// <summary>补齐新增列并移除未知/重复列。</summary>
    /// <param name="preference">读取或待保存的偏好。</param>
    /// <param name="availableColumns">有效列及默认顺序。</param>
    /// <returns>归一化结果；没有有效列时为 null。</returns>
    private static TableColumnPreference? Normalize(TableColumnPreference preference, IReadOnlyList<string> availableColumns)
    {
        if (availableColumns == null || availableColumns.Count == 0)
        {
            return null;
        }
        HashSet<string> valid = new HashSet<string>(availableColumns, StringComparer.Ordinal);
        HashSet<string> added = new HashSet<string>(StringComparer.Ordinal);
        TableColumnPreference result = new TableColumnPreference { TableKey = preference.TableKey };
        foreach (string column in preference.Order)
        {
            if (valid.Contains(column) && added.Add(column))
            {
                result.Order.Add(column);
            }
        }
        foreach (string column in availableColumns)
        {
            if (added.Add(column))
            {
                result.Order.Add(column);
            }
        }
        HashSet<string> hidden = new HashSet<string>(preference.Hidden ?? new List<string>(), StringComparer.Ordinal);
        foreach (string column in result.Order)
        {
            if (hidden.Contains(column))
            {
                result.Hidden.Add(column);
            }
        }
        return result;
    }

    /// <summary>取得统一的列偏好文件路径。</summary>
    /// <returns>完整路径。</returns>
    private string GetFilePath()
    {
        return Path.Combine(this.directory, "table-columns.json");
    }
}
