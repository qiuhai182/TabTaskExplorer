using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>可检测的进程资源泄漏指标。</summary>
public enum ProcessLeakKind
{
    /// <summary>进程句柄数。</summary>
    Handles,

    /// <summary>GDI 对象数。</summary>
    GdiObjects,

    /// <summary>USER 对象数。</summary>
    UserObjects
}

/// <summary>
/// 进程资源持续增长提示。计数未知时不会生成提示，也不会用 0 代替。
/// </summary>
public sealed class ProcessLeakFinding
{
    /// <summary>泄漏指标类型。</summary>
    public ProcessLeakKind Kind { get; set; }

    /// <summary>进程编号。</summary>
    public int ProcessId { get; set; }

    /// <summary>进程启动时间；用于区分同一编号的不同实例。</summary>
    public DateTime? StartTime { get; set; }

    /// <summary>进程名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>可执行文件完整路径；读取失败时为空字符串。</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>本轮记录的当前资源数量。</summary>
    public long Count { get; set; }

    /// <summary>末段最小值相对首段最小值的增长量。</summary>
    public long Growth { get; set; }

    /// <summary>当前保留样本覆盖的观察时间跨度。</summary>
    public TimeSpan ObservationSpan { get; set; }

    /// <summary>本实例首次出现该提示的采样时间。</summary>
    public DateTime Since { get; set; }

    /// <summary>包含指标名、当前数、增长量和观察分钟数的中文说明。</summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// 基于 PID 与启动时间跟踪句柄、GDI 和 USER 对象的持续增长。
/// 只有观察跨度达到要求、五个时间段的最小值不下降且末段增长达到阈值时才提示；
/// 单次高峰后回落不会形成泄漏提示。进程消失、编号复用或时钟回拨会清理旧基线。
/// </summary>
public sealed class ProcessLeakTracker
{
    private const int SegmentCount = 5;
    private const int HandleMinimum = 1000;
    private const int GuiObjectMinimum = 100;

    private readonly TimeSpan recordInterval;
    private readonly TimeSpan minimumObservationSpan;
    private readonly TimeSpan retentionSpan;
    private readonly Dictionary<int, ProcessState> instances = new Dictionary<int, ProcessState>();
    private readonly List<ProcessLeakFinding> findings = new List<ProcessLeakFinding>();
    private readonly ReadOnlyCollection<ProcessLeakFinding> findingsView;
    private DateTime? lastRecordedTime;
    private DateTime? lastObservationTime;

    /// <summary>
    /// 创建默认跟踪器：每 30 秒记录一次，至少观察 10 分钟，样本保留 1 小时。
    /// </summary>
    public ProcessLeakTracker()
        : this(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1))
    {
    }

    /// <summary>
    /// 创建可压缩时间参数的跟踪器，主要用于单元测试。
    /// </summary>
    /// <param name="recordInterval">两次样本记录之间的最小间隔。</param>
    /// <param name="minimumObservationSpan">触发提示所需的最小观察跨度。</param>
    /// <param name="retentionSpan">历史样本保留时长。</param>
    public ProcessLeakTracker(TimeSpan recordInterval, TimeSpan minimumObservationSpan, TimeSpan retentionSpan)
    {
        if (recordInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(recordInterval), "记录间隔必须大于零。");
        }
        if (minimumObservationSpan <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumObservationSpan), "最小观察跨度必须大于零。");
        }
        if (retentionSpan <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionSpan), "样本保留时长必须大于零。");
        }

        this.recordInterval = recordInterval;
        this.minimumObservationSpan = minimumObservationSpan;
        this.retentionSpan = retentionSpan;
        this.findingsView = new ReadOnlyCollection<ProcessLeakFinding>(this.findings);
    }

    /// <summary>当前仍存活进程的泄漏提示；列表只读，内容随观察更新。</summary>
    public IReadOnlyList<ProcessLeakFinding> Findings
    {
        get { return this.findingsView; }
    }

    /// <summary>清空全部进程序列、提示和采样时钟，下一次观察重新建立基线。</summary>
    public void Clear()
    {
        this.instances.Clear();
        this.findings.Clear();
        this.lastRecordedTime = null;
        this.lastObservationTime = null;
    }

    /// <summary>
    /// 接收一轮进程快照。未到记录间隔时只同步进程存亡和已有提示的当前值；
    /// 到达记录间隔时追加样本并重新判定。
    /// </summary>
    /// <param name="now">本次采样时间；应使用同一时间基准。</param>
    /// <param name="processes">当前进程列表。</param>
    public void Observe(DateTime now, IReadOnlyList<ProcessInfo> processes)
    {
        if (processes == null)
        {
            throw new ArgumentNullException(nameof(processes));
        }

        if (this.lastObservationTime.HasValue && now < this.lastObservationTime.Value)
        {
            // 时钟回拨后旧时间序列不再可信，连同提示一起重建。
            this.Clear();
        }
        this.lastObservationTime = now;

        this.RemoveEndedOrReusedInstances(processes);

        bool recordDue = !this.lastRecordedTime.HasValue
            || now - this.lastRecordedTime.Value >= this.recordInterval;
        if (!recordDue)
        {
            this.FollowFindings(processes);
            return;
        }

        this.RecordSamples(now, processes);
        this.lastRecordedTime = now;
    }

    /// <summary>删除已退出进程的序列；启动时间未知或发生变化时不继承旧实例。</summary>
    private void RemoveEndedOrReusedInstances(IReadOnlyList<ProcessInfo> processes)
    {
        HashSet<int> liveProcessIds = new HashSet<int>();
        foreach (ProcessInfo process in processes)
        {
            liveProcessIds.Add(process.ProcessId);

            ProcessState? state;
            if (!process.StartTime.HasValue)
            {
                // 无法确认编号是否仍属于原进程，宁可重建基线，也不把新进程接入旧序列。
                this.instances.Remove(process.ProcessId);
            }
            else if (this.instances.TryGetValue(process.ProcessId, out state)
                && !SameStartTime(state.StartTime, process.StartTime))
            {
                this.instances.Remove(process.ProcessId);
            }
        }

        List<int> endedProcessIds = new List<int>();
        foreach (KeyValuePair<int, ProcessState> pair in this.instances)
        {
            if (!liveProcessIds.Contains(pair.Key))
            {
                endedProcessIds.Add(pair.Key);
            }
        }
        foreach (int processId in endedProcessIds)
        {
            this.instances.Remove(processId);
        }
    }

    /// <summary>在两次记录之间移除已消失或已换实例的提示，并刷新可读的当前值。</summary>
    private void FollowFindings(IReadOnlyList<ProcessInfo> processes)
    {
        Dictionary<int, ProcessInfo> currentById = new Dictionary<int, ProcessInfo>();
        foreach (ProcessInfo process in processes)
        {
            currentById[process.ProcessId] = process;
        }

        for (int index = this.findings.Count - 1; index >= 0; index--)
        {
            ProcessLeakFinding finding = this.findings[index];
            ProcessInfo? process;
            if (!currentById.TryGetValue(finding.ProcessId, out process)
                || !process.StartTime.HasValue
                || !SameStartTime(finding.StartTime, process.StartTime))
            {
                this.findings.RemoveAt(index);
                continue;
            }

            long? count = GetMetricCount(process, finding.Kind);
            if (!count.HasValue || count.Value < GetMinimumCount(finding.Kind))
            {
                ProcessState? state;
                if (this.instances.TryGetValue(finding.ProcessId, out state))
                {
                    GetSeries(state, finding.Kind).FindingSince = null;
                }
                this.findings.RemoveAt(index);
                continue;
            }

            finding.StartTime = process.StartTime;
            finding.Name = process.Name;
            finding.ExecutablePath = process.ExecutablePath;
            finding.Count = count.Value;
            finding.Description = BuildDescription(finding.Kind, count.Value, finding.Growth, finding.ObservationSpan);
        }
    }

    /// <summary>记录所有已知计数并重建本轮提示；未达条件的序列继续保留。</summary>
    private void RecordSamples(DateTime now, IReadOnlyList<ProcessInfo> processes)
    {
        this.findings.Clear();
        HashSet<int> recordedProcessIds = new HashSet<int>();

        foreach (ProcessInfo process in processes)
        {
            if (!process.StartTime.HasValue)
            {
                // 未知启动时间的实例每次观察都从单点基线开始，避免 PID 复用造成误判。
                continue;
            }
            if (!recordedProcessIds.Add(process.ProcessId))
            {
                continue;
            }

            ProcessState? state;
            if (!this.instances.TryGetValue(process.ProcessId, out state))
            {
                state = new ProcessState(process.StartTime.Value);
                this.instances[process.ProcessId] = state;
            }
            state.StartTime = process.StartTime.Value;

            this.ObserveMetric(now, process, state, ProcessLeakKind.Handles,
                GetHandleCount(process), HandleMinimum);
            this.ObserveMetric(now, process, state, ProcessLeakKind.GdiObjects,
                process.GdiObjectCount, GuiObjectMinimum);
            this.ObserveMetric(now, process, state, ProcessLeakKind.UserObjects,
                process.UserObjectCount, GuiObjectMinimum);
        }
    }

    /// <summary>记录一项计数，按五段最小值规则判断并生成或清除提示。</summary>
    private void ObserveMetric(
        DateTime now,
        ProcessInfo process,
        ProcessState state,
        ProcessLeakKind kind,
        long? count,
        long minimumCount)
    {
        MetricSeries series = GetSeries(state, kind);
        if (!count.HasValue)
        {
            series.FindingSince = null;
            return;
        }

        series.Record(now, count.Value, this.retentionSpan);

        long growth;
        if (!series.TryGetGrowth(this.minimumObservationSpan, minimumCount, out growth))
        {
            series.FindingSince = null;
            return;
        }

        if (!series.FindingSince.HasValue)
        {
            series.FindingSince = now;
        }

        TimeSpan span = series.Span;
        ProcessLeakFinding finding = new ProcessLeakFinding();
        finding.Kind = kind;
        finding.ProcessId = process.ProcessId;
        finding.StartTime = process.StartTime;
        finding.Name = process.Name;
        finding.ExecutablePath = process.ExecutablePath;
        finding.Count = count.Value;
        finding.Growth = growth;
        finding.ObservationSpan = span;
        finding.Since = series.FindingSince.Value;
        finding.Description = BuildDescription(kind, count.Value, growth, span);
        this.findings.Add(finding);
    }

    /// <summary>句柄数小于等于 0 时无法区分真实零值和采集失败，统一按未知跳过。</summary>
    private static long? GetHandleCount(ProcessInfo process)
    {
        if (process.HandleCount <= 0)
        {
            return null;
        }
        return process.HandleCount;
    }

    /// <summary>按指标读取可空计数；GDI/USER 的 null 表示未知。</summary>
    private static long? GetMetricCount(ProcessInfo process, ProcessLeakKind kind)
    {
        if (kind == ProcessLeakKind.Handles)
        {
            return GetHandleCount(process);
        }
        if (kind == ProcessLeakKind.GdiObjects)
        {
            return process.GdiObjectCount;
        }
        if (kind == ProcessLeakKind.UserObjects)
        {
            return process.UserObjectCount;
        }
        throw new ArgumentOutOfRangeException(nameof(kind));
    }

    /// <summary>获取指标对应的时间序列。</summary>
    private static MetricSeries GetSeries(ProcessState state, ProcessLeakKind kind)
    {
        if (kind == ProcessLeakKind.Handles)
        {
            return state.Handles;
        }
        if (kind == ProcessLeakKind.GdiObjects)
        {
            return state.GdiObjects;
        }
        if (kind == ProcessLeakKind.UserObjects)
        {
            return state.UserObjects;
        }
        throw new ArgumentOutOfRangeException(nameof(kind));
    }

    /// <summary>句柄与 GUI 对象使用不同的当前值及增长下限。</summary>
    private static long GetMinimumCount(ProcessLeakKind kind)
    {
        if (kind == ProcessLeakKind.Handles)
        {
            return HandleMinimum;
        }
        return GuiObjectMinimum;
    }

    /// <summary>生成确定性的中文说明，分钟数最多保留两位小数。</summary>
    private static string BuildDescription(
        ProcessLeakKind kind,
        long count,
        long growth,
        TimeSpan observationSpan)
    {
        string metricName;
        if (kind == ProcessLeakKind.Handles)
        {
            metricName = "句柄数";
        }
        else if (kind == ProcessLeakKind.GdiObjects)
        {
            metricName = "GDI 对象数";
        }
        else
        {
            metricName = "USER 对象数";
        }

        string minutes = observationSpan.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture);
        return metricName + "持续增长：当前 "
            + count.ToString(CultureInfo.InvariantCulture)
            + "，增长量 " + growth.ToString(CultureInfo.InvariantCulture)
            + "，观察 " + minutes + " 分钟。";
    }

    /// <summary>比较启动时间；未知值绝不视为相同实例。</summary>
    private static bool SameStartTime(DateTime? first, DateTime? second)
    {
        if (!first.HasValue || !second.HasValue)
        {
            return false;
        }
        return ToUniversalTime(first.Value) == ToUniversalTime(second.Value);
    }

    /// <summary>把未标注类型的时间按本地时间解释，避免 Local/Utc 表示同一时刻却被判为复用。</summary>
    private static DateTime ToUniversalTime(DateTime value)
    {
        if (value.Kind == DateTimeKind.Utc)
        {
            return value;
        }
        if (value.Kind == DateTimeKind.Local)
        {
            return value.ToUniversalTime();
        }
        return DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime();
    }

    /// <summary>单个 PID 对应实例的三类计数序列。</summary>
    private sealed class ProcessState
    {
        public ProcessState(DateTime startTime)
        {
            this.StartTime = startTime;
        }

        public DateTime StartTime { get; set; }

        public MetricSeries Handles { get; } = new MetricSeries();

        public MetricSeries GdiObjects { get; } = new MetricSeries();

        public MetricSeries UserObjects { get; } = new MetricSeries();
    }

    /// <summary>按时间保存整数计数，并执行五段最小值判定。</summary>
    private sealed class MetricSeries
    {
        private readonly List<CountPoint> points = new List<CountPoint>();

        public DateTime? FindingSince { get; set; }

        public TimeSpan Span
        {
            get
            {
                if (this.points.Count < 2)
                {
                    return TimeSpan.Zero;
                }
                return TimeSpan.FromTicks(
                    this.points[this.points.Count - 1].Time.Ticks - this.points[0].Time.Ticks);
            }
        }

        /// <summary>剔除超出保留期的点；同一时刻重复记录时替换最后一点。</summary>
        public void Record(DateTime now, long count, TimeSpan retentionSpan)
        {
            DateTime cutoff;
            if (now.Ticks < retentionSpan.Ticks)
            {
                cutoff = DateTime.MinValue;
            }
            else
            {
                cutoff = new DateTime(now.Ticks - retentionSpan.Ticks, now.Kind);
            }

            int firstKeptIndex = 0;
            while (firstKeptIndex < this.points.Count && this.points[firstKeptIndex].Time < cutoff)
            {
                firstKeptIndex++;
            }
            if (firstKeptIndex > 0)
            {
                this.points.RemoveRange(0, firstKeptIndex);
            }

            if (this.points.Count > 0 && this.points[this.points.Count - 1].Time == now)
            {
                CountPoint point = this.points[this.points.Count - 1];
                point.Count = count;
                this.points[this.points.Count - 1] = point;
                return;
            }

            CountPoint newPoint = new CountPoint();
            newPoint.Time = now;
            newPoint.Count = count;
            this.points.Add(newPoint);
        }

        /// <summary>
        /// 要求实际跨度达到最小值、五段均有样本、各段最小值不下降，
        /// 且末段相对首段的增长同时达到绝对值与首段最小值一半的要求。
        /// </summary>
        public bool TryGetGrowth(TimeSpan minimumObservationSpan, long minimumCount, out long growth)
        {
            growth = 0;
            if (this.points.Count == 0)
            {
                return false;
            }

            long firstTicks = this.points[0].Time.Ticks;
            long spanTicks = this.points[this.points.Count - 1].Time.Ticks - firstTicks;
            if (spanTicks < minimumObservationSpan.Ticks)
            {
                return false;
            }

            long currentCount = this.points[this.points.Count - 1].Count;
            if (currentCount < minimumCount)
            {
                return false;
            }

            long[] segmentMinima = new long[SegmentCount];
            bool[] segmentHasValue = new bool[SegmentCount];
            int segmentIndex = 0;

            for (int pointIndex = 0; pointIndex < this.points.Count; pointIndex++)
            {
                long elapsedTicks = this.points[pointIndex].Time.Ticks - firstTicks;
                while (segmentIndex < SegmentCount - 1)
                {
                    long nextBoundary = GetSegmentBoundaryTicks(spanTicks, segmentIndex + 1);
                    if (elapsedTicks < nextBoundary)
                    {
                        break;
                    }
                    segmentIndex++;
                }

                long count = this.points[pointIndex].Count;
                if (!segmentHasValue[segmentIndex] || count < segmentMinima[segmentIndex])
                {
                    segmentMinima[segmentIndex] = count;
                    segmentHasValue[segmentIndex] = true;
                }
            }

            for (int index = 0; index < SegmentCount; index++)
            {
                if (!segmentHasValue[index])
                {
                    return false;
                }
            }

            long firstFloor = segmentMinima[0];
            long previousFloor = firstFloor;
            for (int index = 1; index < SegmentCount; index++)
            {
                if (segmentMinima[index] < previousFloor)
                {
                    return false;
                }
                previousFloor = segmentMinima[index];
            }

            long requiredGrowth = Math.Max(minimumCount, firstFloor / 2);
            long actualGrowth = segmentMinima[SegmentCount - 1] - firstFloor;
            if (actualGrowth < requiredGrowth)
            {
                return false;
            }

            growth = actualGrowth;
            return true;
        }

        /// <summary>用整数运算计算五段边界，并避免先乘大时长造成溢出。</summary>
        private static long GetSegmentBoundaryTicks(long spanTicks, int segment)
        {
            long quotient = spanTicks / SegmentCount;
            long remainder = spanTicks % SegmentCount;

            // 分段采用“时间 < 边界”的左闭右开区间，因此非整数个 tick 的边界要向上取整。
            return quotient * segment
                + (remainder * segment + SegmentCount - 1) / SegmentCount;
        }

        private struct CountPoint
        {
            public DateTime Time;
            public long Count;
        }
    }
}
