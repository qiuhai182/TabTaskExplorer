using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 全局下拉框滚轮闸门：未展开的 ComboBox 不响应鼠标滚轮，避免误改当前选中项；
/// 下拉展开时保留滚轮滚动选项列表的能力。由 App.axaml 的全局样式统一附加到所有 ComboBox。
/// </summary>
public sealed class ComboBoxWheelGate
{
    /// <summary>是否启用滚轮闸门（全局样式设为 True）。</summary>
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<ComboBoxWheelGate, ComboBox, bool>("Enabled", false);

    private static readonly AttachedProperty<bool> HookedProperty =
        AvaloniaProperty.RegisterAttached<ComboBoxWheelGate, ComboBox, bool>("Hooked", false);

    static ComboBoxWheelGate()
    {
        EnabledProperty.Changed.AddClassHandler<ComboBox>(OnEnabledChanged);
    }

    public static bool GetEnabled(ComboBox element)
    {
        return element.GetValue(EnabledProperty);
    }

    public static void SetEnabled(ComboBox element, bool value)
    {
        element.SetValue(EnabledProperty, value);
    }

    private static void OnEnabledChanged(ComboBox box, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not bool enabled || !enabled || box.GetValue(HookedProperty))
        {
            return;
        }
        box.SetValue(HookedProperty, true);
        // 隧道阶段先于 ComboBox 自身的 OnPointerWheelChanged，未展开时直接标记已处理
        box.AddHandler(InputElement.PointerWheelChangedEvent,
            new EventHandler<PointerWheelEventArgs>(OnPointerWheelChanged),
            RoutingStrategies.Tunnel, true);
    }

    private static void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ComboBox box || box.IsDropDownOpen)
        {
            return;
        }
        // 未展开时不改选中值，但把滚轮交给最近的可滚动容器（例如设置页的快捷键列表或页面滚动区）
        ScrollViewer? viewer = box.FindAncestorOfType<ScrollViewer>();
        if (viewer != null)
        {
            double maximumOffset = Math.Max(0.0, viewer.Extent.Height - viewer.Viewport.Height);
            double targetOffset = viewer.Offset.Y - (e.Delta.Y * 48.0);
            targetOffset = Math.Max(0.0, Math.Min(maximumOffset, targetOffset));
            viewer.Offset = new Vector(viewer.Offset.X, targetOffset);
        }
        e.Handled = true;
    }
}
