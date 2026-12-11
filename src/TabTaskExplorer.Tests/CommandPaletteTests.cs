using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>命令面板的安全表达式、解析、路径拆分与历史持久化测试。</summary>
public class CommandPaletteTests
{
    [Theory]
    [InlineData("1+2*3", 7)]
    [InlineData("(1+2)*3", 9)]
    [InlineData("10-4/2", 8)]
    [InlineData("20%6", 2)]
    [InlineData("-5+8", 3)]
    [InlineData("-(2+3)*4", -20)]
    [InlineData("+-+3", -3)]
    [InlineData("1.5*2", 3)]
    [InlineData(" 12.5 / 2.5 ", 5)]
    [InlineData("2*(3+(4-1))", 12)]
    public void Evaluate_ValidExpressions_ReturnsExpected(string expression, double expected)
    {
        string? error = CommandExpressionEvaluator.TryEvaluate(expression, out double actual);

        Assert.Null(error);
        Assert.Equal(expected, actual, 10);
    }

    [Theory]
    [InlineData("1/0", "除数不能为零")]
    [InlineData("5%0", "取模")]
    [InlineData("1+", "不完整")]
    [InlineData("(1+2", "括号")]
    [InlineData("1+2)", "右括号")]
    [InlineData("2..3", "数字格式")]
    [InlineData(".", "小数格式")]
    [InlineData("1+2;del /q C:\\", "不允许")]
    [InlineData("Process.Start('calc')", "不允许")]
    [InlineData("__import__('os')", "不允许")]
    [InlineData("1\n+2", null)] // 空白允许，换行也属于空白；仅验证不会执行脚本。
    public void Evaluate_InvalidExpressions_ReturnChineseError(string expression, string? expectedFragment)
    {
        string? error = CommandExpressionEvaluator.TryEvaluate(expression, out double actual);

        if (expectedFragment == null)
        {
            Assert.Null(error);
            Assert.Equal(3, actual, 10);
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(expectedFragment, error);
        Assert.Equal(0, actual);
    }

    [Fact]
    public void Evaluate_TooLongOrTooDeep_IsRejected()
    {
        string tooLong = new string('1', CommandExpressionEvaluator.MaxLength + 1);
        string? lengthError = CommandExpressionEvaluator.TryEvaluate(tooLong, out _);
        Assert.Contains("过长", lengthError);

        string tooDeep = new string('(', CommandExpressionEvaluator.MaxNestingDepth + 1)
            + "1" + new string(')', CommandExpressionEvaluator.MaxNestingDepth + 1);
        string? depthError = CommandExpressionEvaluator.TryEvaluate(tooDeep, out _);
        Assert.Contains("嵌套过深", depthError);

        string exactlyDeep = new string('(', CommandExpressionEvaluator.MaxNestingDepth)
            + "1+2" + new string(')', CommandExpressionEvaluator.MaxNestingDepth);
        Assert.Null(CommandExpressionEvaluator.TryEvaluate(exactlyDeep, out double value));
        Assert.Equal(3, value, 10);
    }

    [Fact]
    public void Parse_Expression_DoesNotExecuteAnything()
    {
        CommandParseResult result = CommandParser.Parse("(2+3)*4");

        Assert.Equal(CommandPaletteItemKind.Expression, result.Kind);
        Assert.True(result.IsValid);
        Assert.Equal(20, result.NumericResult);
        Assert.Equal("20", result.ResultText);
    }

    [Fact]
    public void Parse_Kill_OnlyReturnsCandidates_AndDoesNotKill()
    {
        bool matcherCalled = false;
        IReadOnlyList<ProcessInfo> Snapshot(string name)
        {
            matcherCalled = true;
            Assert.Equal("notepad", name);
            return new List<ProcessInfo>
            {
                new ProcessInfo { ProcessId = 101, Name = "notepad", StartTime = new DateTime(2026, 12, 10, 10, 0, 0) },
                new ProcessInfo { ProcessId = 202, Name = "notepad", StartTime = new DateTime(2026, 12, 10, 11, 0, 0) },
            };
        }

        CommandParseResult result = CommandParser.Parse("kill notepad", null, Snapshot);

        Assert.True(matcherCalled);
        Assert.Equal(CommandPaletteItemKind.Process, result.Kind);
        Assert.Equal(2, result.Processes.Count);
        Assert.Equal(101, result.Processes[0].ProcessId);
        Assert.All(result.Processes, p => Assert.Equal("notepad", p.Name));
    }

    [Fact]
    public void Parse_KillWithoutName_IsNotTreatedAsKill()
    {
        CommandParseResult result = CommandParser.Parse("kill");

        Assert.NotEqual(CommandPaletteItemKind.Process, result.Kind);
        Assert.Empty(result.Processes);
    }

    [Fact]
    public void Parse_GreaterThan_SearchesActionsByAllTokens()
    {
        List<CommandAction> actions = new List<CommandAction>
        {
            new CommandAction("process", "进程管理", () => { }, "查看进程与结束操作", "task manager"),
            new CommandAction("startup", "启动项", () => { }, "管理开机启动", "startup"),
            new CommandAction("settings", "设置", () => { }, "应用设置"),
        };

        CommandParseResult result = CommandParser.Parse("> 进程 task", actions);

        Assert.Equal(CommandPaletteItemKind.Action, result.Kind);
        Assert.Single(result.Actions);
        Assert.Equal("process", result.Actions[0].Id);
    }

    [Fact]
    public void Parse_NormalText_IncludesMatchingActionsButStaysRunIntent()
    {
        CommandAction action = new CommandAction("settings", "设置", () => { }, "应用设置");
        CommandParseResult result = CommandParser.Parse("设置", new[] { action });

        Assert.Equal(CommandPaletteItemKind.Run, result.Kind);
        Assert.Single(result.Actions);
        Assert.Equal("设置", result.Target);
    }

    [Fact]
    public void SplitRunTarget_HandlesUrlQuotedProgramAndExistingSpacedPath()
    {
        CommandRunTarget url = CommandParser.SplitRunTarget("https://example.com/a?b=1");
        Assert.Equal("https://example.com/a?b=1", url.FileName);
        Assert.Empty(url.Arguments);

        CommandRunTarget quoted = CommandParser.SplitRunTarget("\"C:\\Tools\\my app.exe\" --port 15919");
        Assert.Equal("C:\\Tools\\my app.exe", quoted.FileName);
        Assert.Equal("--port 15919", quoted.Arguments);

        string tempDirectory = Path.Combine(Path.GetTempPath(), "TabTaskExplorer-command-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            string executable = Path.Combine(tempDirectory, "my tool.exe");
            File.WriteAllText(executable, string.Empty);
            CommandRunTarget existing = CommandParser.SplitRunTarget("\"" + executable + "\" \"sample file.txt\"");
            Assert.Equal(executable, existing.FileName);
            Assert.Equal("\"sample file.txt\"", existing.Arguments);

            CommandRunTarget pathWithArguments = CommandParser.SplitRunTarget(executable + " sample.txt");
            Assert.Equal(executable, pathWithArguments.FileName);
            Assert.Equal("sample.txt", pathWithArguments.Arguments);
        }
        finally
        {
            Directory.Delete(tempDirectory, true);
        }

        CommandRunTarget pathCommand = CommandParser.SplitRunTarget("notepad.exe readme.txt");
        Assert.Equal("notepad.exe", pathCommand.FileName);
        Assert.Equal("readme.txt", pathCommand.Arguments);
    }

    [Fact]
    public void PathCompletion_ListsOnlyDirectChildrenUpToTwenty()
    {
        string root = Path.Combine(Path.GetTempPath(), "TabTaskExplorer-completion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (int i = 0; i < 25; i++)
            {
                File.WriteAllText(Path.Combine(root, "file-" + i.ToString("00") + ".txt"), string.Empty);
            }

            Directory.CreateDirectory(Path.Combine(root, "folder-01"));
            File.WriteAllText(Path.Combine(root, "other.log"), string.Empty);

            IReadOnlyList<CommandPathSuggestion> all = CommandPathSuggestion.Search(root + Path.DirectorySeparatorChar, 20);
            IReadOnlyList<CommandPathSuggestion> filtered = CommandPathSuggestion.Search(
                Path.Combine(root, "file-"), 20);

            Assert.Equal(20, all.Count);
            Assert.Equal(20, filtered.Count);
            Assert.All(filtered, item => Assert.StartsWith("file-", item.Name, StringComparison.OrdinalIgnoreCase));
            Assert.All(filtered, item => Assert.False(item.IsDirectory));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void History_RecordsDeduplicatesPersistsAndDeletes()
    {
        string directory = CreateTempDirectory();
        try
        {
            CommandHistoryStore store = new CommandHistoryStore(directory);
            Assert.Equal(CommandHistoryWriteStatus.Saved, store.Record("notepad.exe", "run").Status);
            Assert.Equal(CommandHistoryWriteStatus.Saved, store.Record("calc", "run").Status);
            Assert.Equal(CommandHistoryWriteStatus.Saved, store.Record("notepad.exe", "run").Status);

            IReadOnlyList<CommandHistoryEntry> recent = store.GetRecent();
            Assert.Equal(2, recent.Count);
            Assert.Equal("notepad.exe", recent[0].CommandText);
            Assert.Equal(2, recent[0].UseCount);

            string id = recent[0].Id;
            Assert.True(store.Delete(id, out string? deleteError), deleteError);
            Assert.Single(store.GetRecent());

            CommandHistoryStore reloaded = new CommandHistoryStore(directory);
            Assert.Single(reloaded.GetRecent());
            Assert.Equal("calc", reloaded.GetRecent()[0].CommandText);
            Assert.True(reloaded.Clear(out string? clearError), clearError);
            Assert.Empty(reloaded.GetRecent());

            CommandHistoryStore clearedReload = new CommandHistoryStore(directory);
            Assert.Empty(clearedReload.GetRecent());
            Assert.True(File.Exists(clearedReload.FilePath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void History_CapsAtOneHundredAndSkipsSensitiveCommands()
    {
        string directory = CreateTempDirectory();
        try
        {
            CommandHistoryStore store = new CommandHistoryStore(directory);
            for (int i = 0; i < 110; i++)
            {
                Assert.Equal(CommandHistoryWriteStatus.Saved,
                    store.Record("command-" + i.ToString("000"), "run").Status);
            }

            Assert.Equal(100, store.GetRecent().Count);
            Assert.Equal("command-109", store.GetRecent()[0].CommandText);
            Assert.DoesNotContain(store.GetRecent(), e => e.CommandText == "command-000");

            CommandHistoryWriteResult sensitive = store.Record(
                "program.exe --password=super-secret --token=abc", "run");
            Assert.Equal(CommandHistoryWriteStatus.SkippedSensitive, sensitive.Status);
            Assert.Equal(100, store.GetRecent().Count);
            Assert.DoesNotContain(store.GetRecent(), e => e.CommandText.Contains("super-secret", StringComparison.Ordinal));
            Assert.True(CommandHistoryStore.ContainsSensitiveParameters("https://user:password@example.com/path"));
            Assert.False(CommandHistoryStore.ContainsSensitiveParameters("C:\\Tools\\notepad.exe readme.txt"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task History_ConcurrentWrites_DoNotLoseEntriesOrCorruptJson()
    {
        string directory = CreateTempDirectory();
        try
        {
            CommandHistoryStore store = new CommandHistoryStore(directory);
            List<Task> tasks = new List<Task>();
            for (int i = 0; i < 20; i++)
            {
                int index = i;
                tasks.Add(Task.Run(() => store.Record("parallel-" + index.ToString("00"), "run")));
            }

            await Task.WhenAll(tasks);

            CommandHistoryStore reloaded = new CommandHistoryStore(directory);
            Assert.Equal(20, reloaded.GetRecent().Count);
            Assert.Null(reloaded.LoadWarning);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void History_CorruptFile_DoesNotThrowAndCanRebuild()
    {
        string directory = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, CommandHistoryStore.FileName), "{ not json");

            CommandHistoryStore store = new CommandHistoryStore(directory);
            Assert.Empty(store.GetRecent());
            Assert.False(string.IsNullOrWhiteSpace(store.LoadWarning));
            Assert.Equal(CommandHistoryWriteStatus.Saved, store.Record("calc").Status);

            CommandHistoryStore reloaded = new CommandHistoryStore(directory);
            Assert.Single(reloaded.GetRecent());
            Assert.True(File.Exists(Path.Combine(directory, CommandHistoryStore.FileName + ".corrupt")));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_KillCancelled_DoesNotCallTerminate()
    {
        string directory = CreateTempDirectory();
        try
        {
            bool terminateCalled = false;
            CommandPaletteViewModel viewModel = new CommandPaletteViewModel(new CommandPaletteOptions
            {
                HistoryStore = new CommandHistoryStore(directory),
                ConfirmProcessAsync = _ => Task.FromResult(false),
                TerminateProcessAsync = _ =>
                {
                    terminateCalled = true;
                    return Task.FromResult(CommandRunResult.Ok());
                },
            });
            ProcessInfo process = new ProcessInfo
            {
                ProcessId = 321,
                Name = "tester",
                StartTime = new DateTime(2026, 12, 10, 12, 0, 0),
            };
            CommandPaletteItem item = new CommandPaletteItem(CommandPaletteItemKind.Process,
                "tester", "PID=321", "kill tester", process: process);
            viewModel.Items.Add(item);
            viewModel.SelectedItem = item;

            await viewModel.ExecuteSelectedAsync();

            Assert.False(terminateCalled);
            Assert.Contains("已取消", viewModel.StatusText);
            viewModel.Dispose();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ViewModel_RunFailure_KeepsInputAndDoesNotRecordHistory()
    {
        string directory = CreateTempDirectory();
        try
        {
            CommandHistoryStore history = new CommandHistoryStore(directory);
            CommandPaletteViewModel viewModel = new CommandPaletteViewModel(new CommandPaletteOptions
            {
                HistoryStore = history,
                RunCommand = (_, _) => CommandRunResult.Fail("系统拒绝访问测试原因"),
            });
            const string command = "C:\\Tools\\missing tool.exe --mode test";
            viewModel.QueryText = command;

            await viewModel.ExecuteSelectedAsync();

            Assert.Equal(command, viewModel.QueryText);
            Assert.Contains("系统拒绝访问测试原因", viewModel.ErrorText);
            Assert.Empty(history.GetRecent());
            viewModel.Dispose();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CompletionText_PreservesQuotedExecutableAndArgumentPrefix()
    {
        string original = "\"C:\\Tools\\my app.exe\" --file C:\\temp\\sa";
        string completed = CommandPathSuggestion.BuildCompletionText(original, "C:\\temp\\sample file.txt", false);

        Assert.Equal("\"C:\\Tools\\my app.exe\" --file \"C:\\temp\\sample file.txt\"", completed);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "TabTaskExplorer-history-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
