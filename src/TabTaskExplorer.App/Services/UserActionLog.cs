using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TabTaskExplorer.App.ViewModels;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 用户操作与程序响应的统一日志入口：把零散的业务日志补成一条可检索的
/// 「用户操作 → 程序响应（成功 / 失败 / 未变化）」轨迹，全部写入现有 ui-日期.log 文件。
/// 只在操作产生实际效果或状态变化时调用，不在鼠标移动、滚轮每像素等高频事件里无条件落盘。
/// </summary>
public static class UserActionLog
{
    /// <summary>统一事件名，便于在日志查看器中按 [事件=用户操作响应] 过滤。</summary>
    public const string EventName = "用户操作响应";

    /// <summary>记录一次已产生效果或明确结果的用户操作。</summary>
    /// <param name="operation">用户操作名称（如「拖动表头列宽」「点击右键菜单项」）。</param>
    /// <param name="view">操作发生的视图或窗口（如「文件列表」「标签栏」「地址栏」）。</param>
    /// <param name="target">操作对象（如列序号、菜单项名称、标签标题、目标路径）。</param>
    /// <param name="result">结果：成功 / 失败 / 未变化 / 已忽略。</param>
    /// <param name="response">程序响应描述（成功时的实际效果，失败时的原因）。</param>
    /// <param name="detail">可选补充字段（起止列宽、选中项、快捷键名称等）。</param>
    public static void Record(string operation, string view, string target, string result, string response, string? detail = null)
    {
        string safeOperation = string.IsNullOrEmpty(operation) ? "未命名操作" : operation;
        string safeView = string.IsNullOrEmpty(view) ? "未标明视图" : view;
        string safeTarget = string.IsNullOrEmpty(target) ? "无" : target;
        string safeResult = string.IsNullOrEmpty(result) ? "成功" : result;
        string safeResponse = string.IsNullOrEmpty(response) ? "已处理" : response;
        string line = "用户操作=" + safeOperation
            + " 视图=" + safeView
            + " 对象=" + safeTarget
            + " 结果=" + safeResult
            + " 程序响应=" + safeResponse;
        if (!string.IsNullOrEmpty(detail))
        {
            line += " 详情=" + detail;
        }
        UiLogger.LogInfo(LogCategories.Ui, EventName, line);
    }

    /// <summary>记录一次成功且产生状态变化的操作。</summary>
    public static void Success(string operation, string view, string target, string response, string? detail = null)
    {
        Record(operation, view, target, "成功", response, detail);
    }

    /// <summary>记录一次失败或被拒绝的操作。</summary>
    public static void Failure(string operation, string view, string target, string response, string? detail = null)
    {
        Record(operation, view, target, "失败", response, detail);
    }

    /// <summary>记录一次没有造成状态变化的操作（如原地拖动、空输入）。</summary>
    public static void NoChange(string operation, string view, string target, string response, string? detail = null)
    {
        Record(operation, view, target, "未变化", response, detail);
    }

    /// <summary>
    /// 菜单项点击的统一响应日志：写明菜单名称、所在视图、触发时的选中条目，
    /// 通过全局 MenuItem.ClickEvent 类处理器覆盖窗口菜单、上下文菜单与二级菜单。
    /// </summary>
    public static void RecordMenuItemClick(MenuItem item)
    {
        string menuName = item.Header?.ToString() ?? item.Tag?.ToString() ?? "未命名菜单项";
        string view = "菜单栏";
        string selection = "无";
        MainWindowViewModel? mainViewModel = null;
        Visual? current = item;
        while (current != null)
        {
            if (current is Window window)
            {
                view = string.IsNullOrEmpty(window.Title) ? window.GetType().Name : window.Title;
                mainViewModel = window.DataContext as MainWindowViewModel;
                break;
            }
            current = current.GetVisualParent() as Visual;
        }
        if (mainViewModel != null)
        {
            FileTabViewModel? fileTab = mainViewModel.SelectedTab as FileTabViewModel;
            if (fileTab != null)
            {
                List<FileRow> selected = fileTab.GetCheckedRows();
                selection = selected.Count == 0
                    ? "当前目录=" + (string.IsNullOrEmpty(fileTab.CurrentPath) ? "此电脑" : fileTab.CurrentPath)
                    : "选中数=" + selected.Count + " 首项=" + selected[0].DisplayName;
            }
        }
        Success("点击菜单项", view, menuName, "已触发菜单命令", "触发时对象=" + selection);
    }
}
