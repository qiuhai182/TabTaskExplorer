using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using TabTaskExplorer.Kernel.Storage;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>Argus 吸收合并的共享基础策略测试：单位、速率、搜索、CSV、进程身份与备注存储。</summary>
public class TaskManagerFoundationTests
{
    [Theory]
    [InlineData(25d, 100d, 25d)]
    [InlineData(150d, 100d, 100d)]
    [InlineData(-1d, 100d, 0d)]
    [InlineData(1d, 0d, null)]
    public void 百分比计算限制范围并对未知总量返回空(double used, double total, double? expected)
    {
        double? actual = TaskManagerFormat.Percent(used, total);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void 速率差分处理正常增量与计数重置()
    {
        Assert.Equal(1024, TaskManagerFormat.RatePerSecond(2048, 1024, 1));
        Assert.Null(TaskManagerFormat.RatePerSecond(100, 200, 1));
        Assert.Null(TaskManagerFormat.RatePerSecond(200, 100, 0));
        Assert.Null(TaskManagerFormat.RatePerSecond(200, -1, 1));
    }

    [Fact]
    public void 字节与速率格式使用一致的1024进制和未知占位()
    {
        Assert.Equal("1 KB", TaskManagerFormat.Bytes(1024));
        Assert.Equal("1.5 MB", TaskManagerFormat.Bytes(1572864));
        Assert.Equal("—", TaskManagerFormat.Bytes(null));
        Assert.Equal("1 KB/s", TaskManagerFormat.Rate(1024));
        Assert.Equal("—", TaskManagerFormat.Rate(null));
    }

    [Fact]
    public void 自然排序让数字按大小而不是逐字符比较()
    {
        Assert.True(ListTextPolicy.NaturalCompare("process2.exe", "process10.exe") < 0);
        Assert.True(ListTextPolicy.NaturalCompare("Chrome.EXE", "chrome.exe") == 0);
        Assert.True(ListTextPolicy.NaturalCompare("10", "2") > 0);
    }

    [Fact]
    public void 多关键词搜索要求全部命中且可搜索PID与路径()
    {
        string[] fields = new string[] { "chrome.exe", "1234", @"C:\Program Files\Google\Chrome" };
        Assert.True(ListTextPolicy.MatchesAll("chrome 1234", fields));
        Assert.False(ListTextPolicy.MatchesAll("chrome 9999", fields));
        Assert.True(ListTextPolicy.MatchesAll(null, fields));
    }

    [Fact]
    public void 进程身份在启动时间不一致时拒绝匹配()
    {
        DateTime start = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        ProcessInstanceIdentity identity = new ProcessInstanceIdentity { ProcessId = 100, StartTimeUtc = start };
        ProcessInfo same = new ProcessInfo { ProcessId = 100, StartTime = start.ToLocalTime() };
        ProcessInfo reused = new ProcessInfo { ProcessId = 100, StartTime = start.AddMinutes(5).ToLocalTime() };
        Assert.True(identity.CanVerify);
        Assert.True(identity.Matches(same));
        Assert.False(identity.Matches(reused));
        Assert.False(identity.Matches(new ProcessInfo { ProcessId = 101, StartTime = start }));
    }

    [Fact]
    public void CSV包含BOM并转义逗号引号与公式开头()
    {
        List<string> header = new List<string> { "名称", "命令行" };
        List<IReadOnlyList<string>> rows = new List<IReadOnlyList<string>>
        {
            new List<string> { "=calc.exe", "\"C:\\Program Files\\a,b.exe\"" }
        };
        string csv = TaskListCsv.Build(header, rows);
        Assert.Equal('\uFEFF', csv[0]);
        Assert.Contains("'=calc.exe", csv);
        Assert.Contains("\"\"\"C:\\Program Files\\a,b.exe\"\"\"", csv);
        Assert.Contains("名称,命令行", csv);
    }

    [Fact]
    public void CSV文件名清理非法字符并包含时间与行数()
    {
        string name = TaskListCsv.BuildFileName("进程/列表", 12, new DateTime(2026, 12, 10, 9, 8, 7));
        Assert.Equal("TabTaskExplorer-进程_列表-20261210_090807-12行.csv", name);
        Assert.Equal(-1, name.IndexOf('/'));
    }

    [Fact]
    public void 备注置顶保存后可读取且损坏文件返回空()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tte-annotation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "annotations.json");
        try
        {
            ListAnnotationStore store = new ListAnnotationStore(file);
            store.Save(new List<ListAnnotation>
            {
                new ListAnnotation { Key = "service:Spooler", Note = "打印服务", IsPinned = true }
            });
            ListAnnotation[] loaded = store.Load();
            Assert.Single(loaded);
            Assert.Equal("打印服务", loaded[0].Note);
            Assert.True(loaded[0].IsPinned);
            File.WriteAllText(file, "{损坏", Encoding.UTF8);
            Assert.Empty(store.Load());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void 多选支持控制键区间与不可见清理()
    {
        MultiSelectionSet<int> selection = new MultiSelectionSet<int>();
        int[] visible = new int[] { 1, 2, 3, 4, 5 };
        selection.Click(visible, 1, false, false);
        selection.Click(visible, 3, false, true);
        Assert.Equal(new int[] { 2, 3, 4 }, selection.GetSelected());
        selection.Click(visible, 2, true, false);
        Assert.False(selection.Contains(3));
        Assert.True(selection.Contains(4));
        selection.SelectAll(visible);
        Assert.Equal(5, selection.Count);
        selection.PruneToVisible(new HashSet<int> { 1, 2, 3 });
        Assert.Equal(3, selection.Count);
        Assert.False(selection.Contains(5));
        selection.Clear();
        Assert.Equal(0, selection.Count);
    }

    [Fact]
    public void 列偏好保存后补齐新增列并移除未知列()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tte-column-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            TableColumnPreferenceStore store = new TableColumnPreferenceStore(directory);
            store.Save(new TableColumnPreference
            {
                TableKey = "process",
                Order = new List<string> { "Name", "OldColumn" },
                Hidden = new List<string> { "Memory", "OldColumn" }
            }, new string[] { "Name", "Cpu", "Memory" });
            TableColumnPreference? loaded = store.Load("process", new string[] { "Name", "Cpu", "Memory", "Disk" });
            Assert.NotNull(loaded);
            Assert.Equal(new string[] { "Name", "Cpu", "Memory", "Disk" }, loaded!.Order);
            Assert.Equal(new string[] { "Memory" }, loaded.Hidden);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void 进程实例核对拒绝未知启动时间与编号复用()
    {
        DateTime start = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Local);
        ProcessInfo current = new ProcessInfo { ProcessId = 10, StartTime = start };
        Assert.Null(ProcessInstanceGuard.Verify(current, 10, start, true));
        Assert.NotNull(ProcessInstanceGuard.Verify(current, 10, start.AddSeconds(1), true));
        Assert.NotNull(ProcessInstanceGuard.Verify(current, 11, start, true));
        Assert.NotNull(ProcessInstanceGuard.Verify(new ProcessInfo { ProcessId = 10 }, 10, start, true));
        Assert.NotNull(ProcessInstanceGuard.Verify(current, 10, null, true));
        Assert.Null(ProcessInstanceGuard.Verify(new ProcessInfo { ProcessId = 10 }, 10, null, false));
    }

    [Fact]
    public void 结束树收集全部后代且成环不会无限递归()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>
        {
            new ProcessInfo { ProcessId = 1, ParentProcessId = 0 },
            new ProcessInfo { ProcessId = 2, ParentProcessId = 1 },
            new ProcessInfo { ProcessId = 3, ParentProcessId = 2 },
            new ProcessInfo { ProcessId = 4, ParentProcessId = 1 },
            new ProcessInfo { ProcessId = 5, ParentProcessId = 99 }
        };
        IReadOnlyList<int> ids = ProcessTreeRules.CollectWithDescendants(processes, 1);
        Assert.Equal(4, ids.Count);
        Assert.Contains(1, ids);
        Assert.Contains(2, ids);
        Assert.Contains(3, ids);
        Assert.Contains(4, ids);
        Assert.DoesNotContain(5, ids);
        Assert.Empty(ProcessTreeRules.CollectWithDescendants(processes, 404));
    }

    [Fact]
    public void 进程搜索保留祖先且系统进程筛选生效()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>
        {
            new ProcessInfo { ProcessId = 1, ParentProcessId = 0, Name = "parent", ExecutablePath = @"D:\Apps\parent.exe" },
            new ProcessInfo { ProcessId = 2, ParentProcessId = 1, Name = "chrome-child", ExecutablePath = @"D:\Apps\child.exe" },
            new ProcessInfo { ProcessId = 3, ParentProcessId = 1, Name = "other", ExecutablePath = @"D:\Apps\other.exe" },
            new ProcessInfo { ProcessId = 4, ParentProcessId = 0, Name = "svchost", ExecutablePath = @"C:\Windows\System32\svchost.exe" }
        };
        IReadOnlyList<ProcessInfo> matched = ProcessListFilter.Apply(processes, "chrome", false, @"C:\Windows");
        Assert.Equal(2, matched.Count);
        Assert.Contains(matched, delegate(ProcessInfo item) { return item.ProcessId == 1; });
        Assert.Contains(matched, delegate(ProcessInfo item) { return item.ProcessId == 2; });
        IReadOnlyList<ProcessInfo> withoutSystem = ProcessListFilter.Apply(processes, "", true, @"C:\Windows");
        Assert.Equal(3, withoutSystem.Count);
        Assert.DoesNotContain(withoutSystem, delegate(ProcessInfo item) { return item.ProcessId == 4; });
    }

    [Fact]
    public void 千级进程筛选只保留匹配项且不会丢失()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>();
        for (int id = 1; id <= 1500; id++)
        {
            processes.Add(new ProcessInfo
            {
                ProcessId = id,
                ParentProcessId = 0,
                Name = id == 1234 ? "needle.exe" : "process" + id + ".exe",
                ExecutablePath = @"D:\Apps\process.exe"
            });
        }
        IReadOnlyList<ProcessInfo> result = ProcessListFilter.Apply(processes, "needle", false, "");
        Assert.Single(result);
        Assert.Equal(1234, result[0].ProcessId);
    }

    [Fact]
    public void 应用分组合并同路径进程但不合并同名不同目录()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>
        {
            new ProcessInfo { ProcessId = 1, Name = "app", ExecutablePath = @"D:\A\app.exe", MemoryBytes = 100 },
            new ProcessInfo { ProcessId = 2, Name = "app", ExecutablePath = @"D:\A\app.exe", MemoryBytes = 200 },
            new ProcessInfo { ProcessId = 3, Name = "app", ExecutablePath = @"D:\B\app.exe", MemoryBytes = 300 }
        };
        Dictionary<int, double> cpu = new Dictionary<int, double> { { 1, 2 }, { 2, 3 }, { 3, 4 } };
        IReadOnlyList<ProcessAppGroup> groups = ProcessAppGrouping.Build(processes, cpu);
        Assert.Equal(2, groups.Count);
        ProcessAppGroup first = groups[0].Processes.Count == 2 ? groups[0] : groups[1];
        Assert.Equal(300, first.MemoryBytes);
        Assert.Equal(5, first.CpuPercent);
    }

    [Fact]
    public void 进程复制按字段输出且换行不会破坏多行结构()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>
        {
            new ProcessInfo { ProcessId = 12, Name = "demo.exe", Description = "演示", CommandLine = "demo.exe\r\n--safe" }
        };
        Assert.Equal("演示", ProcessCopyPolicy.Build(processes, ProcessCopyField.Name));
        Assert.Equal("12", ProcessCopyPolicy.Build(processes, ProcessCopyField.ProcessId));
        Assert.Contains("demo.exe --safe", ProcessCopyPolicy.Build(processes, ProcessCopyField.CommandLine));
        Assert.Contains("进程编号=12", ProcessCopyPolicy.Build(processes, ProcessCopyField.Details));
    }

    [Fact]
    public void 进程树折叠只生成可见行且展开后恢复后代()
    {
        List<ProcessInfo> processes = new List<ProcessInfo>();
        processes.Add(new ProcessInfo { ProcessId = 1, ParentProcessId = 0, Name = "root" });
        for (int id = 2; id <= 1500; id++)
        {
            processes.Add(new ProcessInfo { ProcessId = id, ParentProcessId = id == 2 ? 1 : 2, Name = "child" + id });
        }
        IReadOnlyList<ProcessTreeRow> allRows = ProcessTreeBuilder.Build(processes);
        Assert.Equal(1500, allRows.Count);
        IReadOnlyList<ProcessTreeRow> collapsed = ProcessTreeBuilder.FilterVisibleRows(allRows, new HashSet<int>());
        Assert.Single(collapsed);
        Assert.Equal(1, collapsed[0].Process.ProcessId);
        IReadOnlyList<ProcessTreeRow> rootExpanded = ProcessTreeBuilder.FilterVisibleRows(
            allRows, new HashSet<int> { 1 });
        Assert.Equal(2, rootExpanded.Count);
        IReadOnlyList<ProcessTreeRow> allExpanded = ProcessTreeBuilder.FilterVisibleRows(
            allRows, new HashSet<int> { 1, 2 });
        Assert.Equal(1500, allExpanded.Count);
    }

    [Fact]
    public void 泄漏忽略规则按路径优先且可持久化恢复()
    {
        ProcessInfo process = new ProcessInfo
        {
            ProcessId = 12,
            Name = "demo.exe",
            ExecutablePath = @"D:\Apps\demo.exe"
        };
        string key = ProcessLeakIgnorePolicy.GetKey(process);
        Assert.Equal("path:D:\\Apps\\demo.exe", key);
        HashSet<string> ignored = ProcessLeakIgnorePolicy.Parse(new string[] { key });
        ProcessLeakFinding finding = new ProcessLeakFinding
        {
            Name = process.Name,
            ExecutablePath = process.ExecutablePath
        };
        Assert.True(ProcessLeakIgnorePolicy.IsIgnored(finding, ignored));
        finding.ExecutablePath = @"D:\Other\demo.exe";
        Assert.False(ProcessLeakIgnorePolicy.IsIgnored(finding, ignored));

        string directory = Path.Combine(Path.GetTempPath(), "tte-leak-ignore-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            ListAnnotationStore store = new ListAnnotationStore(Path.Combine(directory, "annotations.json"));
            store.Save(new List<ListAnnotation>
            {
                new ListAnnotation { Key = "leak:" + key, Note = "忽略资源泄漏提示" },
                new ListAnnotation { Key = "service:Spooler", Note = "保留其他页面备注" }
            });
            List<ListAnnotation> loaded = new List<ListAnnotation>(store.Load());
            Assert.Equal(2, loaded.Count);
            Assert.Contains(loaded, delegate(ListAnnotation item) { return item.Key == "service:Spooler"; });
            ListAnnotation leakAnnotation = loaded.Find(delegate(ListAnnotation item)
            {
                return item.Key.StartsWith("leak:", StringComparison.Ordinal);
            }) ?? throw new InvalidOperationException("未读取到泄漏忽略规则");
            HashSet<string> restored = ProcessLeakIgnorePolicy.Parse(new string[] { leakAnnotation.Key.Substring(5) });
            finding.ExecutablePath = process.ExecutablePath;
            Assert.True(ProcessLeakIgnorePolicy.IsIgnored(finding, restored));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void 进程列偏好固定名称列并规范化顺序()
    {
        Assert.Equal(12, ProcessTableColumns.All.Length);
        Assert.Equal(70, ProcessTableColumns.GetDefaultWidth("Cpu"));
        Assert.True(ProcessTableColumns.IsValid("CommandLine"));
        Assert.False(ProcessTableColumns.IsValid("Unknown"));
    }

    [Fact]
    public void 进程分组优先窗口其次系统目录()
    {
        string windows = @"C:\Windows";
        Assert.Equal(ProcessListGroup.Applications,
            ProcessListGrouping.Classify(@"D:\Apps\app.exe", "应用窗口", windows));
        Assert.Equal(ProcessListGroup.Windows,
            ProcessListGrouping.Classify(@"C:\Windows\System32\svchost.exe", "", windows));
        Assert.Equal(ProcessListGroup.Background,
            ProcessListGrouping.Classify(@"D:\Apps\helper.exe", "", windows));
    }
}
