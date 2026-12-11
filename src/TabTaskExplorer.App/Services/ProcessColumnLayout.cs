using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 进程表列布局附加行为：按稳定列标识设置表头与行单元格的网格位置和可见性。
/// 列宽仍由现有 ColumnResize 附加属性同步；本行为只在列顺序或可见版本变化时执行。
/// </summary>
public static class ProcessColumnLayout
{
    /// <summary>控件对应的稳定列标识。</summary>
    public static readonly AttachedProperty<string> IdProperty =
        AvaloniaProperty.RegisterAttached<Control, string>("Id", typeof(ProcessColumnLayout), string.Empty);

    /// <summary>视图模型的列布局版本；变化时重新排列当前网格。</summary>
    public static readonly AttachedProperty<int> VersionProperty =
        AvaloniaProperty.RegisterAttached<Grid, int>("Version", typeof(ProcessColumnLayout), 0);

    static ProcessColumnLayout()
    {
        VersionProperty.Changed.AddClassHandler<Grid>(OnVersionChanged);
    }

    /// <summary>读取列标识。</summary>
    /// <param name="element">控件。</param>
    /// <returns>列标识。</returns>
    public static string GetId(Control element)
    {
        return element.GetValue(IdProperty);
    }

    /// <summary>写入列标识。</summary>
    /// <param name="element">控件。</param>
    /// <param name="value">列标识。</param>
    public static void SetId(Control element, string value)
    {
        element.SetValue(IdProperty, value);
    }

    /// <summary>读取列布局版本。</summary>
    /// <param name="element">网格。</param>
    /// <returns>版本号。</returns>
    public static int GetVersion(Grid element)
    {
        return element.GetValue(VersionProperty);
    }

    /// <summary>写入列布局版本。</summary>
    /// <param name="element">网格。</param>
    /// <param name="value">版本号。</param>
    public static void SetVersion(Grid element, int value)
    {
        element.SetValue(VersionProperty, value);
    }

    /// <summary>版本变化时立即重排；尚未加载的行在加载后再执行一次。</summary>
    private static void OnVersionChanged(Grid grid, AvaloniaPropertyChangedEventArgs e)
    {
        Apply(grid);
    }

    /// <summary>把网格中的命名列按视图模型的当前顺序与隐藏集合重新布局。</summary>
    /// <param name="grid">表头或数据行网格。</param>
    public static void Apply(Grid grid)
    {
        ProcessPanelViewModel? viewModel = grid.DataContext as ProcessPanelViewModel;
        if (viewModel == null)
        {
            ListBox? listBox = grid.FindAncestorOfType<ListBox>();
            viewModel = listBox?.DataContext as ProcessPanelViewModel;
        }
        if (viewModel == null)
        {
            // 虚拟化行刚创建时数据上下文可能尚未继承，加载完成后再处理。
            grid.Loaded -= OnGridLoaded;
            grid.Loaded += OnGridLoaded;
            return;
        }

        IReadOnlyList<string> visibleColumns = viewModel.GetVisibleColumns();
        Dictionary<string, int> positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < visibleColumns.Count; index++)
        {
            positions[visibleColumns[index]] = index;
        }

        foreach (Control child in grid.Children)
        {
            string id = GetId(child);
            if (id.Length == 0)
            {
                continue;
            }
            int position;
            if (positions.TryGetValue(id, out position))
            {
                Grid.SetColumn(child, position);
                child.IsVisible = true;
            }
            else
            {
                child.IsVisible = false;
            }
        }

        string[] widths = viewModel.ColumnWidths.Split(',');
        if (widths.Length != visibleColumns.Count)
        {
            List<string> fallbackWidths = new List<string>();
            foreach (string column in visibleColumns)
            {
                fallbackWidths.Add(ProcessTableColumns.GetDefaultWidth(column).ToString());
            }
            widths = fallbackWidths.ToArray();
        }
        try
        {
            grid.ColumnDefinitions = new ColumnDefinitions(string.Join(",", widths));
        }
        catch (Exception exception)
        {
            UiLogger.LogError("进程监控", "应用进程列布局失败：列宽字符串无法解析 列宽=" + viewModel.ColumnWidths, exception);
        }

        if (ColumnResize.GetEnabled(grid))
        {
            ColumnResize.RefreshThumbs(grid);
        }
    }

    /// <summary>网格加载完成后补做布局，防止虚拟化容器创建时取不到视图模型。</summary>
    private static void OnGridLoaded(object? sender, RoutedEventArgs e)
    {
        Grid? grid = sender as Grid;
        if (grid == null)
        {
            return;
        }
        grid.Loaded -= OnGridLoaded;
        Apply(grid);
    }
}
