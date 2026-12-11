using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>/select 命令行、路径校验、结构化单实例协议与旧协议兼容测试。</summary>
public sealed class SelectPathCommandLineTests
{
    [Fact]
    public void EmptyArgsMeansFocus()
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(Array.Empty<string>());

        Assert.False(result.HasError);
        Assert.Single(result.Requests);
        Assert.Equal(SelectPathLaunchKind.Focus, result.Requests[0].Kind);
    }

    [Theory]
    [InlineData(new string[] { "/select,C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select,C:\\Temp\\目标 文件夹" }, "C:\\Temp\\目标 文件夹")]
    [InlineData(new string[] { "/select=C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select:C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select", "C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select,", "C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "--select", "C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "-select", "C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/SELECT,\"C:\\Temp\\target file.txt\"" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select,\"C:\\Temp\\target file.txt\"" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select", "C:\\Temp\\target", "file.txt" }, "C:\\Temp\\target file.txt")]
    [InlineData(new string[] { "/select C:\\Temp\\target file.txt" }, "C:\\Temp\\target file.txt")]
    public void ParsesAllSupportedSelectForms(string[] args, string expected)
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(args);

        Assert.False(result.HasError, result.Error);
        SelectPathLaunchRequest request = Assert.Single(result.Requests);
        Assert.Equal(SelectPathLaunchKind.Reveal, request.Kind);
        Assert.Equal(expected, request.TargetPath);
    }

    [Fact]
    public void ExplorerCombinedSelectSwitchIsSupported()
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(new[] { "/e,/select,C:\\Temp\\目标 文件.txt" });

        Assert.False(result.HasError, result.Error);
        SelectPathLaunchRequest request = Assert.Single(result.Requests);
        Assert.Equal(SelectPathLaunchKind.Reveal, request.Kind);
        Assert.Equal("C:\\Temp\\目标 文件.txt", request.TargetPath);
    }

    [Fact]
    public void OrdinaryFolderArgumentKeepsOpenBehaviorAndSpaces()
    {
        string folder = "C:\\Temp\\普通 文件夹";

        SelectPathParseResult result = SelectPathCommandLine.Parse(new[] { folder });

        Assert.False(result.HasError);
        SelectPathLaunchRequest request = Assert.Single(result.Requests);
        Assert.Equal(SelectPathLaunchKind.Open, request.Kind);
        Assert.Equal(folder, request.TargetPath);
    }

    [Fact]
    public void MultipleOrdinaryArgumentsRemainIndependentOpenRequests()
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(new[] { "C:\\One", "D:\\Two Folder" });

        Assert.False(result.HasError);
        Assert.Equal(2, result.Requests.Count);
        Assert.All(result.Requests, request => Assert.Equal(SelectPathLaunchKind.Open, request.Kind));
        Assert.Equal("C:\\One", result.Requests[0].TargetPath);
        Assert.Equal("D:\\Two Folder", result.Requests[1].TargetPath);
    }

    [Fact]
    public void MissingSelectPathReturnsExplicitInvalidResult()
    {
        foreach (string[] args in new[]
        {
            new[] { "/select" },
            new[] { "--select" },
            new[] { "/select," },
        })
        {
            SelectPathParseResult result = SelectPathCommandLine.Parse(args);

            Assert.True(result.HasError, string.Join(" ", args));
            Assert.Contains("请提供要定位", result.Error);
            Assert.Contains(result.Requests, request => request.Kind == SelectPathLaunchKind.Invalid
                && !string.IsNullOrWhiteSpace(request.Error));
        }
    }

    [Fact]
    public void UnknownOptionIsInvalidRatherThanPath()
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(new[] { "--definitely-unknown-option" });

        Assert.True(result.HasError);
        Assert.Contains("无法识别", result.Error);
        Assert.Equal(SelectPathLaunchKind.Invalid, Assert.Single(result.Requests).Kind);
    }

    [Fact]
    public void ExplorerSwitchesAreNotTreatedAsPaths()
    {
        SelectPathParseResult plainSwitch = SelectPathCommandLine.Parse(new[] { "/n" });
        Assert.False(plainSwitch.HasError);
        Assert.Equal(SelectPathLaunchKind.Focus, Assert.Single(plainSwitch.Requests).Kind);

        SelectPathParseResult withDirectory = SelectPathCommandLine.Parse(new[] { "/e,", "C:\\Temp" });
        Assert.False(withDirectory.HasError);
        Assert.Equal(SelectPathLaunchKind.Open, Assert.Single(withDirectory.Requests).Kind);
        Assert.Equal("C:\\Temp", withDirectory.Requests[0].TargetPath);
    }

    [Fact]
    public void SelectStopsAtNextOptionAndReportsMissingPath()
    {
        SelectPathParseResult result = SelectPathCommandLine.Parse(new[] { "/select", "/n" });

        Assert.True(result.HasError);
        Assert.Contains("请提供要定位", result.Error);
    }

    [Fact]
    public void SelectProtocolRoundTripsUnicodeCommaQuotesAndNewline()
    {
        string path = "C:\\目录\\a,b\"'-换行\n目标.txt";

        string message = SelectPathCommandLine.BuildSelectMessage(path);
        bool parsed = SelectPathCommandLine.TryParseSelectMessage(message, out string actual, out string error);

        Assert.True(parsed, error);
        Assert.StartsWith("SELECT:", message);
        Assert.Equal(path, actual);
    }

    [Fact]
    public void InvalidSelectProtocolHasClearError()
    {
        bool parsed = SelectPathCommandLine.TryParseSelectMessage("SELECT:not-base64!", out string path, out string error);

        Assert.False(parsed);
        Assert.Empty(path);
        Assert.Contains("Base64 JSON", error);
    }

    [Fact]
    public void NonSelectProtocolDoesNotClaimSelectParsing()
    {
        bool parsed = SelectPathCommandLine.TryParseSelectMessage("FOCUS", out _, out string error);

        Assert.False(parsed);
        Assert.Empty(error);
    }

    [Fact]
    public void LaunchProtocolRoundTripsRequestsAndErrors()
    {
        SelectPathParseResult original = SelectPathCommandLine.Parse(new[]
        {
            "/select,C:\\带 空格\\目标.txt",
            "C:\\普通目录",
            "--bad",
        });

        string message = SelectPathCommandLine.BuildLaunchMessage(original);
        bool parsed = SelectPathCommandLine.TryParseLaunchMessage(message,
            out IReadOnlyList<SelectPathLaunchRequest> requests, out string error);

        Assert.True(parsed, error);
        Assert.Equal(original.Error, error);
        Assert.Equal(original.Requests.Count, requests.Count);
        Assert.Equal(SelectPathLaunchKind.Reveal, requests[0].Kind);
        Assert.Equal(original.Requests[0].TargetPath, requests[0].TargetPath);
        Assert.Equal(SelectPathLaunchKind.Open, requests[1].Kind);
        Assert.Equal(SelectPathLaunchKind.Invalid, requests[2].Kind);
    }

    [Fact]
    public void SingleInstanceMessageKeepsLegacyFocusAndOpen()
    {
        Assert.Equal("FOCUS", SelectPathCommandLine.BuildSingleInstanceMessage(Array.Empty<string>()));

        string open = SelectPathCommandLine.BuildSingleInstanceMessage(new[] { "C:\\Temp\\普通 文件夹" });
        Assert.Equal("OPEN\nC:\\Temp\\普通 文件夹", open);
    }

    [Fact]
    public void SingleInstanceSelectMessageUsesStructuredProtocol()
    {
        string path = "C:\\Temp\\目标 文件.txt";

        string message = SelectPathCommandLine.BuildSingleInstanceMessage(new[] { "/select," + path });

        Assert.StartsWith("SELECT:", message);
        Assert.True(SelectPathCommandLine.TryParseSelectMessage(message, out string actual, out string error), error);
        Assert.Equal(path, actual);
    }

    [Fact]
    public void ResolveMissingPathReturnsExplicitFailure()
    {
        string missing = Path.Combine(Path.GetTempPath(), "tabtaskexplorer-definitely-missing-" + Guid.NewGuid().ToString("N"));

        SelectPathResolution resolution = SelectPathCommandLine.Resolve(missing, revealTarget: true);

        Assert.False(resolution.Success);
        Assert.Contains("不存在或当前无权访问", resolution.Message);
        Assert.Contains(missing, resolution.Message);
    }

    [Fact]
    public void ResolveInvalidPathReturnsExplicitFailure()
    {
        SelectPathResolution resolution = SelectPathCommandLine.Resolve("C:\\bad\0path", revealTarget: false);

        Assert.False(resolution.Success);
        Assert.Contains("格式无效", resolution.Message);
    }

    [Fact]
    public void ResolveFileOpensParentAndSelectsFile()
    {
        using TemporaryFileSystem temp = new TemporaryFileSystem();
        string file = temp.CreateFile("目标 文件.txt");

        SelectPathResolution resolution = SelectPathCommandLine.Resolve(file, revealTarget: true);

        Assert.True(resolution.Success, resolution.Message);
        Assert.Equal(temp.DirectoryPath, resolution.DirectoryPath);
        Assert.Equal(file, resolution.SelectedPath);
    }

    [Fact]
    public void ResolveRevealedFolderOpensParentAndSelectsFolder()
    {
        using TemporaryFileSystem temp = new TemporaryFileSystem();
        string folder = temp.CreateDirectory("子 文件夹");

        SelectPathResolution resolution = SelectPathCommandLine.Resolve(folder, revealTarget: true);

        Assert.True(resolution.Success, resolution.Message);
        Assert.Equal(temp.DirectoryPath, resolution.DirectoryPath);
        Assert.Equal(folder, resolution.SelectedPath);
    }

    [Fact]
    public void ResolveOrdinaryFolderStillOpensItself()
    {
        using TemporaryFileSystem temp = new TemporaryFileSystem();
        string folder = temp.CreateDirectory("普通 文件夹");

        SelectPathResolution resolution = SelectPathCommandLine.Resolve(folder, revealTarget: false);

        Assert.True(resolution.Success, resolution.Message);
        Assert.Equal(folder, resolution.DirectoryPath);
        Assert.Empty(resolution.SelectedPath);
    }

    [Fact]
    public void ResolveDirectoryRootFallsBackToOpeningRootWithoutSelection()
    {
        string root = Path.GetPathRoot(Path.GetTempPath()) ?? string.Empty;
        Assert.False(string.IsNullOrEmpty(root));

        SelectPathResolution resolution = SelectPathCommandLine.Resolve(root, revealTarget: true);

        Assert.True(resolution.Success, resolution.Message);
        Assert.Equal(Path.GetFullPath(root), resolution.DirectoryPath);
        Assert.Empty(resolution.SelectedPath);
    }

    private sealed class TemporaryFileSystem : IDisposable
    {
        public string DirectoryPath { get; }

        public TemporaryFileSystem()
        {
            this.DirectoryPath = Path.Combine(Path.GetTempPath(), "TabTaskExplorer-select-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.DirectoryPath);
        }

        public string CreateFile(string name)
        {
            string path = Path.Combine(this.DirectoryPath, name);
            File.WriteAllText(path, "test");
            return Path.GetFullPath(path);
        }

        public string CreateDirectory(string name)
        {
            string path = Path.Combine(this.DirectoryPath, name);
            Directory.CreateDirectory(path);
            return Path.GetFullPath(path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(this.DirectoryPath))
                {
                    Directory.Delete(this.DirectoryPath, recursive: true);
                }
            }
            catch
            {
                // 测试清理失败不影响断言结果。
            }
        }
    }
}
