using System;
using System.IO;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Models;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>自定义启动项目标自动解析：名称、类型、参数、工作目录与图标推导。</summary>
public class CustomStartupTargetParserTests
{
    [Fact]
    public void Parse_Empty_ReturnsNull()
    {
        Assert.Null(CustomStartupTargetParser.Parse("   "));
        Assert.Null(CustomStartupTargetParser.Parse(null));
    }

    [Fact]
    public void Parse_WebUrl_DerivesHostNameAndWebLinkType()
    {
        var info = CustomStartupTargetParser.Parse("https://www.bing.com/search?q=test");
        Assert.NotNull(info);
        Assert.Equal("https://www.bing.com/search?q=test", info!.Target);
        Assert.Equal("bing.com", info.Name);
        Assert.Equal(StartupItemType.WebLink, info.ItemType);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.Equal("globe", info.IconKind);
    }

    [Fact]
    public void Parse_WwwWithoutScheme_AddsHttps()
    {
        var info = CustomStartupTargetParser.Parse("www.example.com");
        Assert.NotNull(info);
        Assert.Equal("https://www.example.com", info!.Target);
        Assert.Equal("example.com", info.Name);
        Assert.Equal(StartupItemType.WebLink, info.ItemType);
    }

    [Fact]
    public void Parse_QuotedExecutableWithArguments_SplitsTargetAndArguments()
    {
        var info = CustomStartupTargetParser.Parse("\"C:\\Program Files\\Demo\\demo.exe\" --minimized --port 8080");
        Assert.NotNull(info);
        Assert.Equal("C:\\Program Files\\Demo\\demo.exe", info!.Target);
        Assert.Equal("--minimized --port 8080", info.Arguments);
        Assert.Equal("demo", info.Name);
        Assert.Equal(StartupItemType.Program, info.ItemType);
        Assert.Equal("C:\\Program Files\\Demo", info.WorkingDirectory);
        Assert.Equal("monitor", info.IconKind);
    }

    [Fact]
    public void Parse_UnquotedExistingPathWithSpaces_SplitsByLongestExistingFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TTE_ParserTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "my app.exe");
            File.WriteAllText(exe, "stub");
            var info = CustomStartupTargetParser.Parse(exe + " --flag value");
            Assert.NotNull(info);
            Assert.Equal(exe, info!.Target);
            Assert.Equal("--flag value", info.Arguments);
            Assert.Equal("my app", info.Name);
            Assert.Equal(dir, info.WorkingDirectory);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Parse_UnquotedExistingPathWithSpacesAndNoArguments_KeepsWholePath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TTE_ParserNoArgs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "Steam++.exe");
            File.WriteAllText(exe, "stub");
            var info = CustomStartupTargetParser.Parse(exe);
            Assert.NotNull(info);
            Assert.Equal(exe, info!.Target);
            Assert.Equal(string.Empty, info.Arguments);
            Assert.Equal("Steam++", info.Name);
            Assert.Equal(dir, info.WorkingDirectory);
            Assert.Equal(StartupItemType.Program, info.ItemType);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Parse_UnquotedPathWithSpacesInExistingDirectory_KeepsWholePath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TTE_ParserDir_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "not created yet.exe");
            var info = CustomStartupTargetParser.Parse(exe + " --flag");
            Assert.NotNull(info);
            Assert.Equal(exe, info!.Target);
            Assert.Equal("--flag", info.Arguments);
            Assert.Equal("not created yet", info.Name);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("C:\\Tools\\startup.bat", StartupItemType.Script, "code")]
    [InlineData("/opt/app/run.sh", StartupItemType.Script, "code")]
    [InlineData("C:\\Users\\Me\\Desktop\\WeChat.lnk", StartupItemType.Shortcut, "file")]
    public void Parse_Extensions_DeriveTypeAndIcon(string target, string expectedType, string expectedIcon)
    {
        var info = CustomStartupTargetParser.Parse(target);
        Assert.NotNull(info);
        Assert.Equal(expectedType, info!.ItemType);
        Assert.Equal(expectedIcon, info.IconKind);
        Assert.False(string.IsNullOrEmpty(info.Name));
    }

    [Fact]
    public void Parse_InternetShortcutFile_ReadsUrl()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TTE_UrlTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string urlFile = Path.Combine(dir, "site.url");
            File.WriteAllText(urlFile, "[InternetShortcut]\r\nURL=https://www.example.org/home\r\n");
            var info = CustomStartupTargetParser.Parse(urlFile);
            Assert.NotNull(info);
            Assert.Equal("https://www.example.org/home", info!.Target);
            Assert.Equal("example.org", info.Name);
            Assert.Equal(StartupItemType.WebLink, info.ItemType);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
