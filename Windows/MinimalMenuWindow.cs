using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using FenceDesk.Models;
using FenceDesk.Services;

namespace FenceDesk.Windows;

/// <summary>
/// 简约模式的贴边菜单（Atrium 风格）：
/// - 左右边缘：竖向弧形毛玻璃菜单，高度等于工作区（屏幕高度减任务栏）；
/// - 顶部菜单已取消，仅由左/右边缘触发（代码里保留的横向布局分支当前不再使用）；
/// - 分类沿弧线旋转，选中的分类始终在中间；应用列表无背景、选中项清晰，其余渐淡渐模糊；
/// - 支持鼠标移动/悬停、滚轮、全局键盘导航、弹出和收入动画。
/// </summary>
public sealed class MinimalMenuWindow : Window
{
    public enum MenuEdge { Left, Right, Top }

    private const double SideArcWidth = 196;
    private const double SideListWidth = 236;
    private const double SideWindowWidth = SideArcWidth + SideListWidth;
    private const double CategoryItemWidth = 160;
    private const double CategoryItemHeight = 42;
    private const double AppItemWidth = 212;
    private const double AppItemHeight = 40;
    private const double AppPanelWidth = 224;
    private const double TopArcThickness = 230;
    private const double AppSpacing = 42;
    // 超出这个偏移量的行已经完全淡出/模糊，直接折叠不渲染，避免几十行同时套模糊特效拖慢弹出动画。
    private const double MaxRenderedOffset = 4.6;

    private readonly MainWindow _host;
    private readonly List<FenceModel> _fences;
    private readonly MenuEdge _edge;
    private readonly bool _horizontal;
    private readonly double _centerX;
    private readonly double _centerY;
    private readonly double _catSpacing;
    private readonly double _catCenterY;

    private readonly Grid _root;
    private readonly Canvas _categoryCanvas;
    private readonly Canvas _appCanvas;
    private readonly Grid _appPanel;
    private readonly double _appPanelHeight;
    private readonly ScaleTransform _rootScale = new(1, 1);
    private readonly TranslateTransform _rootTranslate = new();
    private readonly ScaleTransform _arcScale = new(1, 1);
    private readonly TranslateTransform _appTranslate = new();
    private readonly List<CategoryVisual> _categoryVisuals = new();
    private readonly List<AppVisual> _appVisuals = new();
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _leaveTimer;
    private DateTime _lastTick;

    private int _categoryIndex;
    private int _itemIndex;
    private bool _inSubmenu;
    private bool _mouseOver;
    private bool _keyboardMode;
    private bool _closing;
    private bool _dismissing;
    private bool _moving = true;
    private bool _hoverLocked;
    private int _hoverLockKind;
    private int _hoverLockSlot = int.MinValue;
    private int _hoverCandidateSlot = int.MinValue;
    private int _hoverCandidateKind;
    private DateTime _hoverSinceUtc;
    private double _lastHoverX = double.NaN;
    private double _lastHoverY = double.NaN;
    private double _popProgress;
    private double _appProgress;
    private FenceItemModel? _pendingLaunch;
    private readonly DateTime _openedUtc = DateTime.UtcNow;

    private sealed class CategoryVisual
    {
        public required Border Root { get; init; }
        public required TextBlock Title { get; init; }
        public required BlurEffect Blur { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public double Offset { get; set; }
        public double AppliedOffset { get; set; } = double.NaN;
        public bool IsOnScreen { get; set; }
    }

    private sealed class AppVisual
    {
        public required Border Root { get; init; }
        public required TextBlock Name { get; init; }
        public required TextBlock Shadow { get; init; }
        public required BlurEffect Blur { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public double Offset { get; set; }
        public double AppliedOffset { get; set; } = double.NaN;
        public bool IsOnScreen { get; set; }
    }

    public MinimalMenuWindow(MainWindow host, IReadOnlyList<FenceModel> fences, MenuEdge edge,
        double anchorX, double anchorY, bool keyboardMode)
    {
        _host = host;
        _fences = fences.Where(f => !f.IsHidden && !f.IsPortal && f.Items.Count > 0).ToList();
        _edge = edge;
        _horizontal = edge == MenuEdge.Top;
        _keyboardMode = keyboardMode;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        Focusable = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Title = "FenceDesk 简约模式";

        var workArea = SystemParameters.WorkArea;
        if (_horizontal)
        {
            Width = Math.Max(600, workArea.Width);
            Height = workArea.Height;
            _centerX = Width / 2;
            _centerY = Height / 2;
            _catCenterY = 98;
            _catSpacing = _fences.Count <= 1
                ? 120
                : Math.Min(120, (Width - 240) / (2.0 * (_fences.Count - 1)));
        }
        else
        {
            Width = SideWindowWidth;
            Height = workArea.Height;
            _centerX = SideArcWidth / 2;
            _centerY = Height / 2;
            _catCenterY = _centerY;
            _catSpacing = _fences.Count <= 1
                ? 70
                : Math.Min(68, (Height - 150) / (2.0 * (_fences.Count - 1)));
        }

        _root = new Grid
        {
            Width = Width,
            Height = Height,
            Background = Brushes.Transparent,
        };
        _root.RenderTransformOrigin = edge switch
        {
            MenuEdge.Left => new Point(0, 0.5),
            MenuEdge.Right => new Point(1, 0.5),
            _ => new Point(0.5, 0),
        };
        _root.RenderTransform = new TransformGroup { Children = { _rootScale, _rootTranslate } };

        if (_horizontal)
        {
            _categoryCanvas = new Canvas
            {
                Width = Width,
                Height = Height,
                Background = Brushes.Transparent,
                ClipToBounds = false,
                RenderTransformOrigin = new Point(0.5, 0),
                RenderTransform = _arcScale,
            };
            _appCanvas = new Canvas
            {
                Width = Width,
                Height = Height,
                Background = Brushes.Transparent,
                ClipToBounds = false,
                RenderTransform = _appTranslate,
            };
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Width) });
            Grid.SetColumn(_categoryCanvas, 0);
            Grid.SetColumn(_appCanvas, 0);
        }
        else
        {
            _categoryCanvas = new Canvas
            {
                Width = SideArcWidth,
                Height = Height,
                Background = Brushes.Transparent,
                ClipToBounds = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _arcScale,
            };
            _appCanvas = new Canvas
            {
                Width = SideListWidth,
                Height = Height,
                Background = Brushes.Transparent,
                ClipToBounds = false,
                RenderTransform = _appTranslate,
            };
            var arcColumn = new ColumnDefinition { Width = new GridLength(SideArcWidth) };
            var listColumn = new ColumnDefinition { Width = new GridLength(SideListWidth) };
            if (edge == MenuEdge.Right)
            {
                _root.ColumnDefinitions.Add(listColumn);
                _root.ColumnDefinitions.Add(arcColumn);
                Grid.SetColumn(_appCanvas, 0);
                Grid.SetColumn(_categoryCanvas, 1);
            }
            else
            {
                _root.ColumnDefinitions.Add(arcColumn);
                _root.ColumnDefinitions.Add(listColumn);
                Grid.SetColumn(_categoryCanvas, 0);
                Grid.SetColumn(_appCanvas, 1);
            }
        }

        _root.Children.Add(_categoryCanvas);
        _root.Children.Add(_appCanvas);
        Content = _root;

        _appPanelHeight = Math.Min(450.0, Math.Max(180.0, Height - 100));
        _appPanel = CreateAppPanel(_appPanelHeight);
        Canvas.SetLeft(_appPanel, _horizontal ? _centerX - AppPanelWidth / 2 : 0);
        Canvas.SetTop(_appPanel, _centerY - _appPanelHeight / 2);
        _appCanvas.Children.Add(_appPanel);

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _tickTimer.Tick += (_, _) => Tick();
        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            if (_keyboardMode) return;
            // 菜单在光标下方直接弹出时，WPF 不一定立刻派发 MouseEnter；
            // 以真实光标位置为准，避免弹出后立刻被误判为“移出菜单”而收起。
            if (IsCursorOverMenu())
            {
                _mouseOver = true;
                return;
            }
            Dismiss();
        };

        BuildArcShape();
        BuildCategoryVisuals();
        if (_fences.Count > 0)
        {
            _categoryIndex = 0;
            RebuildSubmenu();
        }

        _root.Opacity = 0;
        _appCanvas.Opacity = 0;

        Loaded += (_, _) =>
        {
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero) NativeMethods.SetForegroundWindow(handle);
                Activate();
                Focus();
            }
            catch
            {
                // 焦点被前台锁拦住时仍可鼠标/全局键盘操作
            }

            if (!_keyboardMode)
            {
                _mouseOver = IsMouseOver || IsCursorOverMenu();
                if (!_mouseOver) _leaveTimer.Start();
            }

            var pointer = GetCursorIn(_root);
            _lastHoverX = pointer.X;
            _lastHoverY = pointer.Y;
            _lastTick = DateTime.UtcNow;
            _popProgress = 0;
            _appProgress = 0;
            _moving = true;
            _tickTimer.Start();
        };

        _root.MouseEnter += (_, _) =>
        {
            _mouseOver = true;
            _leaveTimer.Stop();
        };
        _root.MouseLeave += (_, _) =>
        {
            _mouseOver = false;
            if (!_keyboardMode) _leaveTimer.Start();
        };
        _root.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_dismissing) return;
            // 窗口为了贴边和布局可能比可见菜单更大（上边缘菜单尤其如此），
            // 点在透明空白处也应该像“点了菜单外面”一样收起，而不是被透明窗口吞掉。
            if (IsMenuRowSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            Dismiss();
        };
        PreviewMouseWheel += OnPreviewMouseWheel;
        PreviewKeyDown += (_, e) =>
        {
            _keyboardMode = true;
            if (HandleNavigationKey(e.Key)) e.Handled = true;
        };

        Closing += (_, _) =>
        {
            _closing = true;
            _tickTimer.Stop();
            _leaveTimer.Stop();
        };
        Deactivated += (_, _) =>
        {
            // 刚 Show 时前台切换可能产生一次抖动，不因此把刚弹出的菜单收掉。
            if (!_closing && !_dismissing &&
                (DateTime.UtcNow - _openedUtc).TotalMilliseconds > 320)
            {
                Dismiss();
            }
        };

        var screenW = SystemParameters.PrimaryScreenWidth;
        switch (edge)
        {
            case MenuEdge.Left:
                Left = workArea.Left;
                Top = workArea.Top;
                break;
            case MenuEdge.Right:
                Left = workArea.Left + workArea.Width - Width;
                Top = workArea.Top;
                break;
            default:
                Left = workArea.Left;
                Top = workArea.Top;
                break;
        }
    }

    /// <summary>
    /// 读取真实光标在指定元素内的坐标。不用 Mouse.GetPosition：新窗口尚未收到
    /// WPF 鼠标消息时它可能返回过期位置（右侧贴边时曾因此被误判为鼠标移出）。
    /// </summary>
    private static Point GetCursorIn(FrameworkElement element)
    {
        if (NativeMethods.GetCursorPos(out var pt))
        {
            try
            {
                return element.PointFromScreen(new Point(pt.X, pt.Y));
            }
            catch
            {
                // 窗口布局完成前退回到 WPF 的位置。
            }
        }
        return Mouse.GetPosition(element);
    }

    /// <summary>
    /// 二级应用列表的“隐藏围栏框”：淡色毛玻璃底板 + 细亮边 + 顶部高光。
    /// 比主菜单弧形更低调，但足以把应用列表框成一个完整的围栏区域。
    /// </summary>
    private static Grid CreateAppPanel(double height)
    {
        var panel = new Grid
        {
            Width = AppPanelWidth,
            Height = height,
        };

        var body = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x32, 0x0D, 0x13, 0x1D), 0.0),
                    new(Color.FromArgb(0x24, 0x0A, 0x0F, 0x17), 0.45),
                    new(Color.FromArgb(0x16, 0x08, 0x0B, 0x12), 1.0),
                }, new Point(0, 0), new Point(0, 1)),
            BorderBrush = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF), 0.0),
                    new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0.5),
                    new(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 1.0),
                }, new Point(0, 0), new Point(0, 1)),
        };

        var highlight = new Border
        {
            Height = 50,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, 1, 1, 0),
            CornerRadius = new CornerRadius(17, 17, 0, 0),
            IsHitTestVisible = false,
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 0.0),
                    new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
                }, new Point(0, 0), new Point(0, 1)),
        };

        panel.Children.Add(body);
        panel.Children.Add(highlight);
        return panel;
    }

    /// <summary>用当前真实光标位置判断是否仍在菜单窗口内（不依赖 MouseEnter 是否已派发）。</summary>
    private bool IsCursorOverMenu()
    {
        try
        {
            var pos = GetCursorIn(this);
            // 贴边菜单的窗口边缘正好压在屏幕边缘上，右边/下边的光标坐标可能
            // 恰好等于窗口边界（甚至因取整多出 1px），留 3px 容差避免刚弹出就被判“移出”。
            const double margin = 3;
            return pos.X >= -margin && pos.Y >= -margin &&
                   pos.X <= ActualWidth + margin && pos.Y <= ActualHeight + margin;
        }
        catch
        {
            return _mouseOver;
        }
    }

    private bool IsMenuRowSource(DependencyObject? source)
    {
        while (source is not null && !ReferenceEquals(source, _root))
        {
            if (source is FrameworkElement { Tag: "menu-row" }) return true;
            try
            {
                source = source is Visual
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
            }
            catch
            {
                return true;
            }
        }
        return false;
    }

    private void BuildArcShape()
    {
        var w = _horizontal ? Width : SideArcWidth;
        var h = _horizontal ? TopArcThickness : Height;
        var geometry = BuildArcGeometry(w, h, _edge);
        var horizontal = _horizontal;

        var fill = new LinearGradientBrush
        {
            StartPoint = horizontal ? new Point(0, 0) : new Point(0, 0),
            EndPoint = horizontal ? new Point(1, 0) : new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00),
                new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0.16),
                new GradientStop(Color.FromArgb(0x86, 0xFF, 0xFF, 0xFF), 0.42),
                new GradientStop(Color.FromArgb(0x9A, 0xFF, 0xFF, 0xFF), 0.50),
                new GradientStop(Color.FromArgb(0x86, 0xFF, 0xFF, 0xFF), 0.58),
                new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0.84),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00),
            },
        };
        fill.Freeze();

        var stroke = new LinearGradientBrush
        {
            StartPoint = horizontal ? new Point(0, 0) : new Point(0, 0),
            EndPoint = horizontal ? new Point(1, 0) : new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00),
                new GradientStop(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 0.16),
                new GradientStop(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF), 0.50),
                new GradientStop(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 0.84),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00),
            },
        };
        stroke.Freeze();

        var shape = new Path
        {
            Data = geometry,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = 1.4,
            IsHitTestVisible = true,
        };
        Canvas.SetLeft(shape, 0);
        Canvas.SetTop(shape, 0);
        _categoryCanvas.Children.Add(shape);
    }

    private static Geometry BuildArcGeometry(double width, double height, MenuEdge edge)
    {
        if (edge == MenuEdge.Top)
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(width * 0.02, 0), true, true);
                ctx.BezierTo(new Point(width * 0.30, height * 0.70), new Point(width * 0.42, height),
                    new Point(width * 0.50, height), true, false);
                ctx.BezierTo(new Point(width * 0.58, height), new Point(width * 0.70, height * 0.70),
                    new Point(width * 0.98, 0), true, false);
                ctx.LineTo(new Point(width * 0.02, 0), true, false);
            }
            geometry.Freeze();
            return geometry;
        }

        var mirror = edge == MenuEdge.Right;
        Point P(double x, double y) => new(mirror ? width - x : x, y);

        var vertical = new StreamGeometry();
        using (var vctx = vertical.Open())
        {
            vctx.BeginFigure(P(0, height * 0.025), true, true);
            vctx.BezierTo(P(width * 0.52, height * 0.10), P(width, height * 0.31),
                P(width, height * 0.50), true, false);
            vctx.BezierTo(P(width, height * 0.69), P(width * 0.52, height * 0.90),
                P(0, height * 0.975), true, false);
            vctx.LineTo(P(0, height * 0.025), true, false);
        }
        vertical.Freeze();
        return vertical;
    }

    private void BuildCategoryVisuals()
    {
        _categoryVisuals.Clear();
        for (var i = 0; i < _fences.Count; i++)
        {
            var fence = _fences[i];
            var title = new TextBlock
            {
                Text = fence.Title,
                Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0x21, 0x2D)),
                FontSize = _horizontal ? 13.5 : 14.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = _horizontal ? 110 : 118,
            };
            var count = new TextBlock
            {
                Text = fence.Count.ToString(),
                Foreground = new SolidColorBrush(Color.FromRgb(0x3C, 0x4B, 0x5D)),
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(title, 0);
            Grid.SetColumn(count, 1);
            grid.Children.Add(title);
            grid.Children.Add(count);

            var blur = new BlurEffect { Radius = 0 };
            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(0);
            var border = new Border
            {
                Width = CategoryItemWidth,
                Height = CategoryItemHeight,
                Background = Brushes.Transparent,
                Child = grid,
                Effect = blur,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { scale, rotate } },
                Cursor = Cursors.Hand,
                Tag = "menu-row",
            };

            var index = i;
            // 悬停选择统一在 Tick 里按真实光标位置计算，避免行在指针下移动时反复触发。
            border.MouseLeftButtonUp += (_, _) =>
            {
                SelectCategory(index);
                _inSubmenu = fence.Items.Count > 0;
                _itemIndex = 0;
                SyncTargets();
                EnsureAnimating();
            };

            _categoryCanvas.Children.Add(border);
            _categoryVisuals.Add(new CategoryVisual
            {
                Root = border,
                Title = title,
                Blur = blur,
                Scale = scale,
                Rotate = rotate,
                Offset = i - _categoryIndex,
            });
        }

        ApplyCategoryPositions();
    }

    private void RebuildSubmenu()
    {
        _appVisuals.Clear();
        for (var i = _appCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_appCanvas.Children[i], _appPanel))
            {
                _appCanvas.Children.RemoveAt(i);
            }
        }

        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var fence = _fences[_categoryIndex];
        _itemIndex = Math.Clamp(_itemIndex, 0, Math.Max(0, fence.Items.Count - 1));
        if (fence.Items.Count == 0) return;

        for (var i = 0; i < fence.Items.Count; i++)
        {
            var item = fence.Items[i];

            var icon = new Image
            {
                Width = 26,
                Height = 26,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            icon.SetBinding(Image.SourceProperty, new Binding(nameof(FenceItemModel.Icon)) { Source = item });

            var fallback = new TextBlock
            {
                Text = item.ExtensionLabel,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xAE, 0xBF)),
                FontSize = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var iconHost = new Grid { Width = 26, Height = 26, VerticalAlignment = VerticalAlignment.Center };
            iconHost.Children.Add(fallback);
            iconHost.Children.Add(icon);

            // 用一层极简的文字副本代替 DropShadowEffect：白字在壁纸上仍然清楚，
            // 但省掉了每一行都要单独做一次离屏模糊阴影的开销。
            var shadow = new TextBlock
            {
                Text = item.DisplayName,
                Foreground = Brushes.Black,
                Opacity = 0.55,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 1, 0, 0),
                IsHitTestVisible = false,
            };

            var name = new TextBlock
            {
                Text = item.DisplayName,
                Foreground = Brushes.White,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(7, 0, 0, 0),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(iconHost, 0);
            Grid.SetColumn(shadow, 1);
            Grid.SetColumn(name, 1);
            grid.Children.Add(iconHost);
            grid.Children.Add(shadow);
            grid.Children.Add(name);

            var blur = new BlurEffect { Radius = 0 };
            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(0);
            var border = new Border
            {
                Width = AppItemWidth,
                Height = AppItemHeight,
                Background = Brushes.Transparent,
                Child = grid,
                Effect = blur,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { scale, rotate } },
                Cursor = Cursors.Hand,
                ToolTip = item.TooltipText,
                Tag = "menu-row",
            };

            var index = i;
            border.MouseLeftButtonUp += (_, _) =>
            {
                _itemIndex = index;
                LaunchSelected();
            };

            _appCanvas.Children.Add(border);
            _appVisuals.Add(new AppVisual
            {
                Root = border,
                Name = name,
                Shadow = shadow,
                Blur = blur,
                Scale = scale,
                Rotate = rotate,
                Offset = i - _itemIndex,
            });
        }

        _appProgress = 0;
        _appTranslate.X = _horizontal ? 0 : _edge == MenuEdge.Left ? -16 : _edge == MenuEdge.Right ? 16 : 0;
        _appTranslate.Y = _horizontal ? 14 : 0;
        ApplyAppPositions();
        _moving = true;
        EnsureAnimating();
    }

    private void SelectCategory(int index)
    {
        if (_fences.Count == 0) return;
        index = ((index % _fences.Count) + _fences.Count) % _fences.Count;
        if (index == _categoryIndex)
        {
            EnsureAnimating();
            return;
        }

        _categoryIndex = index;
        _itemIndex = 0;
        _inSubmenu = false;
        _moving = true;
        RebuildSubmenu();
        EnsureAnimating();
    }

    private void SyncTargets()
    {
        for (var i = 0; i < _categoryVisuals.Count; i++)
            _categoryVisuals[i].Offset = i - _categoryIndex;
        for (var i = 0; i < _appVisuals.Count; i++)
            _appVisuals[i].Offset = i - _itemIndex;
    }

    private void EnsureAnimating()
    {
        if (_closing) return;
        if (!_tickTimer.IsEnabled)
        {
            _lastTick = DateTime.UtcNow;
            _tickTimer.Start();
        }
    }

    /// <summary>播放收入动画后再真正关闭；菜单关闭后执行启动动作（如果有）。</summary>
    public void Dismiss(FenceItemModel? launchAfter = null)
    {
        if (_closing) return;
        if (launchAfter is not null) _pendingLaunch = launchAfter;
        if (_dismissing) return;
        _dismissing = true;
        _mouseOver = false;
        _leaveTimer.Stop();
        _lastTick = DateTime.UtcNow;
        _tickTimer.Start();
        LogService.Info("简约菜单：开始收入动画");
    }

    private void Tick()
    {
        if (_closing) return;
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.001, 0.05);
        _lastTick = now;

        if (_dismissing)
        {
            _popProgress = Math.Max(0, _popProgress - dt / 0.16);
            _appProgress = Math.Max(0, _appProgress - dt / 0.12);
        }
        else
        {
            _popProgress = Math.Min(1, _popProgress + dt / 0.22);
            _appProgress = Math.Min(1, _appProgress + dt / 0.18);
        }

        if (_dismissing && _popProgress <= 0 && _appProgress <= 0)
        {
            var pending = _pendingLaunch;
            _pendingLaunch = null;
            _closing = true;
            _tickTimer.Stop();
            Close();
            if (pending is not null) _host.LaunchItem(pending);
            return;
        }

        var popEase = _dismissing ? _popProgress : 1 - Math.Pow(1 - _popProgress, 3);
        _root.Opacity = popEase;
        var rootScale = 0.90 + 0.10 * popEase;
        _rootScale.ScaleX = rootScale;
        _rootScale.ScaleY = rootScale;
        _rootTranslate.X = _edge switch
        {
            MenuEdge.Left => -26 * (1 - popEase),
            MenuEdge.Right => 26 * (1 - popEase),
            _ => 0,
        };
        _rootTranslate.Y = _edge == MenuEdge.Top ? -24 * (1 - popEase) : 0;

        if (_horizontal)
        {
            _arcScale.ScaleX = 0.44 + 0.56 * popEase;
            _arcScale.ScaleY = 0.86 + 0.14 * popEase;
        }
        else
        {
            _arcScale.ScaleX = 0.86 + 0.14 * popEase;
            _arcScale.ScaleY = 0.44 + 0.56 * popEase;
        }

        var appEase = _dismissing ? _appProgress : 1 - Math.Pow(1 - _appProgress, 3);
        _appCanvas.Opacity = appEase;
        if (_horizontal)
        {
            _appTranslate.Y = 14 * (1 - appEase);
            _appTranslate.X = 0;
        }
        else
        {
            _appTranslate.X = _edge switch
            {
                MenuEdge.Left => -18 * (1 - appEase),
                MenuEdge.Right => 18 * (1 - appEase),
                _ => 0,
            };
            _appTranslate.Y = 0;
        }

        var moving = _popProgress < 1 || _appProgress < 1 || _dismissing;
        var k = 1 - Math.Exp(-dt * 14.0);

        for (var i = 0; i < _categoryVisuals.Count; i++)
        {
            var v = _categoryVisuals[i];
            var target = i - _categoryIndex;
            if (Math.Abs(target - v.Offset) > 0.0015)
            {
                v.Offset += (target - v.Offset) * k;
                moving = true;
            }
            else
            {
                v.Offset = target;
            }
            if (double.IsNaN(v.AppliedOffset) ||
                Math.Abs(v.AppliedOffset - v.Offset) > 0.0001)
            {
                ApplyCategoryPosition(v);
            }
        }

        for (var i = 0; i < _appVisuals.Count; i++)
        {
            var v = _appVisuals[i];
            var target = i - _itemIndex;
            if (Math.Abs(target - v.Offset) > 0.0015)
            {
                v.Offset += (target - v.Offset) * k;
                moving = true;
            }
            else
            {
                v.Offset = target;
            }
            if (double.IsNaN(v.AppliedOffset) ||
                Math.Abs(v.AppliedOffset - v.Offset) > 0.0001)
            {
                ApplyAppPosition(v);
            }
        }

        _moving = moving;
        if (moving)
        {
            // 转盘/弹出动画期间的指针位置不作为悬停候选；动画结束后必须重新移动鼠标才会触发。
            _hoverCandidateSlot = int.MinValue;
            _hoverCandidateKind = 0;
        }
        // 定时器保持运行：空闲时也用它按真实光标位置做悬停检测；
        // Tick 只在收起动画结束/窗口关闭时停止。
        else if (!_dismissing)
        {
            UpdateHover();
        }
    }

    /// <summary>
    /// 悬停/滑动选择：整个分类列和应用围栏框内都是判定区域，按光标所在“格位”选择该格对应的项，
    /// 不再要求光标精确压在图标或文字上（没有项目的空槽不响应）。
    /// 光标在同一格停留约 80ms 才选中；
    /// 选中后转盘转动，但指针仍处于同一格，锁定到指针移到另一格/另一列，
    /// 避免转盘自己转动时连续选中、一路滚到顶部或底部。
    /// </summary>
    private void UpdateHover()
    {
        if (_closing || _dismissing || _moving) return;
        var now = DateTime.UtcNow;
        var pos = GetCursorIn(_root);
        var moved = double.IsNaN(_lastHoverX) ||
                    Math.Abs(pos.X - _lastHoverX) + Math.Abs(pos.Y - _lastHoverY) > 1.25;
        if (moved)
        {
            _lastHoverX = pos.X;
            _lastHoverY = pos.Y;
        }

        var kind = 0;
        var slot = 0;
        var target = -1;
        if (_horizontal)
        {
            // 顶部横向布局当前已停用，保留同样的大区域判定以便日后启用。
            if (pos.Y <= TopArcThickness && _fences.Count > 0)
            {
                slot = (int)Math.Round((pos.X - _centerX) / Math.Max(1.0, _catSpacing));
                var row = _categoryIndex + slot;
                if (row >= 0 && row < _fences.Count)
                {
                    kind = 1;
                    target = row;
                }
            }
            else if (pos.Y > TopArcThickness && _categoryIndex >= 0 && _categoryIndex < _fences.Count &&
                     _fences[_categoryIndex].Items.Count > 0)
            {
                var itemCount = _fences[_categoryIndex].Items.Count;
                slot = (int)Math.Round((pos.Y - _centerY) / AppSpacing);
                var row = _itemIndex + slot;
                if (row >= 0 && row < itemCount)
                {
                    kind = 2;
                    target = row;
                }
            }
        }
        else
        {
            // 分类整列和应用围栏框内都是大判定区；按格位找最近的真实项，空槽不响应。
            var categoryPos = GetCursorIn(_categoryCanvas);
            var appPos = GetCursorIn(_appCanvas);
            if (categoryPos.X >= 0 && categoryPos.X <= SideArcWidth &&
                categoryPos.Y >= 0 && categoryPos.Y <= Height && _fences.Count > 0)
            {
                slot = (int)Math.Round((categoryPos.Y - _centerY) / Math.Max(1.0, _catSpacing));
                var row = _categoryIndex + slot;
                if (row >= 0 && row < _fences.Count)
                {
                    kind = 1;
                    target = row;
                }
            }
            else if (appPos.X >= 0 && appPos.X <= SideListWidth &&
                     appPos.Y >= _centerY - _appPanelHeight / 2 &&
                     appPos.Y <= _centerY + _appPanelHeight / 2 &&
                     _categoryIndex >= 0 && _categoryIndex < _fences.Count &&
                     _fences[_categoryIndex].Items.Count > 0)
            {
                var itemCount = _fences[_categoryIndex].Items.Count;
                slot = (int)Math.Round((appPos.Y - _centerY) / AppSpacing);
                var row = _itemIndex + slot;
                if (row >= 0 && row < itemCount)
                {
                    kind = 2;
                    target = row;
                }
            }
        }

        if (_hoverLocked)
        {
            // 以“列 + 格位”作为锁的键：转盘旋转不会改变光标所在的格位，
            // 因此只有真正移动到另一格或另一列才解锁。
            if (kind != 0 && kind == _hoverLockKind && slot == _hoverLockSlot)
            {
                return;
            }
            _hoverLocked = false;
            _hoverLockKind = 0;
            _hoverLockSlot = int.MinValue;
            _hoverCandidateSlot = int.MinValue;
            _hoverCandidateKind = 0;
        }

        if (kind == 0 || target < 0)
        {
            _hoverCandidateSlot = int.MinValue;
            _hoverCandidateKind = 0;
            return;
        }

        // 光标没有实际移动、只是转盘转到指针下时，不抢选择。
        if (!moved && _hoverCandidateSlot == int.MinValue) return;

        if (_hoverCandidateSlot != slot || _hoverCandidateKind != kind)
        {
            _hoverCandidateSlot = slot;
            _hoverCandidateKind = kind;
            _hoverSinceUtc = now;
            return;
        }

        if ((now - _hoverSinceUtc).TotalMilliseconds < 80) return;

        _hoverLocked = true;
        _hoverLockKind = kind;
        _hoverLockSlot = slot;
        _keyboardMode = false;
        _mouseOver = true;
        _leaveTimer.Stop();

        if (kind == 1)
        {
            _inSubmenu = false;
            if (target != _categoryIndex) SelectCategory(target);
        }
        else if (target != _itemIndex)
        {
            _inSubmenu = true;
            _itemIndex = target;
            _moving = true;
            EnsureAnimating();
        }
    }

    private void ApplyCategoryPositions()
    {
        foreach (var v in _categoryVisuals) ApplyCategoryPosition(v);
    }

    private void ApplyCategoryPosition(CategoryVisual v)
    {
        v.AppliedOffset = v.Offset;
        var off = v.Offset;
        var abs = Math.Abs(off);
        if (abs > MaxRenderedOffset)
        {
            if (v.IsOnScreen || v.Root.Visibility != Visibility.Collapsed)
            {
                v.IsOnScreen = false;
                v.Root.Visibility = Visibility.Collapsed;
            }
            return;
        }
        if (!v.IsOnScreen)
        {
            v.IsOnScreen = true;
            v.Root.Visibility = Visibility.Visible;
        }

        double x;
        double y;
        double angle;

        if (_horizontal)
        {
            x = _centerX + off * _catSpacing;
            y = _catCenterY - 12 * Math.Min(off * off, 4);
            angle = off * 4.0;
        }
        else
        {
            var dir = _edge == MenuEdge.Right ? 1 : -1;
            x = _centerX + dir * 6 * Math.Min(off * off, 4);
            y = _centerY + off * _catSpacing;
            angle = dir * -off * 5.0;
        }

        Canvas.SetLeft(v.Root, x - CategoryItemWidth / 2);
        Canvas.SetTop(v.Root, y - CategoryItemHeight / 2);
        var scale = Math.Max(0.68, 1.03 - 0.055 * abs);
        v.Scale.ScaleX = scale;
        v.Scale.ScaleY = scale;
        v.Rotate.Angle = angle;
        v.Root.Opacity = Math.Max(0.14, 1 - 0.26 * abs);
        v.Blur.Radius = Math.Min(4.0, abs * 0.9);
        v.Title.FontWeight = abs < 0.45 ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ApplyAppPositions()
    {
        foreach (var v in _appVisuals) ApplyAppPosition(v);
    }

    private void ApplyAppPosition(AppVisual v)
    {
        v.AppliedOffset = v.Offset;
        var off = v.Offset;
        var abs = Math.Abs(off);
        if (abs > MaxRenderedOffset)
        {
            if (v.IsOnScreen || v.Root.Visibility != Visibility.Collapsed)
            {
                v.IsOnScreen = false;
                v.Root.Visibility = Visibility.Collapsed;
            }
            return;
        }
        if (!v.IsOnScreen)
        {
            v.IsOnScreen = true;
            v.Root.Visibility = Visibility.Visible;
        }

        double x;
        double y;

        if (_horizontal)
        {
            x = _centerX - AppItemWidth / 2 + 10 * Math.Min(off * off, 4);
            y = _centerY + off * AppSpacing;
        }
        else
        {
            x = 6 + 4 * Math.Min(off * off, 4);
            y = _centerY + off * AppSpacing;
        }

        Canvas.SetLeft(v.Root, x);
        Canvas.SetTop(v.Root, y - AppItemHeight / 2);
        var scale = Math.Max(0.70, 1.03 - 0.05 * abs);
        v.Scale.ScaleX = scale;
        v.Scale.ScaleY = scale;
        v.Rotate.Angle = (_edge == MenuEdge.Right ? -1 : 1) * off * 2.8;
        v.Root.Opacity = Math.Max(0.10, 1 - 0.24 * abs);
        v.Blur.Radius = Math.Min(3.8, abs * 0.72);
        var weight = abs < 0.45 ? FontWeights.SemiBold : FontWeights.Normal;
        v.Name.FontWeight = weight;
        v.Shadow.FontWeight = weight;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_dismissing || _closing) return;
        var pos = e.GetPosition(_root);
        bool overApps;
        if (_horizontal)
        {
            overApps = pos.Y > TopArcThickness;
        }
        else
        {
            overApps = _edge == MenuEdge.Right ? pos.X < SideListWidth : pos.X >= SideArcWidth;
        }

        if (overApps && _categoryIndex >= 0 && _categoryIndex < _fences.Count &&
            _fences[_categoryIndex].Items.Count > 0)
        {
            _inSubmenu = true;
            MoveItem(e.Delta > 0 ? -1 : 1);
        }
        else
        {
            MoveCategory(e.Delta > 0 ? -1 : 1);
        }

        e.Handled = true;
    }

    public bool HandleGlobalKey(int vkCode)
    {
        var key = vkCode switch
        {
            0x26 => Key.Up,
            0x28 => Key.Down,
            0x25 => Key.Left,
            0x27 => Key.Right,
            0x0D => Key.Enter,
            0x1B => Key.Escape,
            _ => Key.None,
        };
        if (key == Key.None) return false;
        if (key == Key.Escape && (DateTime.UtcNow - _openedUtc).TotalMilliseconds < 450)
        {
            return true;
        }

        _keyboardMode = true;
        return HandleNavigationKey(key);
    }

    private bool HandleNavigationKey(Key key)
    {
        if (_dismissing)
        {
            if (key == Key.Escape) Dismiss();
            return true;
        }

        switch (key)
        {
            case Key.Up:
                if (_inSubmenu) MoveItem(-1); else MoveCategory(-1);
                return true;
            case Key.Down:
                if (_inSubmenu) MoveItem(1); else MoveCategory(1);
                return true;
            case Key.Right:
                if (!_inSubmenu && _categoryIndex >= 0 && _categoryIndex < _fences.Count &&
                    _fences[_categoryIndex].Items.Count > 0)
                {
                    _inSubmenu = true;
                    _itemIndex = Math.Clamp(_itemIndex, 0, _fences[_categoryIndex].Items.Count - 1);
                    _moving = true;
                    EnsureAnimating();
                }
                return true;
            case Key.Left:
                if (_inSubmenu)
                {
                    _inSubmenu = false;
                    _moving = true;
                    EnsureAnimating();
                }
                return true;
            case Key.Enter:
                if (_inSubmenu) LaunchSelected();
                else if (_categoryIndex >= 0 && _categoryIndex < _fences.Count &&
                         _fences[_categoryIndex].Items.Count > 0)
                {
                    _inSubmenu = true;
                    _itemIndex = 0;
                    _moving = true;
                    EnsureAnimating();
                }
                return true;
            case Key.Escape:
                Dismiss();
                return true;
            default:
                return false;
        }
    }

    private void MoveCategory(int delta)
    {
        if (_fences.Count == 0) return;
        _categoryIndex = ((_categoryIndex + delta) % _fences.Count + _fences.Count) % _fences.Count;
        _itemIndex = 0;
        _inSubmenu = false;
        _moving = true;
        RebuildSubmenu();
        EnsureAnimating();
    }

    private void MoveItem(int delta)
    {
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var items = _fences[_categoryIndex].Items;
        if (items.Count == 0) return;
        _itemIndex = ((_itemIndex + delta) % items.Count + items.Count) % items.Count;
        _moving = true;
        EnsureAnimating();
    }

    private void LaunchSelected()
    {
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var fence = _fences[_categoryIndex];
        if (_itemIndex < 0 || _itemIndex >= fence.Items.Count) return;
        Dismiss(fence.Items[_itemIndex]);
    }
}
