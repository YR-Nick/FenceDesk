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
/// 简约模式的贴边菜单：
/// - 一级分类沿白色透明毛玻璃弧形方向排列，选中的分类始终转到弧线中间；
/// - 二级应用列表没有底板，选中的应用最清楚，越远越淡越模糊，移动时像转轮一样旋转；
/// - 支持鼠标悬停/点击以及全局键盘导航（上下左右、回车、Esc）。
/// </summary>
public sealed class MinimalMenuWindow : Window
{
    public enum MenuEdge { Left, Right, Top }

    private const double ArcWidth = 300;
    private const double ListWidth = 330;
    private const double WindowWidth = ArcWidth + ListWidth;
    private const double CategoryItemWidth = 210;
    private const double CategoryItemHeight = 48;
    private const double AppItemWidth = 300;
    private const double AppItemHeight = 46;

    private readonly MainWindow _host;
    private readonly List<FenceModel> _fences;
    private readonly MenuEdge _edge;
    private readonly double _anchorX;
    private readonly double _anchorY;
    private readonly double _arcHeight;
    private readonly double _centerY;
    private readonly double _catSpacing;
    private const double AppSpacing = 48;

    private readonly Grid _root;
    private readonly Canvas _categoryCanvas;
    private readonly Canvas _appCanvas;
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
    private double _popProgress;
    private double _appProgress;
    private readonly DateTime _openedUtc = DateTime.UtcNow;

    private sealed class CategoryVisual
    {
        public required Border Root { get; init; }
        public required TextBlock Title { get; init; }
        public required BlurEffect Blur { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public double Offset { get; set; }
    }

    private sealed class AppVisual
    {
        public required Border Root { get; init; }
        public required TextBlock Name { get; init; }
        public required BlurEffect Blur { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public double Offset { get; set; }
    }

    public MinimalMenuWindow(MainWindow host, IReadOnlyList<FenceModel> fences, MenuEdge edge,
        double anchorX, double anchorY, bool keyboardMode)
    {
        _host = host;
        _fences = fences.Where(f => !f.IsHidden && !f.IsPortal && f.Items.Count > 0).ToList();
        _edge = edge;
        _anchorX = anchorX;
        _anchorY = anchorY;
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
        _arcHeight = Math.Min(workArea.Height - 30,
            Math.Max(520, (_fences.Count - 1) * 136 + 150));
        _centerY = _arcHeight / 2;
        _catSpacing = _fences.Count <= 1
            ? 70
            : Math.Min(68, (_arcHeight - 150) / (2.0 * (_fences.Count - 1)));

        Width = WindowWidth;
        Height = _arcHeight;

        _root = new Grid
        {
            Width = WindowWidth,
            Height = _arcHeight,
            Background = Brushes.Transparent,
        };
        _root.RenderTransformOrigin = edge switch
        {
            MenuEdge.Left => new Point(0, 0.5),
            MenuEdge.Right => new Point(1, 0.5),
            _ => new Point(0.5, 0),
        };
        _root.RenderTransform = new TransformGroup
        {
            Children = { _rootScale, _rootTranslate },
        };

        _categoryCanvas = new Canvas
        {
            Width = ArcWidth,
            Height = _arcHeight,
            Background = Brushes.Transparent,
            ClipToBounds = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _arcScale,
        };
        _appCanvas = new Canvas
        {
            Width = ListWidth,
            Height = _arcHeight,
            Background = Brushes.Transparent,
            ClipToBounds = false,
            RenderTransform = _appTranslate,
        };

        var arcColumn = new ColumnDefinition { Width = new GridLength(ArcWidth) };
        var listColumn = new ColumnDefinition { Width = new GridLength(ListWidth) };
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

        _root.Children.Add(_categoryCanvas);
        _root.Children.Add(_appCanvas);
        Content = _root;

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _tickTimer.Tick += (_, _) => Tick();
        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            if (!_mouseOver && !_keyboardMode) Close();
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
                _mouseOver = IsMouseOver;
                if (!_mouseOver) _leaveTimer.Start();
            }

            _lastTick = DateTime.UtcNow;
            _popProgress = 0;
            _appProgress = 0;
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

        Closing += (_, _) =>
        {
            _closing = true;
            _tickTimer.Stop();
            _leaveTimer.Stop();
        };
        Deactivated += (_, _) =>
        {
            if (!_closing) Close();
        };
        PreviewKeyDown += (_, e) =>
        {
            _keyboardMode = true;
            if (HandleNavigationKey(e.Key)) e.Handled = true;
        };

        var screenW = SystemParameters.PrimaryScreenWidth;
        switch (edge)
        {
            case MenuEdge.Left:
                Left = 0;
                Top = Clamp(anchorY - Height / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
                break;
            case MenuEdge.Right:
                Left = screenW - Width;
                Top = Clamp(anchorY - Height / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
                break;
            default:
                Top = 0;
                Left = Clamp(anchorX - 160, 0, Math.Max(0, screenW - Width));
                break;
        }
    }

    private static double Clamp(double value, double min, double max)
        => max < min ? min : Math.Min(max, Math.Max(min, value));

    private void BuildArcShape()
    {
        var geometry = BuildArcGeometry(ArcWidth, _arcHeight, _edge);
        var fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00),
                new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0.16),
                new GradientStop(Color.FromArgb(0x86, 0xFF, 0xFF, 0xFF), 0.42),
                new GradientStop(Color.FromArgb(0x98, 0xFF, 0xFF, 0xFF), 0.50),
                new GradientStop(Color.FromArgb(0x86, 0xFF, 0xFF, 0xFF), 0.58),
                new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0.84),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.00),
            },
        };
        fill.Freeze();

        var stroke = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.00),
                new GradientStop(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 0.16),
                new GradientStop(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), 0.50),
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
        var mirror = edge == MenuEdge.Right;
        Point P(double x, double y) => new(mirror ? width - x : x, y);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(P(0, height * 0.025), true, true);
            ctx.BezierTo(P(width * 0.52, height * 0.10), P(width, height * 0.31),
                P(width, height * 0.50), true, false);
            ctx.BezierTo(P(width, height * 0.69), P(width * 0.52, height * 0.90),
                P(0, height * 0.975), true, false);
            ctx.LineTo(P(0, height * 0.025), true, false);
        }

        geometry.Freeze();
        return geometry;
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
                FontSize = 15.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 150,
            };
            var count = new TextBlock
            {
                Text = fence.Count.ToString(),
                Foreground = new SolidColorBrush(Color.FromRgb(0x3C, 0x4B, 0x5D)),
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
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
            };

            var index = i;
            border.MouseEnter += (_, _) =>
            {
                _keyboardMode = false;
                _inSubmenu = false;
                SelectCategory(index);
            };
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

        ApplyCategoryPositions(0);
    }

    private void RebuildSubmenu()
    {
        _appVisuals.Clear();
        foreach (var child in _appCanvas.Children.Cast<UIElement>().Where(c => c is not Path).ToList())
        {
            _appCanvas.Children.Remove(child);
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
                Width = 28,
                Height = 28,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            icon.SetBinding(Image.SourceProperty, new Binding(nameof(FenceItemModel.Icon)) { Source = item });

            var fallback = new TextBlock
            {
                Text = item.ExtensionLabel,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xAE, 0xBF)),
                FontSize = 8.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var iconHost = new Grid { Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center };
            iconHost.Children.Add(fallback);
            iconHost.Children.Add(icon);

            var name = new TextBlock
            {
                Text = item.DisplayName,
                Foreground = Brushes.White,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 0, 0),
                Effect = new DropShadowEffect
                {
                    BlurRadius = 8,
                    ShadowDepth = 1,
                    Opacity = 0.9,
                    Color = Colors.Black,
                },
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(iconHost, 0);
            Grid.SetColumn(name, 1);
            grid.Children.Add(iconHost);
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
            };

            var index = i;
            border.MouseEnter += (_, _) =>
            {
                _keyboardMode = false;
                _inSubmenu = true;
                _itemIndex = index;
                EnsureAnimating();
            };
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
                Blur = blur,
                Scale = scale,
                Rotate = rotate,
                Offset = i - _itemIndex,
            });
        }

        _appProgress = 0;
        _appTranslate.X = _edge == MenuEdge.Left ? -18 : _edge == MenuEdge.Right ? 18 : 0;
        ApplyAppPositions(0);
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
        RebuildSubmenu();
        EnsureAnimating();
    }

    private void SyncTargets()
    {
        for (var i = 0; i < _categoryVisuals.Count; i++)
        {
            _categoryVisuals[i].Offset = i - _categoryIndex;
        }
        for (var i = 0; i < _appVisuals.Count; i++)
        {
            _appVisuals[i].Offset = i - _itemIndex;
        }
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

    private void Tick()
    {
        if (_closing) return;
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.001, 0.05);
        _lastTick = now;

        _popProgress = Math.Min(1, _popProgress + dt / 0.28);
        _appProgress = Math.Min(1, _appProgress + dt / 0.24);

        var popEase = 1 - Math.Pow(1 - _popProgress, 3);
        _root.Opacity = popEase;
        var rootScale = 0.90 + 0.10 * popEase;
        _rootScale.ScaleX = rootScale;
        _rootScale.ScaleY = rootScale;
        _rootTranslate.X = _edge switch
        {
            MenuEdge.Left => -30 * (1 - popEase),
            MenuEdge.Right => 30 * (1 - popEase),
            _ => 0,
        };
        _rootTranslate.Y = _edge == MenuEdge.Top ? -26 * (1 - popEase) : 0;

        // 弧形方框从中间向两头展开
        _arcScale.ScaleX = 0.86 + 0.14 * popEase;
        _arcScale.ScaleY = 0.44 + 0.56 * popEase;

        var appEase = 1 - Math.Pow(1 - _appProgress, 3);
        _appCanvas.Opacity = appEase;
        _appTranslate.X = _edge switch
        {
            MenuEdge.Left => -22 * (1 - appEase),
            MenuEdge.Right => 22 * (1 - appEase),
            _ => 0,
        };

        var k = 1 - Math.Exp(-dt * 13.0);
        var moving = _popProgress < 1 || _appProgress < 1;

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
            ApplyCategoryPosition(v);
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
            ApplyAppPosition(v);
        }

        if (!moving) _tickTimer.Stop();
    }

    private void ApplyCategoryPositions(double _)
    {
        foreach (var v in _categoryVisuals) ApplyCategoryPosition(v);
    }

    private void ApplyCategoryPosition(CategoryVisual v)
    {
        var off = v.Offset;
        var abs = Math.Abs(off);
        var dir = _edge == MenuEdge.Right ? 1 : -1;
        var centerX = _edge == MenuEdge.Right ? ArcWidth - 162 : 162;
        var x = centerX + dir * 16 * Math.Min(off * off, 4);
        var y = _centerY + off * _catSpacing;

        Canvas.SetLeft(v.Root, x - CategoryItemWidth / 2);
        Canvas.SetTop(v.Root, y - CategoryItemHeight / 2);

        var scale = Math.Max(0.68, 1.04 - 0.06 * abs);
        v.Scale.ScaleX = scale;
        v.Scale.ScaleY = scale;
        v.Rotate.Angle = dir * -off * 6.0;
        v.Root.Opacity = Math.Max(0.14, 1 - 0.28 * abs);
        v.Blur.Radius = Math.Min(4.2, abs * 0.95);
        v.Title.FontWeight = abs < 0.45 ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ApplyAppPositions(double _)
    {
        foreach (var v in _appVisuals) ApplyAppPosition(v);
    }

    private void ApplyAppPosition(AppVisual v)
    {
        var off = v.Offset;
        var abs = Math.Abs(off);
        var x = 12 + 12 * Math.Min(off * off, 4);
        var y = _centerY + off * AppSpacing;

        Canvas.SetLeft(v.Root, x);
        Canvas.SetTop(v.Root, y - AppItemHeight / 2);

        var scale = Math.Max(0.70, 1.05 - 0.055 * abs);
        v.Scale.ScaleX = scale;
        v.Scale.ScaleY = scale;
        v.Rotate.Angle = (_edge == MenuEdge.Right ? -1 : 1) * off * 3.2;
        v.Root.Opacity = Math.Max(0.10, 1 - 0.26 * abs);
        v.Blur.Radius = Math.Min(4.0, abs * 0.78);
        v.Name.FontWeight = abs < 0.45 ? FontWeights.SemiBold : FontWeights.Normal;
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
                    EnsureAnimating();
                }
                return true;
            case Key.Left:
                if (_inSubmenu)
                {
                    _inSubmenu = false;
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
                    EnsureAnimating();
                }
                return true;
            case Key.Escape:
                Close();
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
        RebuildSubmenu();
        EnsureAnimating();
    }

    private void MoveItem(int delta)
    {
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var items = _fences[_categoryIndex].Items;
        if (items.Count == 0) return;
        _itemIndex = ((_itemIndex + delta) % items.Count + items.Count) % items.Count;
        EnsureAnimating();
    }

    private void LaunchSelected()
    {
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var fence = _fences[_categoryIndex];
        if (_itemIndex < 0 || _itemIndex >= fence.Items.Count) return;

        var item = fence.Items[_itemIndex];
        Close();
        _host.LaunchItem(item);
    }
}
