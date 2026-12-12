using System.Windows;
using System.Windows.Controls;

namespace FenceDesk.Services;

/// <summary>
/// 跟踪当前打开的工具提示（ToolTip）。
/// WPF 的 ToolTip 是独立的弹出窗口，把围栏画布 Collapsed 并不会把它一起收起来，
/// 所以「围栏自动隐藏 / 隐藏围栏」时要主动关掉，否则会留下一个孤零零的悬浮窗。
/// </summary>
public static class ToolTipTracker
{
    private static readonly List<WeakReference<ToolTip>> Open = new();
    private static bool _registered;

    /// <summary>应用启动时注册一次（类处理器，对所有 ToolTip 生效）。</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;

        EventManager.RegisterClassHandler(
            typeof(ToolTip),
            ToolTip.OpenedEvent,
            new RoutedEventHandler(OnToolTipOpened));
    }

    private static void OnToolTipOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip tip) return;

        Open.RemoveAll(w => !w.TryGetTarget(out _));
        if (Open.Any(w => w.TryGetTarget(out var existing) && ReferenceEquals(existing, tip))) return;

        Open.Add(new WeakReference<ToolTip>(tip));
        tip.Closed += (s, _) =>
        {
            if (s is not ToolTip closed) return;
            Open.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, closed));
        };
    }

    /// <summary>关掉所有还开着的工具提示。</summary>
    public static void CloseAll()
    {
        foreach (var reference in Open.ToList())
        {
            if (!reference.TryGetTarget(out var tip)) continue;
            try
            {
                tip.IsOpen = false;
            }
            catch
            {
                // 已经关闭或已释放，忽略
            }
        }

        Open.Clear();
    }
}
