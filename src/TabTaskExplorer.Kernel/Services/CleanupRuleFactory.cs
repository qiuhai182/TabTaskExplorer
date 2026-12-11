using System;
using System.Collections.Generic;
using System.IO;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>创建保守的内置清理规则。所有路径均为明确目录，不包含整盘或系统位置。</summary>
public static class CleanupRuleFactory
{
    /// <summary>
    /// 创建默认规则。可显式传入临时/程序数据根，供测试使用临时目录；不会访问真实用户文件，
    /// 除非调用方使用默认参数执行扫描。
    /// </summary>
    /// <param name="userTempDirectory">用户 TEMP；默认 <see cref="Path.GetTempPath"/>。</param>
    /// <param name="applicationDataDirectory">漫游应用数据根；默认 %APPDATA%。</param>
    /// <param name="localApplicationDataDirectory">本地应用数据根；默认 %LOCALAPPDATA%。</param>
    /// <param name="includeDeveloperCaches">是否加入 NuGet/npm/pip 重建缓存；加入后仍默认不选。</param>
    public static IReadOnlyList<CleanupRule> CreateDefaultRules(
        string? userTempDirectory = null,
        string? applicationDataDirectory = null,
        string? localApplicationDataDirectory = null,
        bool includeDeveloperCaches = false)
    {
        string appData = string.IsNullOrWhiteSpace(applicationDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : applicationDataDirectory.Trim();
        string localAppData = string.IsNullOrWhiteSpace(localApplicationDataDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localApplicationDataDirectory.Trim();
        string temp = string.IsNullOrWhiteSpace(userTempDirectory)
            ? Path.GetTempPath()
            : userTempDirectory.Trim();

        List<CleanupRule> rules = new List<CleanupRule>();
        Add(rules, "user-temp", "用户临时文件", temp, 30, CleanupRisk.Low, true, false);

        if (!string.IsNullOrWhiteSpace(appData))
        {
            string ownData = Path.Combine(appData, "TabTaskExplorer");
            Add(rules, "own-logs", "本程序旧日志", Path.Combine(ownData, "logs"), 30,
                CleanupRisk.Low, true, false);
            Add(rules, "own-roaming-cache", "本程序旧配置缓存", Path.Combine(ownData, "cache"), 30,
                CleanupRisk.Low, true, false);
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string ownData = Path.Combine(localAppData, "TabTaskExplorer");
            Add(rules, "own-cache", "本程序旧缓存", Path.Combine(ownData, "cache"), 30,
                CleanupRisk.Low, true, false);
            Add(rules, "own-thumbnails", "本程序旧缩略图缓存", Path.Combine(ownData, "thumbnails"), 30,
                CleanupRisk.Low, true, false);

            if (includeDeveloperCaches)
            {
                Add(rules, "dev-nuget-http", "NuGet HTTP 缓存（可选）",
                    Path.Combine(localAppData, "NuGet", "v3-cache"), 30,
                    CleanupRisk.Caution, false, true);
                Add(rules, "dev-npm", "npm 缓存（可选）",
                    Path.Combine(localAppData, "npm-cache"), 30,
                    CleanupRisk.Caution, false, true);
                Add(rules, "dev-pip", "pip 缓存（可选）",
                    Path.Combine(localAppData, "pip", "Cache"), 30,
                    CleanupRisk.Caution, false, true);
            }
        }

        return rules;
    }

    private static void Add(List<CleanupRule> rules, string id, string name, string root,
        int ageDays, CleanupRisk risk, bool selected, bool developer)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        rules.Add(new CleanupRule
        {
            Id = id,
            DisplayName = name,
            RootPath = root,
            MinimumAgeDays = Math.Max(30, ageDays),
            Risk = risk,
            DefaultSelected = selected && risk == CleanupRisk.Low && !developer,
            IsDeveloperCache = developer,
            Recurse = true,
        });
    }
}
