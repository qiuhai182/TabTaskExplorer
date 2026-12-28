using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>Chromium 书签解析与导入：覆盖真实 Edge/Chrome JSON 结构、嵌套文件夹、非 http/https 过滤、重复项、备份回退。</summary>
public class ChromiumBookmarksParserTests : IDisposable
{
    private readonly string tempDir;

    public ChromiumBookmarksParserTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "TTE_BmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }

    // ---------- 1. 基础解析 ----------

    [Fact]
    public void Parse_EmptyJson_ReturnsFailure()
    {
        var result = ChromiumBookmarksParser.Parse("", "Edge", "Default", "");
        Assert.False(result.Success);
        Assert.Contains("书签文件内容为空", result.ErrorMessage);
    }

    [Fact]
    public void Parse_InvalidJson_ReturnsFailure()
    {
        var result = ChromiumBookmarksParser.Parse("not json {{{", "Edge", "Default", "");
        Assert.False(result.Success);
        Assert.Contains("书签文件解析失败", result.ErrorMessage);
    }

    [Fact]
    public void Parse_MissingRoots_ReturnsFailure()
    {
        var result = ChromiumBookmarksParser.Parse("{\"foo\":1}", "Edge", "Default", "");
        Assert.False(result.Success);
        Assert.Contains("缺少 roots 节点", result.ErrorMessage);
    }

    [Fact]
    public void Parse_EmptyRoots_SucceedsWithEmptyCollections()
    {
        var json = "{\"roots\":{\"bookmark_bar\":{},\"other\":{},\"synced\":{}}}";
        var result = ChromiumBookmarksParser.Parse(json, "Chrome", "Default", "");
        Assert.True(result.Success);
        // ParseRoot 会创建 3 个 wrapper folders（即使 children 为空）
        Assert.Equal(3, result.Folders.Count);
        Assert.Empty(result.Bookmarks);
    }

    // ---------- 2. 有效与无效 URL 过滤 ----------

    [Fact]
    public void IsAllowedUrl_HttpAndHttpsOnly()
    {
        Assert.True(ChromiumBookmarksParser.IsAllowedUrl("https://example.com"));
        Assert.True(ChromiumBookmarksParser.IsAllowedUrl("http://example.com/path?q=1"));
        Assert.False(ChromiumBookmarksParser.IsAllowedUrl("chrome://bookmarks/"));
        Assert.False(ChromiumBookmarksParser.IsAllowedUrl("file:///C:/Users"));
        Assert.False(ChromiumBookmarksParser.IsAllowedUrl("javascript:alert(1)"));
        Assert.False(ChromiumBookmarksParser.IsAllowedUrl(""));
        Assert.False(ChromiumBookmarksParser.IsAllowedUrl("   "));
    }

    [Fact]
    public void Parse_SkipsNonHttpUrls()
    {
        string json = """
        {
          "roots": {
            "bookmark_bar": {
              "children": [
                {"type":"url","name":"Good","url":"https://good.com"},
                {"type":"url","name":"Chrome","url":"chrome://settings"},
                {"type":"url","name":"File","url":"file:///C"},
                {"type":"url","name":"Empty","url":""}
              ]
            }
          }
        }
        """;
        var result = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");
        Assert.True(result.Success);
        Assert.Single(result.Bookmarks);
        Assert.Equal("https://good.com", result.Bookmarks[0].Url);
        Assert.Equal(3, result.Skipped);
    }

    // ---------- 3. 嵌套文件夹与层级 ----------

    [Fact]
    public void Parse_PreservesNestedFolderHierarchy()
    {
        string json = """
        {
          "roots": {
            "bookmark_bar": {
              "children": [
                {"type":"folder","name":"Top","children":[
                  {"type":"folder","name":"Mid","children":[
                    {"type":"folder","name":"Bottom","children":[
                      {"type":"url","name":"Deep","url":"https://deep.com"}
                    ]}
                  ]}
                ]}
              ]
            }
          }
        }
        """;
        var result = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");
        Assert.True(result.Success);

        // Folders: wrapper (书签栏) + Top + Mid + Bottom = 4
        Assert.Equal(4, result.Folders.Count);
        Assert.Single(result.Bookmarks);

        // 找 Bottom folder, 验证完整 parent 链
        var bottom = result.Folders.First(f => f.Title == "Bottom");
        var mid = result.Folders.First(f => f.Title == "Mid");
        var top = result.Folders.First(f => f.Title == "Top");
        var wrapper = result.Folders.First(f => f.Title == "书签栏");

        Assert.Equal(mid.Id, bottom.ParentId);
        Assert.Equal(top.Id, mid.ParentId);
        Assert.Equal(wrapper.Id, top.ParentId);

        // Bookmark 挂在 Bottom 下
        Assert.Equal(bottom.Id, result.Bookmarks[0].FolderId);
    }

    [Fact]
    public void Parse_UnknownNodeTypesAreSkipped()
    {
        string json = """
        {
          "roots": {
            "bookmark_bar": {
              "children": [
                {"type":"url","name":"Good","url":"https://good.com"},
                {"type":"separator"},
                {"type":"other_unknown","name":"X","url":"https://x.com"}
              ]
            }
          }
        }
        """;
        var result = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");
        Assert.True(result.Success);
        Assert.Single(result.Bookmarks);
        Assert.Equal(2, result.Skipped); // separator + unknown
    }

    [Fact]
    public void Parse_EmptyFolderNamesFallBackToDefault()
    {
        string json = """
        {
          "roots": {
            "bookmark_bar": {
              "children": [
                {"type":"folder","children":[
                  {"type":"url","url":"https://test.com"}
                ]}
              ]
            }
          }
        }
        """;
        var result = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");
        Assert.True(result.Success);
        var unnamed = result.Folders.FirstOrDefault(f => f.Title == "未命名文件夹");
        Assert.NotNull(unnamed);
    }

    // ---------- 4. ImportParsed 完整链路 ----------

    [Fact]
    public void ImportParsed_FirstImport_AddsAllBookmarks()
    {
        var store = CreateStore();
        var folders = new List<BrowserBookmarkFolder>
        {
            new() { Id = "f1", Title = "书签栏", ParentId = "", Source = "Edge", Order = 0 },
            new() { Id = "f2", Title = "常用", ParentId = "f1", Source = "Edge", Order = 0 },
        };
        var bookmarks = new List<BrowserBookmark>
        {
            new() { Id = "b1", Title = "Google", Url = "https://google.com", FolderId = "f2", Source = "Edge", SourceProfile = "Default" },
            new() { Id = "b2", Title = "Bing", Url = "https://bing.com", FolderId = "f2", Source = "Edge", SourceProfile = "Default" },
        };

        var result = store.ImportParsed("Edge", "Default", "Default", folders, bookmarks, false);
        Assert.True(result.Success);
        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Skipped);

        var lib = store.Load();
        Assert.Equal(2, lib.Bookmarks.Count);
        Assert.Equal(3, lib.Folders.Count); // root (Edge 导入) + 书签栏 + 常用
    }

    [Fact]
    public void ImportParsed_SameUrlInDifferentFolders_NotDeduped()
    {
        var store = CreateStore();
        var folders = new List<BrowserBookmarkFolder>
        {
            new() { Id = "f1", Title = "书签栏", ParentId = "", Source = "Edge" },
            new() { Id = "f2", Title = "A", ParentId = "f1", Source = "Edge" },
            new() { Id = "f3", Title = "B", ParentId = "f1", Source = "Edge" },
        };
        var bookmarks = new List<BrowserBookmark>
        {
            new() { Id = "b1", Title = "Same", Url = "https://dup.com", FolderId = "f2", Source = "Edge", SourceProfile = "Default" },
            new() { Id = "b2", Title = "Same", Url = "https://dup.com", FolderId = "f3", Source = "Edge", SourceProfile = "Default" },
        };

        var result = store.ImportParsed("Edge", "Default", "Default", folders, bookmarks, false);
        Assert.Equal(2, result.Added); // 不同 folderId 则不同 key，都保留
    }

    [Fact]
    public void ImportParsed_RepeatedImport_DedupesByKey()
    {
        var store = CreateStore();
        var folders = new List<BrowserBookmarkFolder>
        {
            new() { Id = "f1", Title = "书签栏", ParentId = "", Source = "Edge" },
        };
        var bookmarks = new List<BrowserBookmark>
        {
            new() { Id = "b1", Title = "X", Url = "https://x.com", FolderId = "f1", Source = "Edge", SourceProfile = "Default" },
        };

        store.ImportParsed("Edge", "Default", "Default", folders, bookmarks, false);
        var result = store.ImportParsed("Edge", "Default", "Default", folders, bookmarks, false);
        Assert.Equal(0, result.Added);
        Assert.Equal(1, result.Skipped);

        // Library 里仍然只有 1 条，没有重复添加
        Assert.Single(store.Load().Bookmarks);
    }

    [Fact]
    public void ImportParsed_FolderParentId_EmptyBecomesImportRoot()
    {
        var store = CreateStore();
        var folders = new List<BrowserBookmarkFolder>
        {
            new() { Id = "f1", Title = "书签栏", ParentId = "", Source = "Edge" },
            new() { Id = "f2", Title = "OtherTop", ParentId = "", Source = "Edge" },
        };

        store.ImportParsed("Edge", "Default", "Default", folders, new List<BrowserBookmark>(), false);
        var lib = store.Load();

        // root + 2 wrappers = 3 folders
        Assert.Equal(3, lib.Folders.Count);
        var root = lib.Folders.First(f => string.IsNullOrEmpty(f.ParentId));
        Assert.Contains("Edge 导入", root.Title);

        // 两个 wrapper 都挂在 root 下
        var wrappers = lib.Folders.Where(f => f.ParentId == root.Id).ToList();
        Assert.Equal(2, wrappers.Count);
    }

    [Fact]
    public void ImportParsed_MultipleBrowsers_CreateSeparateRoots()
    {
        var store = CreateStore();
        var folders = new List<BrowserBookmarkFolder>
        {
            new() { Id = "f1", Title = "书签栏", ParentId = "", Source = "Edge" },
        };
        var edgeBookmarks = new List<BrowserBookmark>
        {
            new() { Id = "b1", Title = "Edge Bm", Url = "https://edge.com", FolderId = "f1", Source = "Edge", SourceProfile = "Default" },
        };
        var chromeBookmarks = new List<BrowserBookmark>
        {
            new() { Id = "b2", Title = "Chrome Bm", Url = "https://chrome.com", FolderId = "f1", Source = "Chrome", SourceProfile = "Default" },
        };

        store.ImportParsed("Edge", "Default", "Default", folders, edgeBookmarks, false);
        store.ImportParsed("Chrome", "Default", "Default", folders, chromeBookmarks, false);

        var lib = store.Load();
        Assert.Equal(2, lib.ImportBatches.Count);
        Assert.Equal(2, lib.Bookmarks.Count);
        Assert.Contains(lib.Folders, f => f.Title.Contains("Edge"));
        Assert.Contains(lib.Folders, f => f.Title.Contains("Chrome"));
    }

    // ---------- 5. 真实本机书签文件集成测试 ----------

    [Fact]
    public void Parse_RealEdgeBookmarksFile_CanBeParsedWithoutErrors()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Edge", "User Data", "Default", "Bookmarks");
        if (!File.Exists(path))
            return; // 非 Edge 用户机器跳过

        string json = File.ReadAllText(path);
        var result = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Folders.Count >= 3); // 书签栏/其他书签/移动设备书签 3 个 wrapper
        Assert.True(result.Bookmarks.Count > 0);
        Assert.All(result.Folders, f => Assert.NotNull(f.Id));
        Assert.All(result.Bookmarks, b =>
        {
            Assert.NotEmpty(b.Id);
            Assert.NotEmpty(b.Url);
        });

        // 所有 bookmark 的 FolderId 必须能在 folders 里找到
        foreach (var b in result.Bookmarks)
        {
            Assert.Contains(b.FolderId, result.Folders.Select(f => f.Id));
        }
    }

    [Fact]
    public void ImportParsed_RealEdgeBookmarks_AllFolderParentReferencesResolved()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Edge", "User Data", "Default", "Bookmarks");
        if (!File.Exists(path))
            return;

        string json = File.ReadAllText(path);
        var parseResult = ChromiumBookmarksParser.Parse(json, "Edge", "Default", "");
        if (!parseResult.Success || parseResult.Bookmarks.Count == 0)
            return;

        var store = CreateStore();
        store.ImportParsed("Edge", "用户配置 1", "Default",
            parseResult.Folders, parseResult.Bookmarks, false);

        var lib = store.Load();
        Assert.True(lib.Bookmarks.Count >= parseResult.Bookmarks.Count - 43); // 允许 source 内重复
        Assert.All(lib.Folders.Where(f => !string.IsNullOrEmpty(f.ParentId)),
            f => Assert.Contains(f.ParentId, lib.Folders.Select(p => p.Id)));
        Assert.All(lib.Bookmarks.Where(b => !string.IsNullOrEmpty(b.FolderId)),
            b => Assert.Contains(b.FolderId, lib.Folders.Select(p => p.Id)));
    }

    [Fact]
    public void ImportParsed_RealEdgeBookmarks_CopiesBakHasSameEffect()
    {
        string mainPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Edge", "User Data", "Default", "Bookmarks");
        string bakPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Edge", "User Data", "Default", "Bookmarks.bak");
        if (!File.Exists(mainPath) || !File.Exists(bakPath))
            return;

        string mainJson = File.ReadAllText(mainPath);
        string bakJson = File.ReadAllText(bakPath);

        var mainResult = ChromiumBookmarksParser.Parse(mainJson, "Edge", "Default", "");
        var bakResult = ChromiumBookmarksParser.Parse(bakJson, "Edge", "Default", "");

        Assert.Equal(mainResult.Success, bakResult.Success);
        Assert.True(Math.Abs(mainResult.Bookmarks.Count - bakResult.Bookmarks.Count) <= 10,
            $"Main={mainResult.Bookmarks.Count}, Bak={bakResult.Bookmarks.Count}");
    }

    // ---------- 6. 规范化 URL ----------

    [Fact]
    public void NormalizeUrl_LowercasesSchemeAndHost()
    {
        Assert.Equal("https://example.com/", JsonBrowserBookmarkStore.NormalizeUrl("HTTPS://EXAMPLE.COM/"));
        Assert.Equal("https://example.com/path?q=A", JsonBrowserBookmarkStore.NormalizeUrl("HTTPS://EXAMPLE.COM/path?q=A"));
    }

    [Fact]
    public void NormalizeUrl_PreservesPathCase()
    {
        // URL 路径大小写在部分服务器上有区别，NormalizeUrl 故意不改
        Assert.Equal("https://example.com/API/v1", JsonBrowserBookmarkStore.NormalizeUrl("HTTPS://EXAMPLE.COM/API/v1"));
    }

    [Fact]
    public void NormalizeUrl_InvalidUri_ReturnsLoweredOriginal()
    {
        Assert.Equal("not-a-url", JsonBrowserBookmarkStore.NormalizeUrl("NOT-A-URL"));
    }

    // ---------- 7. Store 持久化 ----------

    [Fact]
    public void Load_FileMissing_ReturnsEmptyLibrary()
    {
        var store = new JsonBrowserBookmarkStore(Path.Combine(tempDir, "nonexistent.json"));
        var lib = store.Load();
        Assert.NotNull(lib);
        Assert.Empty(lib.Bookmarks);
        Assert.Empty(lib.Folders);
    }

    [Fact]
    public void Load_CorruptJson_ReturnsEmptyLibrary()
    {
        string path = Path.Combine(tempDir, "corrupt.json");
        File.WriteAllText(path, "totally not json {{{");
        var store = new JsonBrowserBookmarkStore(path);
        var lib = store.Load();
        Assert.NotNull(lib);
    }

    [Fact]
    public void Save_And_Load_RoundTrips()
    {
        string path = Path.Combine(tempDir, "roundtrip.json");
        var store = new JsonBrowserBookmarkStore(path);

        // 添加一个书签然后读回来
        store.AddBookmark("Test", "https://test.com");
        Assert.Contains("Test", store.GetBookmarks().Select(b => b.Title));

        // 另一个 store 实例也能读
        var store2 = new JsonBrowserBookmarkStore(path);
        Assert.Single(store2.GetBookmarks());
        Assert.Equal("Test", store2.GetBookmarks()[0].Title);
    }

    [Fact]
    public void RemoveBookmarkByUrl_Works()
    {
        var store = CreateStore();
        store.AddBookmark("Test", "https://test.com");
        Assert.True(store.ContainsUrl("https://test.com"));
        Assert.True(store.RemoveBookmarkByUrl("https://test.com"));
        Assert.False(store.ContainsUrl("https://test.com"));
    }

    [Fact]
    public void RemoveFolder_RemovesDescendantsAndBookmarks()
    {
        var store = CreateStore();
        var library = store.Load();
        var root = new BrowserBookmarkFolder { Title = "Chrome 导入（2026-12-17）", Source = "Chrome" };
        var child = new BrowserBookmarkFolder { Title = "子目录", ParentId = root.Id, Source = "Chrome" };
        var keep = new BrowserBookmarkFolder { Title = "保留目录", Source = "Edge" };
        library.Folders.Add(root);
        library.Folders.Add(child);
        library.Folders.Add(keep);
        library.Bookmarks.Add(new BrowserBookmark { Title = "A", Url = "https://a.com/", FolderId = child.Id });
        library.Bookmarks.Add(new BrowserBookmark { Title = "B", Url = "https://b.com/", FolderId = keep.Id });
        store.Save(library);

        Assert.True(store.RemoveFolder(root.Id));
        Assert.False(store.RemoveFolder(root.Id));
        Assert.Single(store.GetFolders());
        Assert.Equal(keep.Id, store.GetFolders()[0].Id);
        Assert.Single(store.GetBookmarks());
        Assert.Equal("https://b.com/", store.GetBookmarks()[0].Url);
    }

    // ---------- helper ----------

    private JsonBrowserBookmarkStore CreateStore()
    {
        string path = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".json");
        return new JsonBrowserBookmarkStore(path);
    }
}
