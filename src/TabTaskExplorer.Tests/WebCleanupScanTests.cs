using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>
/// 网页端安全清理只读扫描测试：临时目录规则、参数与来源限制、默认只读权限、
/// 并发合并，以及不存在的清理写路由。HTTP 测试只访问随机回环端口。
/// </summary>
public sealed class WebCleanupScanTests : IDisposable
{
    private readonly string tempRoot;
    private readonly string scanRoot;

    public WebCleanupScanTests()
    {
        this.tempRoot = Path.Combine(Path.GetTempPath(), "tte-web-cleanup-tests", Guid.NewGuid().ToString("N"));
        this.scanRoot = Path.Combine(this.tempRoot, "scan");
        Directory.CreateDirectory(this.scanRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.tempRoot))
            {
                Directory.Delete(this.tempRoot, true);
            }
        }
        catch
        {
            // 测试清理失败不影响断言；临时目录位于系统 TEMP 下。
        }
    }

    [Fact]
    public async Task ScanAsync_ShouldReturnGroupsCountsAndExclusions_WithoutChangingFiles()
    {
        string oldFile = this.CreateFile("old-cache.tmp", "old", DateTime.UtcNow.AddDays(-45));
        string recentFile = this.CreateFile("recent.tmp", "recent", DateTime.UtcNow.AddDays(-1));
        long oldLength = new FileInfo(oldFile).Length;
        WebCleanupScanService service = new WebCleanupScanService(() => new[] { this.CreateRule() });

        WebCleanupScanResponse response = await service.ScanAsync();

        Assert.Equal("completed", response.Status);
        Assert.True(response.Completed);
        Assert.True(response.ReadOnly);
        Assert.Equal(1, response.EligibleCount);
        Assert.Equal(oldLength, response.TotalBytes);
        Assert.Equal(1, response.ExcludedCount);
        Assert.Equal(0, response.ErrorCount);
        Assert.Single(response.Groups);
        Assert.Equal("测试网页临时规则", response.Groups[0].DisplayName);
        Assert.Equal(oldLength, response.Groups[0].TotalBytes);
        Assert.Equal(oldFile, Assert.Single(response.Items).FullPath);
        Assert.Contains("最近修改", Assert.Single(response.ExcludedItems).Reason);
        Assert.True(File.Exists(oldFile));
        Assert.True(File.Exists(recentFile));
        Assert.Equal("old", await File.ReadAllTextAsync(oldFile));
    }

    [Fact]
    public async Task ScanAsync_ShouldShareConcurrentScanTask()
    {
        int factoryCalls = 0;
        ManualResetEventSlim entered = new ManualResetEventSlim(false);
        ManualResetEventSlim release = new ManualResetEventSlim(false);
        WebCleanupScanService service = new WebCleanupScanService(() =>
        {
            Interlocked.Increment(ref factoryCalls);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("测试规则工厂等待释放超时");
            }
            return new[] { this.CreateRule() };
        });

        Task<WebCleanupScanResponse> first = service.ScanAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Task<WebCleanupScanResponse> second = service.ScanAsync();
        Assert.Same(first, second);
        release.Set();
        await Task.WhenAll(first, second);
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public void Policy_ShouldRequireLoopbackAndUnrestrictedPathScope()
    {
        WebAccessProfile fullProfile = new WebAccessProfile();
        Assert.True(WebCleanupScanPolicy.IsAllowedScope(fullProfile, IPAddress.Loopback, out _));
        Assert.True(WebCleanupScanPolicy.IsAllowedScope(fullProfile, IPAddress.IPv6Loopback, out _));
        Assert.False(WebCleanupScanPolicy.IsAllowedScope(fullProfile, IPAddress.Parse("198.51.100.20"), out string reason));
        Assert.Contains("回环", reason);

        fullProfile.AllowedPaths.Add(this.scanRoot);
        Assert.False(WebCleanupScanPolicy.IsAllowedScope(fullProfile, IPAddress.Loopback, out reason));
        Assert.Contains("限定了可访问目录", reason);
    }

    [Fact]
    public void Policy_ShouldRejectAllPathRuleAndBodyParameters()
    {
        Assert.False(WebCleanupScanPolicy.HasUnsupportedParameters(0, new[] { "a", "w" }));
        Assert.True(WebCleanupScanPolicy.HasUnsupportedParameters(1, new[] { "a" }));
        Assert.True(WebCleanupScanPolicy.HasUnsupportedParameters(0, new[] { "a", "arg" }));
        Assert.True(WebCleanupScanPolicy.HasUnsupportedParameters(0, new[] { "a", "p" }));
        Assert.True(WebCleanupScanPolicy.HasUnsupportedParameters(0, new[] { "a", "root" }));
        Assert.True(WebCleanupScanPolicy.HasUnsupportedParameters(0, new[] { "a", "rules" }));
    }

    [Fact]
    public async Task Http_DefaultDenyModifyAndDelete_ShouldAllowReadOnlyScan()
    {
        this.CreateFile("old-cache.tmp", "old", DateTime.UtcNow.AddDays(-45));
        this.CreateFile("recent.tmp", "recent", DateTime.UtcNow.AddDays(-1));
        using TestWebServer server = new TestWebServer(this.CreateScanService());
        TestSession session = await server.CreateAnonymousSessionAsync();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=" + WebCleanupScanService.ActionName);
        session.AddWriteHeaders(request);

        using HttpResponseMessage response = await server.Client.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument json = JsonDocument.Parse(text);
        JsonElement root = json.RootElement;
        Assert.Equal("cleanupscan", root.GetProperty("action").GetString());
        Assert.True(root.GetProperty("readOnly").GetBoolean());
        Assert.Equal("completed", root.GetProperty("status").GetString());
        Assert.Equal(1, root.GetProperty("eligibleCount").GetInt32());
        Assert.Equal(1, root.GetProperty("excludedCount").GetInt32());
        Assert.Contains("网页端仅扫描", root.GetProperty("operationHint").GetString());
    }

    [Fact]
    public async Task Http_MissingAuthenticationAndCsrf_ShouldBeRejected()
    {
        using TestWebServer passwordServer = new TestWebServer(this.CreateScanService(), profile =>
        {
            profile.RequirePassword = true;
            profile.SetPassword("test-password");
        });
        using HttpRequestMessage anonymous = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan");
        using HttpResponseMessage unauthorized = await passwordServer.Client.SendAsync(anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using TestWebServer server = new TestWebServer(this.CreateScanService());
        TestSession session = await server.CreateAnonymousSessionAsync();
        using HttpRequestMessage missingCsrf = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan");
        missingCsrf.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session.Token);
        using HttpResponseMessage csrfDenied = await server.Client.SendAsync(missingCsrf);
        Assert.Equal(HttpStatusCode.Forbidden, csrfDenied.StatusCode);
    }

    [Fact]
    public async Task Http_PathParametersBodyAndRestrictedPaths_ShouldBeRejectedWithoutScan()
    {
        int scanCalls = 0;
        WebCleanupScanService service = new WebCleanupScanService(() =>
        {
            Interlocked.Increment(ref scanCalls);
            return new[] { this.CreateRule() };
        });
        using TestWebServer server = new TestWebServer(service);
        TestSession session = await server.CreateAnonymousSessionAsync();

        using HttpRequestMessage pathQuery = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan&arg=" + Uri.EscapeDataString(this.scanRoot));
        session.AddWriteHeaders(pathQuery);
        using HttpResponseMessage pathResponse = await server.Client.SendAsync(pathQuery);
        Assert.Equal(HttpStatusCode.BadRequest, pathResponse.StatusCode);

        using HttpRequestMessage rootQuery = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan&root=" + Uri.EscapeDataString(this.scanRoot));
        session.AddWriteHeaders(rootQuery);
        using HttpResponseMessage rootResponse = await server.Client.SendAsync(rootQuery);
        Assert.Equal(HttpStatusCode.BadRequest, rootResponse.StatusCode);

        using HttpRequestMessage body = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan")
        {
            Content = new StringContent("{\"path\":\"C:\\\\\"}", Encoding.UTF8, "application/json"),
        };
        session.AddWriteHeaders(body);
        using HttpResponseMessage bodyResponse = await server.Client.SendAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, bodyResponse.StatusCode);
        Assert.Equal(0, scanCalls);

        using TestWebServer restrictedServer = new TestWebServer(this.CreateScanService(), profile =>
        {
            profile.AllowedPaths.Add(this.scanRoot);
        });
        TestSession restrictedSession = await restrictedServer.CreateAnonymousSessionAsync();
        using HttpRequestMessage restricted = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan");
        restrictedSession.AddWriteHeaders(restricted);
        using HttpResponseMessage restrictedResponse = await restrictedServer.Client.SendAsync(restricted);
        Assert.Equal(HttpStatusCode.Forbidden, restrictedResponse.StatusCode);
    }

    [Fact]
    public async Task Http_DisallowedSourceAddress_ShouldBeDeniedBeforeSession()
    {
        int scanCalls = 0;
        WebCleanupScanService service = new WebCleanupScanService(() =>
        {
            Interlocked.Increment(ref scanCalls);
            return new[] { this.CreateRule() };
        });
        using TestWebServer server = new TestWebServer(service, profile =>
        {
            profile.AllowedAddresses = new List<string> { "198.51.100.0/24" };
        });
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=cleanupscan");
        using HttpResponseMessage response = await server.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, scanCalls);
    }

    [Theory]
    [InlineData("cleanupdelete")]
    [InlineData("cleanuprestore")]
    [InlineData("cleanuppurge")]
    [InlineData("cleanupclear")]
    public async Task Http_CleanupWriteActions_ShouldNotBeDispatched(string action)
    {
        using TestWebServer server = new TestWebServer(this.CreateScanService(), profile =>
        {
            profile.AllowModify = true;
            profile.AllowCreateDelete = true;
        });
        TestSession session = await server.CreateAnonymousSessionAsync();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post,
            "/api/action?a=" + action + "&arg=test-item");
        session.AddWriteHeaders(request);

        using HttpResponseMessage response = await server.Client.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("网页端仅支持安全清理只读扫描", text);
    }

    [Fact]
    public void EmbeddedWebAssets_ShouldOnlyExposeReadOnlyCleanupScan()
    {
        StringBuilder combined = new StringBuilder();
        foreach (string asset in new[] { "actions.js", "views.js", "panels.js" })
        {
            Assert.True(WebStaticAssets.TryReadAsset(asset, 15919, out _, out byte[] bytes));
            string assetScript = Encoding.UTF8.GetString(bytes);
            combined.AppendLine(assetScript);
        }

        string scripts = combined.ToString();
        Assert.Contains("cleanupscan", scripts, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanupdelete", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cleanuprestore", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cleanuppurge", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cleanupclear", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/api/cleanup/delete", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/api/cleanup/restore", scripts, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/api/cleanup/purge", scripts, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/api/cleanup/delete")]
    [InlineData("/api/cleanup/restore")]
    [InlineData("/api/cleanup/purge")]
    [InlineData("/api/cleanup/clear")]
    public async Task Http_CleanupWriteRoutes_ShouldNotExist(string route)
    {
        using TestWebServer server = new TestWebServer(this.CreateScanService(), profile =>
        {
            profile.AllowModify = true;
            profile.AllowCreateDelete = true;
        });
        TestSession session = await server.CreateAnonymousSessionAsync();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, route);
        session.AddWriteHeaders(request);

        using HttpResponseMessage response = await server.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private WebCleanupScanService CreateScanService()
    {
        return new WebCleanupScanService(() => new[] { this.CreateRule() });
    }

    private CleanupRule CreateRule()
    {
        return new CleanupRule
        {
            Id = "test-web-temp",
            DisplayName = "测试网页临时规则",
            RootPath = this.scanRoot,
            MinimumAgeDays = 30,
            Risk = CleanupRisk.Low,
            DefaultSelected = true,
            Recurse = true,
        };
    }

    private string CreateFile(string relativePath, string content, DateTime lastWriteUtc)
    {
        string path = Path.Combine(this.scanRoot, relativePath);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private sealed class TestWebServer : IDisposable
    {
        private readonly WebServiceHost host;

        public TestWebServer(WebCleanupScanService cleanupService, Action<WebAccessProfile>? customize = null)
        {
            this.Profile = new WebAccessProfile
            {
                Name = "网页清理测试",
                AllowModify = false,
                AllowCreateDelete = false,
                AllowedAddresses = new List<string> { "127.0.0.1", "::1" },
                RequirePassword = false,
            };
            customize?.Invoke(this.Profile);
            int port = FindFreeLoopbackPort();
            this.host = new WebServiceHost(null!, cleanupService);
            WebPortRuntime runtime = new WebPortRuntime
            {
                Port = port,
                BindScope = WebBindScope.Loopback,
                Profile = this.Profile,
            };
            IWebWorkspaceBridge bridge = DispatchProxy.Create<IWebWorkspaceBridge, NoopBridgeProxy>();
            this.host.Start(new[] { runtime }, bridge, new AppSettings());
            Assert.Single(this.host.ListenUrls);
            this.Client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri("http://127.0.0.1:" + port + "/"),
                Timeout = TimeSpan.FromSeconds(30),
            };
        }

        public WebAccessProfile Profile { get; }

        public HttpClient Client { get; }

        public async Task<TestSession> CreateAnonymousSessionAsync()
        {
            using HttpResponseMessage response = await this.Client.GetAsync("/api/session");
            string text = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument json = JsonDocument.Parse(text);
            return new TestSession(
                json.RootElement.GetProperty("sessionToken").GetString() ?? string.Empty,
                json.RootElement.GetProperty("csrfToken").GetString() ?? string.Empty);
        }

        public void Dispose()
        {
            this.Client.Dispose();
            this.host.Stop();
        }

        private static int FindFreeLoopbackPort()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    /// <summary>只满足宿主启动和会话路由；若测试意外调用桌面桥接，立即失败而不是操作真实界面。</summary>
    public class NoopBridgeProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            throw new InvalidOperationException("清理扫描 HTTP 测试不应调用桌面桥接：" + targetMethod?.Name);
        }
    }

    private sealed class TestSession
    {
        public TestSession(string token, string csrf)
        {
            this.Token = token;
            this.Csrf = csrf;
        }

        public string Token { get; }

        public string Csrf { get; }

        public void AddWriteHeaders(HttpRequestMessage request)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + this.Token);
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", this.Csrf);
        }
    }
}
