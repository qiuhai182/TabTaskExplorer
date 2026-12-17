using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.App.Views;

/// <summary>Edge/Chrome 书签导入对话框：选择浏览器配置文件并显示导入统计。</summary>
public partial class BrowserBookmarkImportDialog : Window
{
    private readonly IBrowserBookmarkImporter importer;
    private readonly IBrowserBookmarkStore store;
    private readonly List<BrowserProfileInfo> profiles = new List<BrowserProfileInfo>();

    public BrowserBookmarkImportDialog()
    {
        this.InitializeComponent();
    }

    public BrowserBookmarkImportDialog(IBrowserBookmarkImporter importer, IBrowserBookmarkStore store)
        : this()
    {
        this.importer = importer;
        this.store = store;
        this.LoadProfiles();
    }

    private void LoadProfiles()
    {
        this.profiles.Clear();
        this.profiles.AddRange(this.importer.DiscoverProfiles());
        this.ProfileList.ItemsSource = this.profiles;
        if (this.profiles.Count > 0)
        {
            this.ProfileList.SelectedIndex = 0;
            this.ResultText.Text = "检测到 " + this.profiles.Count + " 个可导入的浏览器配置文件。";
        }
        else
        {
            this.ImportButton.IsEnabled = false;
            this.ResultText.Text = "未检测到 Edge 或 Chrome 的书签文件。请确认浏览器已安装并至少创建过书签。";
        }
    }

    private void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (this.ProfileList.SelectedItem is not BrowserProfileInfo profile)
        {
            this.ResultText.Text = "请先选择一个浏览器配置文件。";
            return;
        }
        this.ResultText.Text = "正在导入 " + profile.DisplayText + " …";
        BrowserImportResult result = this.importer.Import(profile, this.store);
        if (!result.Success)
        {
            this.ResultText.Text = "导入失败：" + result.Message;
            return;
        }
        string summary = "导入完成（" + result.Source + " · " + result.ProfileName + "）：新增 "
            + result.Added + " 项，跳过 " + result.Skipped + " 项，失败 " + result.Failed + " 项。";
        if (result.UsedBackup)
        {
            summary += " 主书签文件不可用，已使用 Bookmarks.bak 备份导入。";
        }
        if (!string.IsNullOrEmpty(result.Message))
        {
            summary += " " + result.Message;
        }
        this.ResultText.Text = summary;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        this.Close();
    }
}
