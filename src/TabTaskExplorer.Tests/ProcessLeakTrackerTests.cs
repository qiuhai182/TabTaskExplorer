using System;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>句柄、GDI 与 USER 持续增长提示的时间序列测试，全部使用虚拟时间。</summary>
public class ProcessLeakTrackerTests
{
    private static readonly DateTime BaseTime = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ProcessStartTime = BaseTime.AddHours(-1);

    [Fact]
    public void 十分钟内单次高峰后回落不报警()
    {
        ProcessLeakTracker tracker = new ProcessLeakTracker(
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromHours(1));

        for (int minute = 0; minute <= 10; minute++)
        {
            int handleCount = 2000;
            if (minute == 5)
            {
                handleCount = 20000;
            }

            ProcessInfo process = CreateProcess(handleCount, ProcessStartTime);
            tracker.Observe(BaseTime.AddMinutes(minute), new ProcessInfo[] { process });
        }

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 达到最小跨度且五段持续增长才报警()
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 2000, 2300, 2600, 2900, 3200, 3500 };

        for (int index = 0; index < counts.Length; index++)
        {
            ProcessInfo process = CreateProcess(counts[index], ProcessStartTime);
            tracker.Observe(BaseTime.AddSeconds(index), new ProcessInfo[] { process });

            if (index < counts.Length - 1)
            {
                Assert.Empty(tracker.Findings);
            }
        }

        ProcessLeakFinding finding = Assert.Single(tracker.Findings);
        Assert.Equal(ProcessLeakKind.Handles, finding.Kind);
        Assert.Equal(42, finding.ProcessId);
        Assert.Equal(ProcessStartTime, finding.StartTime);
        Assert.Equal("leak.exe", finding.Name);
        Assert.Equal(@"C:\Tests\leak.exe", finding.ExecutablePath);
        Assert.Equal(3500, finding.Count);
        Assert.Equal(1200, finding.Growth);
        Assert.Equal(TimeSpan.FromSeconds(5), finding.ObservationSpan);
        Assert.Equal(BaseTime.AddSeconds(5), finding.Since);
        Assert.Contains("句柄数", finding.Description);
        Assert.Contains("3500", finding.Description);
        Assert.Contains("1200", finding.Description);
        Assert.Contains("分钟", finding.Description);
    }

    [Fact]
    public void 五段最小值回落时不报警()
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 2000, 3000, 2400, 4000, 5000, 6000 };

        RecordHandleCounts(tracker, counts);

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 末段相对首段增长未达阈值时不报警()
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 4000, 4100, 4200, 4300, 4400, 4500 };

        RecordHandleCounts(tracker, counts);

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 首段最小值较高时使用其一半作为相对增长阈值()
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 10000, 10500, 11000, 11500, 12000, 14500 };

        RecordHandleCounts(tracker, counts);

        // 首段最小值的一半是 5000，末段相对首段仅增长 4500。
        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 非整秒跨度仍按真实时间划分五段()
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 2000, 2300, 2600, 2900, 3200, 3500 };

        for (int index = 0; index < counts.Length - 1; index++)
        {
            ProcessInfo process = CreateProcess(counts[index], ProcessStartTime);
            tracker.Observe(BaseTime.AddSeconds(index), new ProcessInfo[] { process });
        }

        ProcessInfo lastProcess = CreateProcess(3500, ProcessStartTime);
        tracker.Observe(BaseTime.AddSeconds(5.5), new ProcessInfo[] { lastProcess });

        ProcessLeakFinding finding = Assert.Single(tracker.Findings);
        Assert.Equal(1500, finding.Growth);
    }

    [Fact]
    public void 观察区间缺少完整时间段时不报警()
    {
        ProcessLeakTracker tracker = CreateTracker();
        DateTime[] times = new DateTime[]
        {
            BaseTime,
            BaseTime.AddSeconds(1),
            BaseTime.AddSeconds(2),
            BaseTime.AddSeconds(5)
        };
        int[] counts = new int[] { 2000, 2500, 3000, 5000 };

        for (int index = 0; index < times.Length; index++)
        {
            ProcessInfo process = CreateProcess(counts[index], ProcessStartTime);
            tracker.Observe(times[index], new ProcessInfo[] { process });
        }

        // 时间跨度已达到五秒，但第四段没有样本，不能用其他段的增长代替。
        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 进程消失后立即移除提示并在重现时重建基线()
    {
        ProcessLeakTracker tracker = CreateTracker();
        RecordGrowingHandles(tracker);
        Assert.Single(tracker.Findings);

        tracker.Observe(BaseTime.AddSeconds(5.5), Array.Empty<ProcessInfo>());
        Assert.Empty(tracker.Findings);

        ProcessInfo reappeared = CreateProcess(3500, ProcessStartTime);
        tracker.Observe(BaseTime.AddSeconds(6), new ProcessInfo[] { reappeared });

        // 如果旧序列未清理，第六秒仍可能满足增长条件；单点新基线必须重新观察。
        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 同PID启动时间变化后不继承旧序列()
    {
        ProcessLeakTracker tracker = CreateTracker();
        RecordGrowingHandles(tracker);
        Assert.Single(tracker.Findings);

        DateTime newStartTime = ProcessStartTime.AddMinutes(20);
        ProcessInfo replacement = CreateProcess(3500, newStartTime);
        tracker.Observe(BaseTime.AddSeconds(6), new ProcessInfo[] { replacement });

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 启动时间未知时不继承旧序列()
    {
        ProcessLeakTracker tracker = CreateTracker();
        RecordGrowingHandles(tracker);
        Assert.Single(tracker.Findings);

        ProcessInfo unknownStart = CreateProcess(3500, null);
        tracker.Observe(BaseTime.AddSeconds(6), new ProcessInfo[] { unknownStart });

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 时钟回拨后清空旧序列和提示()
    {
        ProcessLeakTracker tracker = CreateTracker();
        RecordGrowingHandles(tracker);
        Assert.Single(tracker.Findings);

        ProcessInfo process = CreateProcess(3500, ProcessStartTime);
        tracker.Observe(BaseTime.AddSeconds(4), new ProcessInfo[] { process });

        Assert.Empty(tracker.Findings);
    }

    [Fact]
    public void 未知GDI计数不参与判定且不产生零值提示()
    {
        ProcessLeakTracker tracker = CreateTracker();

        for (int second = 0; second <= 5; second++)
        {
            ProcessInfo process = CreateProcess(0, ProcessStartTime, null, null);
            tracker.Observe(BaseTime.AddSeconds(second), new ProcessInfo[] { process });
        }

        Assert.Empty(tracker.Findings);
    }

    [Theory]
    [InlineData(ProcessLeakKind.GdiObjects)]
    [InlineData(ProcessLeakKind.UserObjects)]
    public void GDI与USER对象分别按自身阈值报警并使用中文指标名(ProcessLeakKind kind)
    {
        ProcessLeakTracker tracker = CreateTracker();
        int[] counts = new int[] { 100, 150, 200, 250, 300, 350 };

        for (int index = 0; index < counts.Length; index++)
        {
            int? gdiCount = null;
            int? userCount = null;
            if (kind == ProcessLeakKind.GdiObjects)
            {
                gdiCount = counts[index];
            }
            else
            {
                userCount = counts[index];
            }

            ProcessInfo process = CreateProcess(0, ProcessStartTime, gdiCount, userCount);
            tracker.Observe(BaseTime.AddSeconds(index), new ProcessInfo[] { process });
        }

        ProcessLeakFinding finding = Assert.Single(tracker.Findings);
        Assert.Equal(kind, finding.Kind);
        Assert.Equal(350, finding.Count);
        Assert.Equal(200, finding.Growth);
        if (kind == ProcessLeakKind.GdiObjects)
        {
            Assert.Contains("GDI 对象数", finding.Description);
        }
        else
        {
            Assert.Contains("USER 对象数", finding.Description);
        }
        Assert.Contains("350", finding.Description);
        Assert.Contains("200", finding.Description);
    }

    [Fact]
    public void Clear清空提示并允许重新建立基线()
    {
        ProcessLeakTracker tracker = CreateTracker();
        RecordGrowingHandles(tracker);
        Assert.Single(tracker.Findings);

        tracker.Clear();

        Assert.Empty(tracker.Findings);
        ProcessInfo process = CreateProcess(3500, ProcessStartTime);
        tracker.Observe(BaseTime, new ProcessInfo[] { process });
        Assert.Empty(tracker.Findings);
    }

    private static ProcessLeakTracker CreateTracker()
    {
        return new ProcessLeakTracker(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromHours(1));
    }

    private static void RecordGrowingHandles(ProcessLeakTracker tracker)
    {
        int[] counts = new int[] { 2000, 2300, 2600, 2900, 3200, 3500 };
        RecordHandleCounts(tracker, counts);
    }

    private static void RecordHandleCounts(ProcessLeakTracker tracker, int[] counts)
    {
        for (int index = 0; index < counts.Length; index++)
        {
            ProcessInfo process = CreateProcess(counts[index], ProcessStartTime);
            tracker.Observe(BaseTime.AddSeconds(index), new ProcessInfo[] { process });
        }
    }

    private static ProcessInfo CreateProcess(
        int handleCount,
        DateTime? startTime,
        int? gdiCount = null,
        int? userCount = null)
    {
        ProcessInfo process = new ProcessInfo();
        process.ProcessId = 42;
        process.Name = "leak.exe";
        process.ExecutablePath = @"C:\Tests\leak.exe";
        process.StartTime = startTime;
        process.HandleCount = handleCount;
        process.GdiObjectCount = gdiCount;
        process.UserObjectCount = userCount;
        return process;
    }
}
