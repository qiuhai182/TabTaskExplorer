using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 列表文本策略：跨平台一致的自然排序与多关键词筛选。
/// 名称中的连续数字按数值比较（例如 2 排在 10 前），其余字符按当前区域设置忽略大小写比较。
/// </summary>
public static class ListTextPolicy
{
    /// <summary>自然比较两个名称；空字符串排在最前。</summary>
    /// <param name="left">左侧文本。</param>
    /// <param name="right">右侧文本。</param>
    /// <returns>小于零、等于零或大于零的比较结果。</returns>
    public static int NaturalCompare(string? left, string? right)
    {
        string leftText = left ?? string.Empty;
        string rightText = right ?? string.Empty;
        int leftIndex = 0;
        int rightIndex = 0;
        while (leftIndex < leftText.Length && rightIndex < rightText.Length)
        {
            bool leftDigit = char.IsDigit(leftText[leftIndex]);
            bool rightDigit = char.IsDigit(rightText[rightIndex]);
            if (leftDigit && rightDigit)
            {
                int leftStart = leftIndex;
                int rightStart = rightIndex;
                while (leftIndex < leftText.Length && char.IsDigit(leftText[leftIndex]))
                {
                    leftIndex++;
                }
                while (rightIndex < rightText.Length && char.IsDigit(rightText[rightIndex]))
                {
                    rightIndex++;
                }
                string leftNumber = leftText.Substring(leftStart, leftIndex - leftStart).TrimStart('0');
                string rightNumber = rightText.Substring(rightStart, rightIndex - rightStart).TrimStart('0');
                if (leftNumber.Length == 0)
                {
                    leftNumber = "0";
                }
                if (rightNumber.Length == 0)
                {
                    rightNumber = "0";
                }
                int lengthCompare = leftNumber.Length.CompareTo(rightNumber.Length);
                if (lengthCompare != 0)
                {
                    return lengthCompare;
                }
                int numberCompare = string.CompareOrdinal(leftNumber, rightNumber);
                if (numberCompare != 0)
                {
                    return numberCompare;
                }
                continue;
            }
            int charCompare = string.Compare(leftText, leftIndex, rightText, rightIndex, 1,
                CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth);
            if (charCompare != 0)
            {
                return charCompare;
            }
            leftIndex++;
            rightIndex++;
        }
        return (leftText.Length - leftIndex).CompareTo(rightText.Length - rightIndex);
    }

    /// <summary>判断一行是否匹配全部搜索词；以空白分隔的关键词之间为“且”关系。</summary>
    /// <param name="query">搜索文本；空白表示不过滤。</param>
    /// <param name="fields">该行可搜索的字段（名称、PID、路径、命令行等）。</param>
    /// <returns>全部关键词都能在任一字段中找到时为 true。</returns>
    public static bool MatchesAll(string? query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }
        string[] terms = query.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int termIndex = 0; termIndex < terms.Length; termIndex++)
        {
            bool found = false;
            for (int fieldIndex = 0; fieldIndex < fields.Length; fieldIndex++)
            {
                string field = fields[fieldIndex] ?? string.Empty;
                if (field.IndexOf(terms[termIndex], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>把多行文本拼接成便于复制的制表符分隔内容，字段中的换行与制表符替换为空格。</summary>
    /// <param name="rows">要复制的行。</param>
    /// <returns>可直接粘贴到表格软件的文本。</returns>
    public static string ToTabSeparated(IEnumerable<IReadOnlyList<string>> rows)
    {
        if (rows == null)
        {
            return string.Empty;
        }
        StringBuilder builder = new StringBuilder();
        foreach (IReadOnlyList<string> row in rows)
        {
            for (int column = 0; column < row.Count; column++)
            {
                if (column > 0)
                {
                    builder.Append('\t');
                }
                string value = (row[column] ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                builder.Append(value);
            }
            builder.AppendLine();
        }
        return builder.ToString();
    }
}
