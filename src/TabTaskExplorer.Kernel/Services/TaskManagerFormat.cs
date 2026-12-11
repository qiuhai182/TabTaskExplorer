using System;
using System.Globalization;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 任务管理器统一的数值计算与显示格式：所有单位换算集中在内核，
/// 桌面端与网页端使用同一套结果，避免同一读数在两端出现不同量纲。
/// 未知值使用 null 或可空类型传递，界面显示破折号，不得把“未采集到”当成 0。
/// </summary>
public static class TaskManagerFormat
{
    /// <summary>速率单位采用 1024 进制；网络速率按字节/秒换算后显示。</summary>
    private static readonly string[] ByteUnits = new string[] { "B", "KB", "MB", "GB", "TB", "PB" };

    /// <summary>计算百分比；总量未知或非正数时返回 null，结果限制在 0 到 100。</summary>
    /// <param name="used">已使用量。</param>
    /// <param name="total">总量。</param>
    /// <returns>百分比；无法计算时为 null。</returns>
    public static double? Percent(double used, double total)
    {
        if (double.IsNaN(used) || double.IsNaN(total) || total <= 0 || double.IsInfinity(used) || double.IsInfinity(total))
        {
            return null;
        }
        double value = used * 100.0 / total;
        if (value < 0)
        {
            return 0;
        }
        if (value > 100)
        {
            return 100;
        }
        return value;
    }

    /// <summary>由两次累计计数计算速率；计数重置、时间间隔非法或上一次未知时返回 null。</summary>
    /// <param name="current">本次累计值。</param>
    /// <param name="previous">上次累计值；负数表示未知。</param>
    /// <param name="elapsedSeconds">两次采样间隔（秒）。</param>
    /// <returns>每秒增量；无法计算时为 null。</returns>
    public static double? RatePerSecond(long current, long previous, double elapsedSeconds)
    {
        if (previous < 0 || current < previous || elapsedSeconds <= 0 || double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds))
        {
            return null;
        }
        return (current - previous) / elapsedSeconds;
    }

    /// <summary>把字节数格式化为保留两位以内有效小数的容量文本。</summary>
    /// <param name="bytes">字节数；null 表示未知。</param>
    /// <returns>例如 1.25 GB；未知时为“—”。</returns>
    public static string Bytes(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0)
        {
            return "—";
        }
        double value = bytes.Value;
        int unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value = value / 1024.0;
            unit++;
        }
        return Number(value) + " " + ByteUnits[unit];
    }

    /// <summary>把字节/秒格式化为速率文本。</summary>
    /// <param name="bytesPerSecond">每秒字节数；null 表示未知。</param>
    /// <returns>例如 860 KB/s；未知时为“—”。</returns>
    public static string Rate(double? bytesPerSecond)
    {
        if (!bytesPerSecond.HasValue || bytesPerSecond.Value < 0 || double.IsNaN(bytesPerSecond.Value) || double.IsInfinity(bytesPerSecond.Value))
        {
            return "—";
        }
        double value = bytesPerSecond.Value;
        int unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value = value / 1024.0;
            unit++;
        }
        return Number(value) + " " + ByteUnits[unit] + "/s";
    }

    /// <summary>格式化百分比，保留一位小数。</summary>
    /// <param name="percent">0 到 100 的百分比；null 表示未知。</param>
    /// <returns>例如 12.5%；未知时为“—”。</returns>
    public static string PercentText(double? percent)
    {
        if (!percent.HasValue || double.IsNaN(percent.Value) || double.IsInfinity(percent.Value))
        {
            return "—";
        }
        return percent.Value.ToString("0.0", CultureInfo.CurrentCulture) + "%";
    }

    /// <summary>格式化整数计数；未知或负数返回“—”。</summary>
    /// <param name="count">数量。</param>
    /// <returns>带千位分隔符的数量。</returns>
    public static string Count(long? count)
    {
        if (!count.HasValue || count.Value < 0)
        {
            return "—";
        }
        return count.Value.ToString("N0", CultureInfo.CurrentCulture);
    }

    /// <summary>把运行时长格式化为“天 + 小时:分钟:秒”。</summary>
    /// <param name="duration">时长；null 表示未知。</param>
    /// <returns>可读时长。</returns>
    public static string Duration(TimeSpan? duration)
    {
        if (!duration.HasValue || duration.Value < TimeSpan.Zero)
        {
            return "—";
        }
        TimeSpan value = duration.Value;
        if (value.TotalDays >= 1)
        {
            return ((int)value.TotalDays).ToString(CultureInfo.CurrentCulture) + " 天 "
                + value.Hours.ToString("00", CultureInfo.CurrentCulture) + ":"
                + value.Minutes.ToString("00", CultureInfo.CurrentCulture) + ":"
                + value.Seconds.ToString("00", CultureInfo.CurrentCulture);
        }
        return value.Hours.ToString("00", CultureInfo.CurrentCulture) + ":"
            + value.Minutes.ToString("00", CultureInfo.CurrentCulture) + ":"
            + value.Seconds.ToString("00", CultureInfo.CurrentCulture);
    }

    /// <summary>统一的小数显示：整数不显示小数点，非整数最多保留两位。</summary>
    /// <param name="value">数值。</param>
    /// <returns>格式化文本。</returns>
    private static string Number(double value)
    {
        if (value >= 100)
        {
            return value.ToString("0", CultureInfo.CurrentCulture);
        }
        if (value >= 10)
        {
            return value.ToString("0.#", CultureInfo.CurrentCulture);
        }
        return value.ToString("0.##", CultureInfo.CurrentCulture);
    }
}
