using System;
using System.Collections.Generic;
using System.Text;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 任务列表 CSV 导出：统一使用带 BOM 的 UTF-8，字段按 RFC 4180 规则加引号，
/// 并对 =、+、-、@、Tab、回车开头的文本加前导单引号，防止电子表格把名称或命令行当公式执行。
/// </summary>
public static class TaskListCsv
{
    /// <summary>生成完整 CSV 文本（含 UTF-8 BOM 字符，写入文件时使用 UTF-8 编码即可保留）。</summary>
    /// <param name="header">表头。</param>
    /// <param name="rows">数据行；每行字段数可与表头不同，由调用方保证一致。</param>
    /// <returns>CSV 文本。</returns>
    public static string Build(IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string>> rows)
    {
        StringBuilder builder = new StringBuilder();
        builder.Append('\uFEFF');
        AppendRow(builder, header);
        if (rows != null)
        {
            foreach (IReadOnlyList<string> row in rows)
            {
                AppendRow(builder, row);
            }
        }
        return builder.ToString();
    }

    /// <summary>生成安全的默认文件名：页名_yyyyMMdd_HHmmss_行数行.csv，并替换非法文件名字符。</summary>
    /// <param name="pageName">页面名称，例如“进程-列表”。</param>
    /// <param name="rowCount">导出的数据行数。</param>
    /// <param name="now">导出时间，便于测试固定时间。</param>
    /// <returns>不含目录的文件名。</returns>
    public static string BuildFileName(string pageName, int rowCount, DateTime now)
    {
        string safePage = string.IsNullOrWhiteSpace(pageName) ? "列表" : pageName.Trim();
        foreach (char invalid in System.IO.Path.GetInvalidFileNameChars())
        {
            safePage = safePage.Replace(invalid, '_');
        }
        return "TabTaskExplorer-" + safePage + "-" + now.ToString("yyyyMMdd_HHmmss") + "-" + rowCount + "行.csv";
    }

    /// <summary>追加一行并处理引号与公式注入。</summary>
    /// <param name="builder">文本构造器。</param>
    /// <param name="row">一行字段。</param>
    private static void AppendRow(StringBuilder builder, IReadOnlyList<string> row)
    {
        if (row == null)
        {
            builder.AppendLine();
            return;
        }
        for (int index = 0; index < row.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }
            string value = SafeCell(row[index] ?? string.Empty);
            bool mustQuote = value.IndexOf(',') >= 0 || value.IndexOf('"') >= 0
                || value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0;
            if (mustQuote)
            {
                builder.Append('"');
                builder.Append(value.Replace("\"", "\"\""));
                builder.Append('"');
            }
            else
            {
                builder.Append(value);
            }
        }
        builder.AppendLine();
    }

    /// <summary>对可能被电子表格解释为公式的文本添加前导单引号。</summary>
    /// <param name="value">原始单元格文本。</param>
    /// <returns>安全文本。</returns>
    private static string SafeCell(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }
        char first = value[0];
        if (first == '=' || first == '+' || first == '-' || first == '@' || first == '\t' || first == '\r')
        {
            return "'" + value;
        }
        return value;
    }
}
