using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Storage;

/// <summary>
/// 备注与置顶的本地 JSON 存储：读取失败时返回空集合而不是阻止程序启动，
/// 保存采用临时文件替换，避免写入中断留下半截 JSON。
/// </summary>
public sealed class ListAnnotationStore
{
    /// <summary>序列化选项：中文不转义，缩进便于用户检查。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>存储文件完整路径。</summary>
    private readonly string filePath;

    /// <summary>创建存储。</summary>
    /// <param name="filePath">JSON 文件路径；目录不存在时会在保存时创建。</param>
    public ListAnnotationStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("备注存储路径不能为空", nameof(filePath));
        }
        this.filePath = filePath;
    }

    /// <summary>读取全部备注；文件不存在或损坏时返回空列表。</summary>
    /// <returns>备注列表。</returns>
    public ListAnnotation[] Load()
    {
        try
        {
            if (!File.Exists(this.filePath))
            {
                return Array.Empty<ListAnnotation>();
            }
            string json = File.ReadAllText(this.filePath, Encoding.UTF8);
            ListAnnotation[]? items = JsonSerializer.Deserialize<ListAnnotation[]>(json, JsonOptions);
            return items ?? Array.Empty<ListAnnotation>();
        }
        catch (Exception)
        {
            return Array.Empty<ListAnnotation>();
        }
    }

    /// <summary>保存全部备注；空备注且未置顶的条目由调用方先移除。</summary>
    /// <param name="items">备注集合。</param>
    public void Save(IEnumerable<ListAnnotation> items)
    {
        string? directory = Path.GetDirectoryName(this.filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string json = JsonSerializer.Serialize(items, JsonOptions);
        string temporaryPath = this.filePath + ".tmp";
        File.WriteAllText(temporaryPath, json, new UTF8Encoding(true));
        File.Move(temporaryPath, this.filePath, true);
    }
}
