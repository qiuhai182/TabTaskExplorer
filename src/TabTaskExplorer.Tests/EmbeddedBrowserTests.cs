using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.Services.Browser;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>内置浏览器内核能力测试：地址分类、书签解析/存储、广告规则匹配与设置迁移。</summary>
public class EmbeddedBrowserTests
{
    // ---------- 主题背景与启动脚本 ----------

    [Fact]
    public void ThemeEnvironmentBackgroundColorUsesProgramBackground()
    {
        Assert.Equal("FF191919", BrowserThemeConfig.Dark.ToEnvironmentBackgroundColor());
        Assert.Equal("FFFFFFFF", BrowserThemeConfig.Light.ToEnvironmentBackgroundColor());
        Assert.Equal("FFA1B2C3", new BrowserThemeConfig { Background = "#a1b2c3" }.ToEnvironmentBackgroundColor());
        Assert.Equal("FF191919", new BrowserThemeConfig { Background = "not-a-color" }.ToEnvironmentBackgroundColor());
    }

    [Fact]
    public void DocumentThemeScriptCarriesThemeConfigBeforeBootstrap()
    {
        string script = BrowserAssetLoader.BuildDocumentThemeScript(BrowserThemeConfig.Dark);
        Assert.StartsWith("window.__TTE_THEME__ = ", script);
        string configLine = script.Split('\n')[0];
        Assert.Contains("#191919", configLine);
        Assert.Contains("isDark", configLine);
        Assert.Contains(BrowserAssetLoader.BootstrapScript, script);
        // 配置必须在启动脚本之前写入，启动脚本执行时才能立即读取当前主题
        Assert.True(script.IndexOf("window.__TTE_THEME__ = ", StringComparison.Ordinal)
            < script.IndexOf("window.__tteTheme =", StringComparison.Ordinal));
    }

    [Fact]
    public void ThemeApplyScriptBroadcastsThemeToFrames()
    {
        string script = BrowserThemeBroker.BuildApplyScript(BrowserThemeConfig.Light);
        Assert.Contains("window.__TTE_THEME__ = ", script);
        Assert.Contains("window.__tteTheme.apply(", script);
        Assert.Contains("window.__tteTheme.broadcast(", script);
        Assert.Contains("#FFFFFF", script);
    }

    [Fact]
    public void BootstrapScriptContainsFirstPaintThemeProtection()
    {
        string script = BrowserAssetLoader.BootstrapScript;
        Assert.Contains("tte-theme-cover", script);
        Assert.Contains("applyPrePhaseIfDocumentReady", script);
        Assert.Contains("MutationObserver", script);
        Assert.Contains("immediateModify", script);
        Assert.Contains("DOMContentLoaded", script);
        Assert.Contains("tte-force-light", script);
        Assert.Contains("window.DarkReader", script);
        Assert.Contains("--tte-reader-bg", script);
    }

    // ---------- 地址分类 ----------

    [Theory]
    [InlineData(@"C:\Windows\System32", @"C:\Windows\System32")]
    [InlineData(@"D:/TabTaskExplorer/docs", @"D:/TabTaskExplorer/docs")]
    [InlineData(@"\\server\share\folder", @"\\server\share\folder")]
    public void ClassifyLocalPaths(string input, string expected)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.Equal(BrowserAddressKind.FilePath, result.Kind);
        Assert.Equal(expected, result.Target);
    }

    [Fact]
    public void ClassifyFileUriToLocalPath()
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify("file:///D:/TabTaskExplorer/docs/readme.txt");
        Assert.Equal(BrowserAddressKind.FilePath, result.Kind);
        Assert.Equal(@"D:\TabTaskExplorer\docs\readme.txt", result.Target);
    }

    [Fact]
    public void ClassifyExistingRelativeDirectoryAsPath()
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify("some-folder",
            BrowserAddressClassifier.DefaultSearchEngineUrl, _ => true);
        Assert.Equal(BrowserAddressKind.FilePath, result.Kind);
        Assert.Equal("some-folder", result.Target);
    }

    [Theory]
    [InlineData("https://example.com/a?b=1", "https://example.com/a?b=1")]
    [InlineData("http://localhost:8080/api", "http://localhost:8080/api")]
    public void ClassifyExplicitHttpUrls(string input, string expected)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.Equal(BrowserAddressKind.Url, result.Kind);
        Assert.Equal(expected, result.Target);
    }

    [Theory]
    [InlineData("example.com", "https://example.com")]
    [InlineData("www.bing.com/search?q=test", "https://www.bing.com/search?q=test")]
    [InlineData("localhost:5173", "http://localhost:5173")]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080")]
    public void ClassifyHosts(string input, string expected)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.Equal(BrowserAddressKind.Url, result.Kind);
        Assert.Equal(expected, result.Target);
    }

    [Fact]
    public void ClassifySearchTermsEncoded()
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify("hello world 中文");
        Assert.Equal(BrowserAddressKind.Search, result.Kind);
        Assert.StartsWith("https://www.bing.com/search?q=", result.Target);
        Assert.Contains("hello%20world", result.Target);
        Assert.Contains("%E4%B8%AD%E6%96%87", result.Target);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("blob:https://example.com/abc")]
    [InlineData("about:blank")]
    [InlineData("chrome://settings")]
    [InlineData("edge://version")]
    public void ClassifyDangerousSchemesDowngradedToSearch(string input)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.Equal(BrowserAddressKind.Search, result.Kind);
        Assert.True(result.RejectedDangerousScheme);
        Assert.StartsWith("https://www.bing.com/search?q=", result.Target);
    }

    [Fact]
    public void ClassifyCustomSearchTemplate()
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify("abc", "https://duckduckgo.com/?q={query}");
        Assert.Equal(BrowserAddressKind.Search, result.Kind);
        Assert.Equal("https://duckduckgo.com/?q=abc", result.Target);
    }

    [Theory]
    [InlineData("cmd")]
    [InlineData("cmd.exe")]
    [InlineData("cmd /k ipconfig")]
    [InlineData("powershell -NoProfile")]
    [InlineData("pwsh")]
    [InlineData("wt -d D:\\Work")]
    [InlineData("notepad")]
    [InlineData("notepad C:\\temp\\note.txt")]
    [InlineData("run-tool.cmd --flag")]
    public void ClassifyCommands(string input)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.Equal(BrowserAddressKind.Command, result.Kind);
        Assert.Equal(input, result.Target);
        Assert.False(result.RejectedDangerousScheme);
    }

    [Fact]
    public void ClassifyCommandWithExecutablePathRemainsFilePath()
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(@"C:\Windows\System32\cmd.exe");
        Assert.Equal(BrowserAddressKind.FilePath, result.Kind);
        Assert.Equal(@"C:\Windows\System32\cmd.exe", result.Target);

        BrowserAddressResult quoted = BrowserAddressClassifier.Classify("\"C:\\Program Files\\app.exe\" --flag");
        Assert.Equal(BrowserAddressKind.FilePath, quoted.Kind);
    }

    [Theory]
    [InlineData("how to use cmd")]
    [InlineData("example.com")]
    [InlineData("hello")]
    public void ClassifyNonCommandTextIsNotCommand(string input)
    {
        BrowserAddressResult result = BrowserAddressClassifier.Classify(input);
        Assert.NotEqual(BrowserAddressKind.Command, result.Kind);
    }

    // ---------- Chromium 书签解析 ----------

    private const string SampleBookmarksJson = @"{
      ""roots"": {
        ""bookmark_bar"": {
          ""type"": ""folder"", ""name"": ""书签栏"",
          ""children"": [
            { ""type"": ""url"", ""name"": ""Example"", ""url"": ""https://example.com/"", ""date_added"": ""13300000000000000"" },
            { ""type"": ""folder"", ""name"": ""技术"",
              ""children"": [
                { ""type"": ""url"", ""name"": ""MDN"", ""url"": ""https://developer.mozilla.org/"" },
                { ""type"": ""url"", ""name"": ""恶意"", ""url"": ""javascript:alert(1)"" }
              ] }
          ]
        },
        ""other"": {
          ""type"": ""folder"", ""name"": ""其他书签"",
          ""children"": [
            { ""type"": ""url"", ""name"": ""Bing"", ""url"": ""https://bing.com/"" }
          ]
        },
        ""synced"": {
          ""type"": ""folder"", ""name"": ""移动设备书签"",
          ""children"": [
            { ""type"": ""url"", ""name"": ""GitHub"", ""url"": ""https://github.com/"" },
            { ""type"": ""unknown-node"", ""name"": ""x"" }
          ]
        }
      }
    }";

    [Fact]
    public void ParseThreeRootsNestedFoldersAndMixedNodes()
    {
        ChromiumBookmarkParseResult result = ChromiumBookmarksParser.Parse(SampleBookmarksJson, "Edge", "Default", "root");
        Assert.True(result.Success);
        Assert.Equal(string.Empty, result.ErrorMessage);
        Assert.Equal(4, result.Bookmarks.Count);
        Assert.Contains(result.Bookmarks, b => b.Title == "Example" && b.Url == "https://example.com/");
        Assert.Contains(result.Bookmarks, b => b.Title == "MDN");
        Assert.Contains(result.Bookmarks, b => b.Title == "GitHub");
        // javascript: 书签与未知节点被跳过
        Assert.Equal(2, result.Skipped);
        Assert.DoesNotContain(result.Bookmarks, b => b.Url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase));

        BrowserBookmarkFolder bar = result.Folders.Single(f => f.Title == "书签栏");
        BrowserBookmarkFolder tech = result.Folders.Single(f => f.Title == "技术");
        Assert.Equal("root", bar.ParentId);
        Assert.Equal(bar.Id, tech.ParentId);
        Assert.Equal("root", result.Folders.Single(f => f.Title == "其他书签").ParentId);
        Assert.Equal("root", result.Folders.Single(f => f.Title == "移动设备书签").ParentId);
        Assert.Equal(tech.Id, result.Bookmarks.Single(b => b.Title == "MDN").FolderId);
        Assert.Equal("Edge", result.Bookmarks[0].Source);
        Assert.Equal("Default", result.Bookmarks[0].SourceProfile);
        Assert.NotEqual(default, result.Bookmarks.Single(b => b.Title == "Example").DateAdded);
    }

    [Fact]
    public void ParseMissingRootsAndBrokenJsonReportError()
    {
        ChromiumBookmarkParseResult missing = ChromiumBookmarksParser.Parse("{\"version\":1}", "Edge", "Default", "root");
        Assert.False(missing.Success);
        Assert.Contains("roots", missing.ErrorMessage);

        ChromiumBookmarkParseResult broken = ChromiumBookmarksParser.Parse("{ not json", "Edge", "Default", "root");
        Assert.False(broken.Success);
        Assert.NotEqual(string.Empty, broken.ErrorMessage);

        ChromiumBookmarkParseResult empty = ChromiumBookmarksParser.Parse("   ", "Edge", "Default", "root");
        Assert.False(empty.Success);
    }

    // ---------- 书签存储与去重 ----------

    private static string TempBookmarkFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tte-browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "browser-bookmarks.json");
    }

    [Fact]
    public void StoreAddDedupeAndRemovePersistsAtomically()
    {
        string path = TempBookmarkFile();
        try
        {
            JsonBrowserBookmarkStore store = new JsonBrowserBookmarkStore(path);
            Assert.Empty(store.GetBookmarks());

            BrowserBookmark? added = store.AddBookmark("Example", "https://example.com/");
            Assert.NotNull(added);
            Assert.True(store.ContainsUrl("HTTPS://EXAMPLE.COM/"));

            // 重复 URL 只更新标题，不新增条目
            BrowserBookmark? updated = store.AddBookmark("Example 2", "https://example.com/");
            Assert.NotNull(updated);
            Assert.Equal(added!.Id, updated!.Id);
            Assert.Single(store.GetBookmarks());
            Assert.Equal("Example 2", store.GetBookmarks()[0].Title);

            // 非法协议拒绝
            Assert.Null(store.AddBookmark("bad", "javascript:alert(1)"));
            Assert.Null(store.AddBookmark("bad", "file:///C:/secret.txt"));
            Assert.Null(store.AddBookmark("bad", ""));
            Assert.Single(store.GetBookmarks());

            // 重新加载仍存在（原子保存后文件完整）
            JsonBrowserBookmarkStore reloaded = new JsonBrowserBookmarkStore(path);
            Assert.Single(reloaded.GetBookmarks());
            Assert.True(reloaded.ContainsUrl("https://example.com/"));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

            Assert.True(reloaded.RemoveBookmarkByUrl("https://example.com/"));
            Assert.False(reloaded.RemoveBookmarkByUrl("https://example.com/"));
            Assert.Empty(new JsonBrowserBookmarkStore(path).GetBookmarks());
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void StoreLoadCorruptFileReturnsEmptyLibrary()
    {
        string path = TempBookmarkFile();
        try
        {
            File.WriteAllText(path, "{ broken");
            JsonBrowserBookmarkStore store = new JsonBrowserBookmarkStore(path);
            Assert.Empty(store.GetBookmarks());
            Assert.Empty(store.GetFolders());
            Assert.NotNull(store.AddBookmark("ok", "https://ok.example/"));
            Assert.Single(new JsonBrowserBookmarkStore(path).GetBookmarks());
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void ImportPreservesHierarchyDedupesAndDoesNotResurrectDeleted()
    {
        string path = TempBookmarkFile();
        try
        {
            JsonBrowserBookmarkStore store = new JsonBrowserBookmarkStore(path);
            ChromiumBookmarkParseResult parsed = ChromiumBookmarksParser.Parse(SampleBookmarksJson, "Edge", "Default", "root");
            Assert.True(parsed.Success);

            int changed = 0;
            store.Changed += (_, _) => changed++;

            BrowserImportResult first = store.ImportParsed("Edge", "Default", "Default", parsed.Folders, parsed.Bookmarks, false);
            Assert.True(first.Success);
            Assert.Equal(4, first.Added);
            Assert.Equal(0, first.Skipped);
            Assert.Equal(1, changed);
            Assert.Equal(4, store.GetBookmarks().Count);
            // 根文件夹 + 书签栏/其他书签/移动设备书签 + 技术
            Assert.Equal(5, store.GetFolders().Count);
            BrowserBookmarkFolder root = store.GetFolders().Single(f => f.Id == first.FolderId);
            Assert.StartsWith("Edge 导入（", root.Title);
            Assert.Equal(string.Empty, root.ParentId);

            // 重复导入：全部跳过，不新增
            BrowserImportResult second = store.ImportParsed("Edge", "Default", "Default", parsed.Folders, parsed.Bookmarks, false);
            Assert.Equal(0, second.Added);
            Assert.Equal(4, second.Skipped);
            Assert.Equal(4, store.GetBookmarks().Count);
            Assert.Equal(5, store.GetFolders().Count);

            // 删除已导入书签后再次导入：不会复活
            BrowserBookmark mdn = store.GetBookmarks().Single(b => b.Url == "https://developer.mozilla.org/");
            Assert.True(store.RemoveBookmark(mdn.Id));
            BrowserImportResult third = store.ImportParsed("Edge", "Default", "Default", parsed.Folders, parsed.Bookmarks, false);
            Assert.Equal(0, third.Added);
            Assert.DoesNotContain(store.GetBookmarks(), b => b.Url == "https://developer.mozilla.org/");
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void ImportFromDifferentProfileIsNotDeduplicatedAgainstAnotherProfile()
    {
        string path = TempBookmarkFile();
        try
        {
            JsonBrowserBookmarkStore store = new JsonBrowserBookmarkStore(path);
            ChromiumBookmarkParseResult parsed = ChromiumBookmarksParser.Parse(SampleBookmarksJson, "Edge", "Default", "root");
            BrowserImportResult first = store.ImportParsed("Edge", "Default", "Default", parsed.Folders, parsed.Bookmarks, true);
            Assert.True(first.UsedBackup);
            Assert.Equal(4, first.Added);

            BrowserImportResult second = store.ImportParsed("Edge", "Profile 1", "Profile 1", parsed.Folders, parsed.Bookmarks, false);
            Assert.Equal(4, second.Added);
            Assert.Equal(8, store.GetBookmarks().Count);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    // ---------- 广告规则匹配 ----------

    [Fact]
    public void AdBlockDomainRuleAndResourceTypes()
    {
        AdBlockRuleMatcher matcher = AdBlockRuleMatcher.CreateDefault();
        Assert.True(matcher.RuleCount > 0);
        Assert.True(matcher.IsBlocked("https://ad.doubleclick.net/ddm/trackimp", "script"));
        Assert.True(matcher.IsBlocked("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js", "script"));
        Assert.False(matcher.IsBlocked("https://example.com/app.js", "script"));
        // 不拦截主文档
        Assert.False(matcher.IsBlocked("https://ad.doubleclick.net/", "document"));
        Assert.False(matcher.IsBlocked("https://ad.doubleclick.net/", "main_frame"));
    }

    [Fact]
    public void AdBlockWildcardExceptionAndOptions()
    {
        AdBlockRuleMatcher matcher = new AdBlockRuleMatcher(string.Join("\n", new[]
        {
            "||ads.example.com^",
            "||cdn.example.com/ads/*",
            "@@||ads.example.com/allowed/",
            "||tracker.example.com^$third-party",
            "||ignored.example.com^$unknownoption",
            "||scriptonly.example.com^$script",
        }));

        Assert.True(matcher.IsBlocked("https://ads.example.com/banner.js", "image"));
        Assert.False(matcher.IsBlocked("https://ads.example.com/allowed/banner.js", "image"));
        Assert.True(matcher.IsBlocked("https://cdn.example.com/ads/pixel.gif", "image"));
        Assert.False(matcher.IsBlocked("https://cdn.example.com/content/pixel.gif", "image"));
        // 不支持选项安全忽略：不拦截
        Assert.False(matcher.IsBlocked("https://ignored.example.com/x.js", "script"));
        // 类型选项生效
        Assert.True(matcher.IsBlocked("https://scriptonly.example.com/x.js", "script"));
        Assert.False(matcher.IsBlocked("https://scriptonly.example.com/x.png", "image"));
    }

    [Fact]
    public void AdBlockElementHideSelectorsWithDomainsAndExceptions()
    {
        AdBlockRuleMatcher matcher = new AdBlockRuleMatcher(string.Join("\n", new[]
        {
            "##.global-ad",
            "example.com##.site-ad",
            "example.com#@#.global-ad",
            "other.com##.other-ad",
        }));

        IReadOnlyList<string> exampleSelectors = matcher.GetElementHideSelectors("https://example.com/news");
        Assert.Contains(".site-ad", exampleSelectors);
        Assert.DoesNotContain(".global-ad", exampleSelectors);
        Assert.DoesNotContain(".other-ad", exampleSelectors);

        IReadOnlyList<string> otherSelectors = matcher.GetElementHideSelectors("https://other.com/");
        Assert.Contains(".global-ad", otherSelectors);
        Assert.Contains(".other-ad", otherSelectors);
        Assert.DoesNotContain(".site-ad", otherSelectors);

        IReadOnlyList<string> defaultSelectors = AdBlockRuleMatcher.CreateDefault().GetElementHideSelectors("https://example.com/");
        Assert.Contains(".adsbygoogle", defaultSelectors);
    }

    // ---------- 设置与会话兼容 ----------

    [Fact]
    public void LegacySettingsWithoutBrowserNodeGetDefaults()
    {
        const string legacyJson = "{\"Theme\":\"Light\",\"OpenTabPaths\":[\"D:\\\\Work\"]}";
        AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(legacyJson);
        Assert.NotNull(settings);
        // 旧配置没有 browser 节点时由属性初始化器给出默认值，Ensure 负责补全其余字段
        Assert.NotNull(settings!.Browser);

        AppSettingsStore.EnsureBrowserSettings(settings);
        Assert.NotNull(settings.Browser);
        Assert.Equal(BrowserAddressClassifier.DefaultSearchEngineUrl, settings.Browser.SearchEngineUrl);
        Assert.True(settings.Browser.BlockAds);
        Assert.True(settings.Browser.BlockImages);
        Assert.True(settings.Browser.ReaderModeByDefault);
        Assert.Equal(AppSettingsStore.CurrentBrowserDefaultsVersion, settings.BrowserDefaultsVersion);
        Assert.Equal(1.0, settings.Browser.ReaderFontScale);
        Assert.Equal(string.Empty, settings.Browser.RuleFilePath);
        Assert.Empty(settings.OpenTabLocations);
        Assert.Single(settings.OpenTabPaths);
        Assert.Equal(@"D:\Work", settings.OpenTabPaths[0]);
    }

    [Fact]
    public void BrowserDefaultsUpgradeOnceAndPreserveManualChanges()
    {
        // 旧版本配置：显式关闭过禁图/广告拦截，且没有默认阅读模式字段
        AppSettings settings = new AppSettings
        {
            Browser = new BrowserPreferences
            {
                BlockImages = false,
                BlockAds = false,
                ReaderModeByDefault = false,
            },
            BrowserDefaultsVersion = 0,
        };

        AppSettingsStore.EnsureBrowserSettings(settings);
        Assert.True(settings.Browser.BlockImages);
        Assert.True(settings.Browser.BlockAds);
        Assert.True(settings.Browser.ReaderModeByDefault);
        Assert.Equal(AppSettingsStore.CurrentBrowserDefaultsVersion, settings.BrowserDefaultsVersion);

        // 升级后用户手动关闭的开关在再次加载时不会被默认值覆盖
        settings.Browser.BlockImages = false;
        settings.Browser.ReaderModeByDefault = false;
        settings.Browser.BlockAds = false;
        AppSettingsStore.EnsureBrowserSettings(settings);
        Assert.False(settings.Browser.BlockImages);
        Assert.False(settings.Browser.ReaderModeByDefault);
        Assert.False(settings.Browser.BlockAds);
    }

    [Fact]
    public void BrowserPreferencesDefaultsAndClone()
    {
        BrowserPreferences defaults = new BrowserPreferences();
        Assert.True(defaults.ReaderModeByDefault);
        Assert.True(defaults.BlockImages);
        Assert.True(defaults.BlockAds);

        BrowserPreferences custom = new BrowserPreferences();
        custom.ReaderModeByDefault = false;
        custom.BlockImages = false;
        custom.BlockAds = false;
        BrowserPreferences clone = custom.Clone();
        Assert.False(clone.ReaderModeByDefault);
        Assert.False(clone.BlockImages);
        Assert.False(clone.BlockAds);
    }

    [Fact]
    public void EnsureBrowserSettingsRepairsInvalidValues()
    {
        AppSettings settings = new AppSettings
        {
            Browser = new BrowserPreferences
            {
                SearchEngineUrl = "  ",
                ReaderFontScale = 99,
                RuleFilePath = null!,
            },
            OpenTabLocations = new List<BrowserSessionLocation>
            {
                null!,
                new BrowserSessionLocation { Kind = "url", Value = "" },
                new BrowserSessionLocation { Kind = "weird", Value = "x" },
                new BrowserSessionLocation { Kind = "url", Value = "https://example.com/" },
                new BrowserSessionLocation { Kind = "path", Value = @"C:\Temp" },
            },
            OpenTabPaths = null!,
        };

        AppSettingsStore.EnsureBrowserSettings(settings);

        Assert.Equal(BrowserAddressClassifier.DefaultSearchEngineUrl, settings.Browser.SearchEngineUrl);
        Assert.Equal(2.5, settings.Browser.ReaderFontScale);
        Assert.Equal(string.Empty, settings.Browser.RuleFilePath);
        Assert.Equal(2, settings.OpenTabLocations.Count);
        Assert.True(settings.OpenTabLocations[0].IsUrl);
        Assert.True(settings.OpenTabLocations[1].IsPath);
        Assert.NotNull(settings.OpenTabPaths);
    }

    [Fact]
    public void SessionLocationsRoundTripInSettingsJson()
    {
        AppSettings settings = new AppSettings();
        settings.OpenTabLocations.Add(new BrowserSessionLocation { Kind = "path", Value = @"D:\Work", Title = "Work" });
        settings.OpenTabLocations.Add(new BrowserSessionLocation { Kind = "url", Value = "https://example.com/", Title = "Example" });
        settings.OpenTabPaths.Add(@"D:\Work");

        string json = JsonSerializer.Serialize(settings);
        AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json);
        Assert.NotNull(loaded);
        AppSettingsStore.EnsureBrowserSettings(loaded!);

        Assert.Equal(2, loaded!.OpenTabLocations.Count);
        Assert.Equal(@"D:\Work", loaded.OpenTabLocations[0].Value);
        Assert.False(loaded.OpenTabLocations[0].IsUrl);
        Assert.Equal("https://example.com/", loaded.OpenTabLocations[1].Value);
        Assert.True(loaded.OpenTabLocations[1].IsUrl);
        Assert.Equal("Example", loaded.OpenTabLocations[1].Title);
        // 旧字段仍保留，供旧版本回退
        Assert.Single(loaded.OpenTabPaths);
    }
}

/// <summary>
/// 同一位置标签内「目录 ↔ 网页」模式历史测试，锁定两处既定决策：
/// 1) 网页后退到 WebView2 历史起点后，再后退回到进入网页前的原目录；
/// 2) 从目录前进恢复网页时复用保活会话，不重复导航/重载；并覆盖单页还原原色状态与阅读探测回报。
/// </summary>
public sealed class LocationTabModeHistoryTests : IDisposable
{
    private readonly string tempDir;
    private readonly AppSettings settings = new AppSettings();
    private readonly AppSettingsStore settingsStore = new AppSettingsStore();
    private readonly BrowserPreferencesService preferences;
    private readonly BrowserThemeBroker themeBroker = new BrowserThemeBroker();
    private readonly UnsupportedBrowserPlatformService platformService = new UnsupportedBrowserPlatformService();
    private readonly RecordingBrowserHost host = new RecordingBrowserHost();
    private LocationTabViewModel? tab;

    public LocationTabModeHistoryTests()
    {
        this.tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
            "tte-mode-history-" + Guid.NewGuid().ToString("N"))).FullName;
        this.preferences = new BrowserPreferencesService(this.settings, this.settingsStore);
    }

    /// <summary>决策：网页历史到达起点（CanGoBack=false）后再后退，回到进入网页前的目录。</summary>
    [Fact]
    public void BackAtWebHistoryStartReturnsToOriginalDirectory()
    {
        this.tab = this.CreateTab();
        Assert.False(this.tab.IsWebMode);

        this.tab.EnterWebMode("https://example.com/");
        this.tab.Browser!.AttachHost(this.host);
        this.host.ResetCounts();

        Assert.True(this.tab.IsWebMode);
        Assert.Equal(this.tempDir, this.tab.BaseDirectoryPath);

        // 模拟 WebView2 内部历史已在第一条：网页自身不可后退，但模式栈仍保留目录入口
        this.tab.Browser.UpdateHistory(back: false, forward: false);
        Assert.True(this.tab.CanGoBack);

        this.tab.GoBack();

        Assert.False(this.tab.IsWebMode);
        Assert.Equal(this.tempDir, this.tab.CurrentPath);
        Assert.Equal(0, this.host.NavigateCount);
    }

    /// <summary>决策对称面：回到目录后「前进」恢复网页，保活会话停留在同一 URL 时不得重新 Navigate。</summary>
    [Fact]
    public void ForwardToKeptAliveWebSessionDoesNotReloadAndCanBackAgain()
    {
        this.tab = this.CreateTab();
        this.tab.EnterWebMode("https://example.com/");
        this.tab.Browser!.AttachHost(this.host);
        this.tab.Browser.UpdateHistory(back: false, forward: false);

        this.tab.GoBack();
        Assert.False(this.tab.IsWebMode);

        int navigationsBeforeForward = this.host.NavigateCount;
        this.tab.GoForward();

        Assert.True(this.tab.IsWebMode);
        Assert.Equal("https://example.com/", this.tab.LocationText);
        Assert.Equal(navigationsBeforeForward, this.host.NavigateCount);
        Assert.True(this.tab.CanGoBack);

        // 恢复后再次后退仍能回到原目录，模式栈被正确重新装填
        this.tab.GoBack();
        Assert.False(this.tab.IsWebMode);
        Assert.Equal(this.tempDir, this.tab.CurrentPath);
    }

    /// <summary>用户显式输入新地址时必须导航到宿主（模式恢复的去重不应吞掉新导航）。</summary>
    [Fact]
    public void ExplicitNavigationStillCallsHost()
    {
        this.tab = this.CreateTab();
        this.tab.EnterWebMode("https://example.com/");
        this.tab.Browser!.AttachHost(this.host);
        this.host.ResetCounts();

        this.tab.EnterWebMode("https://example.org/next");

        Assert.Equal(1, this.host.NavigateCount);
        Assert.Equal("https://example.org/next", this.host.LastUrl);
    }

    /// <summary>单页临时还原原色：状态透传到宿主，导航后由 ViewModel 复位（不改变全局偏好）。</summary>
    [Fact]
    public void RestoreOriginalColorsIsPerPageAndResetOnNewNavigation()
    {
        this.tab = this.CreateTab();
        this.tab.EnterWebMode("https://example.com/");
        BrowserTabViewModel browser = this.tab.Browser!;
        browser.AttachHost(this.host);

        browser.SetRestoreOriginalColors(true);
        Assert.True(browser.RestoreOriginalColors);
        Assert.Equal(1, this.host.RestoreCalls);
        Assert.True(this.host.LastRestoreValue);

        // 新导航（页面跳转）复位单页开关并通知宿主恢复主题注入
        browser.Navigate("https://example.com/other");
        Assert.False(browser.RestoreOriginalColors);
        Assert.Equal(2, this.host.RestoreCalls);
        Assert.False(this.host.LastRestoreValue);
    }

    /// <summary>阅读可用性探测回报只更新菜单可用性，不切换阅读状态。</summary>
    [Fact]
    public void ReaderAvailabilityReportUpdatesFlagWithoutEnteringReader()
    {
        this.tab = this.CreateTab();
        this.tab.EnterWebMode("https://example.com/");
        BrowserTabViewModel browser = this.tab.Browser!;

        Assert.True(browser.ReaderAvailable);
        browser.ReportReaderAvailability(false);
        Assert.False(browser.ReaderAvailable);
        Assert.False(browser.IsReaderMode);

        browser.ReportReaderAvailability(true);
        Assert.True(browser.ReaderAvailable);
        Assert.False(browser.IsReaderMode);
    }

    /// <summary>广播偏好快照不落盘，且快照独立于共享设置对象。</summary>
    [Fact]
    public void PreferencesNotificationBroadcastsIndependentSnapshot()
    {
        BrowserPreferences? received = null;
        this.preferences.Changed += (_, snapshot) => received = snapshot;
        this.settings.Browser.ReaderModeByDefault = false;
        this.settings.Browser.BlockImages = false;

        this.preferences.NotifyChanged();

        Assert.NotNull(received);
        Assert.False(received!.ReaderModeByDefault);
        Assert.False(received.BlockImages);
        // 之后再修改共享设置不应影响已广播的快照
        this.settings.Browser.BlockImages = true;
        this.settings.Browser.ReaderModeByDefault = true;
        Assert.False(received.BlockImages);
        Assert.False(received.ReaderModeByDefault);
    }

    /// <summary>地址栏输入相对目录名时按标签当前目录解析并打开，而不是按进程工作目录解析。</summary>
    [Fact]
    public void AddressInputOpensExistingRelativeDirectory()
    {
        this.tab = this.CreateTab();
        string subDirectory = Directory.CreateDirectory(Path.Combine(this.tempDir, "sub")).FullName;

        bool handled = this.tab.TryOpenAddressInput("sub", out string message);

        Assert.True(handled);
        Assert.Contains("已打开文件夹", message);
        Assert.Equal(subDirectory, this.tab.CurrentPath);
    }

    public void Dispose()
    {
        try
        {
            this.tab?.Close();
        }
        catch
        {
            // 测试清理忽略 VM 释放异常
        }

        try
        {
            if (Directory.Exists(this.tempDir))
            {
                Directory.Delete(this.tempDir, recursive: true);
            }
        }
        catch
        {
            // 临时目录删除失败不影响测试结论
        }
    }

    private LocationTabViewModel CreateTab()
    {
        return new LocationTabViewModel(
            new DefaultFileSystemProvider(),
            this.settings,
            this.tempDir,
            diskScanService: null,
            new ArchiveService(new DefaultArchivePathAccess()),
            this.settingsStore,
            browserFactory: _ => new BrowserTabViewModel(this.preferences, this.themeBroker, this.platformService),
            searchEngineProvider: () => "https://search.example.invalid/?q={query}");
    }

    private sealed class RecordingBrowserHost : IBrowserHost
    {
        public int NavigateCount { get; private set; }

        public int RestoreCalls { get; private set; }

        public string? LastUrl { get; private set; }

        public bool LastRestoreValue { get; private set; }

        public void ResetCounts()
        {
            this.NavigateCount = 0;
            this.RestoreCalls = 0;
            this.LastUrl = null;
        }

        public void Navigate(string url)
        {
            this.NavigateCount++;
            this.LastUrl = url;
        }

        public void GoBack()
        {
        }

        public void GoForward()
        {
        }

        public void Reload()
        {
        }

        public void EnterReader()
        {
        }

        public void ExitReader()
        {
        }

        public void SetRestoreOriginalColors(bool restore)
        {
            this.RestoreCalls++;
            this.LastRestoreValue = restore;
        }

        public void ApplyPreferences(BrowserPreferences preferences)
        {
        }

        public Task<string> ExecuteScriptAsync(string script)
        {
            return Task.FromResult(string.Empty);
        }

        public void Dispose()
        {
        }
    }
}
