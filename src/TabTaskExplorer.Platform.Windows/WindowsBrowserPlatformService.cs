using System.Diagnostics;
using Microsoft.Win32;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// Windows 浏览器平台服务：检测 WebView2 Evergreen 运行时、枚举 Edge/Chrome 配置文件、调用系统默认浏览器。
/// 只读取书签文件与配置文件显示名，不接触密码库、Cookie 或密钥。
/// </summary>
public sealed class WindowsBrowserPlatformService : IBrowserPlatformService
{
    private const string WebView2ClientId = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    /// <inheritdoc />
    public bool IsSupported
    {
        get { return true; }
    }

    /// <inheritdoc />
    public BrowserRuntimeInfo GetRuntimeInfo()
    {
        string version = DetectWebView2Version();
        if (!string.IsNullOrEmpty(version))
        {
            return new BrowserRuntimeInfo
            {
                IsSupported = true,
                IsAvailable = true,
                Version = version,
            };
        }
        return new BrowserRuntimeInfo
        {
            IsSupported = true,
            IsAvailable = false,
            UnavailableReason = "缺少 WebView2 运行时",
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserProfileInfo> DiscoverProfiles()
    {
        List<BrowserProfileInfo> profiles = new List<BrowserProfileInfo>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            return profiles;
        }
        AddBrowserProfiles(profiles, "Edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data"));
        AddBrowserProfiles(profiles, "Chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data"));
        return profiles;
    }

    /// <inheritdoc />
    public bool OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取 WebView2 Evergreen 运行时版本号；未安装返回空字符串。</summary>
    public static string DetectWebView2Version()
    {
        try
        {
            string[] registryPaths = new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + WebView2ClientId,
                @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + WebView2ClientId,
            };
            foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                foreach (string subPath in registryPaths)
                {
                    using RegistryKey? baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using RegistryKey? clientKey = baseKey.OpenSubKey(subPath);
                    string? version = clientKey?.GetValue("pv") as string;
                    if (!string.IsNullOrWhiteSpace(version) && version != "0.0.0.0")
                    {
                        return version!.Trim();
                    }
                }
            }
        }
        catch
        {
            // 注册表不可读时继续尝试目录探测
        }

        // 目录探测兜底：%ProgramFiles(x86)%\Microsoft\EdgeWebView\Application\<version>\msedgewebview2.exe
        try
        {
            string[] roots = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "EdgeWebView", "Application"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "EdgeWebView", "Application"),
            };
            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }
                foreach (string directory in Directory.EnumerateDirectories(root).OrderByDescending(item => item, StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(Path.Combine(directory, "msedgewebview2.exe")))
                    {
                        return Path.GetFileName(directory);
                    }
                }
            }
        }
        catch
        {
            // 探测失败视为未安装
        }
        return string.Empty;
    }

    private static void AddBrowserProfiles(List<BrowserProfileInfo> profiles, string browser, string userDataDirectory)
    {
        try
        {
            if (!Directory.Exists(userDataDirectory))
            {
                return;
            }
            IEnumerable<string> directories = Directory.EnumerateDirectories(userDataDirectory)
                .Where(path =>
                {
                    string name = Path.GetFileName(path);
                    return string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(path => string.Equals(Path.GetFileName(path), "Default", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
            {
                string bookmarksPath = Path.Combine(directory, "Bookmarks");
                string backupPath = Path.Combine(directory, "Bookmarks.bak");
                if (!File.Exists(bookmarksPath) && !File.Exists(backupPath))
                {
                    continue;
                }
                string profileId = Path.GetFileName(directory);
                profiles.Add(new BrowserProfileInfo
                {
                    Browser = browser,
                    ProfileId = profileId,
                    ProfileName = ReadProfileDisplayName(directory, profileId),
                    BookmarksPath = bookmarksPath,
                    BackupPath = backupPath,
                });
            }
        }
        catch
        {
            // 单个浏览器目录不可读时跳过，不影响另一个浏览器
        }
    }

    /// <summary>从同目录 Preferences 读取配置文件显示名；读取失败回退目录名。</summary>
    private static string ReadProfileDisplayName(string directory, string fallback)
    {
        try
        {
            string preferencesPath = Path.Combine(directory, "Preferences");
            if (!File.Exists(preferencesPath))
            {
                return fallback;
            }
            using FileStream stream = new FileStream(preferencesPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("profile", out System.Text.Json.JsonElement profile)
                && profile.ValueKind == System.Text.Json.JsonValueKind.Object
                && profile.TryGetProperty("name", out System.Text.Json.JsonElement name)
                && name.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? value = name.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value!.Trim();
                }
            }
        }
        catch
        {
            // 忽略读取失败
        }
        return fallback;
    }
}
