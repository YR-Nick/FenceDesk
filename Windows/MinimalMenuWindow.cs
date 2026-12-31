using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FenceDesk.Models;
using FenceDesk.Services;

namespace FenceDesk.Windows;

/// <summary>
/// 简约模式的贴边应用菜单：一级为图标分类，二级为该分类的应用列表（左图标右名称）。
/// 支持鼠标悬停、上下左右和回车，Esc 关闭。
/// </summary>
public sealed class MinimalMenuWindow : Window
{
    public enum MenuEdge { Left, Right, Top }

    private const double CategoryWidth = 196;
    private const double SubWidth = 286;

    private static readonly Brush SelectedBackground = new SolidColorBrush(Color.FromArgb(0x4A, 0x33, 0xD6, 0xC0));
    private static readonly Brush SelectedBorder = new SolidColorBrush(Color.FromArgb(0x99, 0x33, 0xD6, 0xC0));
    private static readonly Brush SubtleBackground = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));

    private readonly MainWindow _host;
    private readonly List<FenceModel> _fences;
    private readonly MenuEdge _edge;
    private readonly double _anchorX;
    private readonly double _anchorY;
    private bool _keyboardMode;
    private readonly double _maxHeight;

    private readonly Grid _root;
    private readonly StackPanel _categoryStack = new();
    private readonly StackPanel _itemStack = new();
    private readonly TextBlock _subHeader = new();
    private readonly ScrollViewer _categoryScroll;
    private readonly ScrollViewer _itemScroll;
    private readonly List<Border> _categoryRows = new();
    private readonly List<Border> _itemRows = new();
    private readonly DispatcherTimer _leaveTimer;

    private int _categoryIndex;
    private int _itemIndex;
    private bool _inSubmenu;
    private bool _mouseOver;
    private readonly DateTime _openedUtc = DateTime.UtcNow;
    private bool _closing;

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
        _maxHeight = Math.Max(220, workArea.Height - 28);

        _categoryScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(120, _maxHeight - 40),
            CanContentScroll = false,
        };
        _categoryScroll.Content = _categoryStack;

        _itemScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(120, _maxHeight - 40),
            CanContentScroll = false,
        };
        _itemScroll.Content = _itemStack;

        _root = new Grid();
        var glass = new Border
        {
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0xDC, 0x1B, 0x20, 0x2C), 0),
                    new(Color.FromArgb(0xC6, 0x15, 0x19, 0x24), 0.5),
                    new(Color.FromArgb(0xB2, 0x0B, 0x0E, 0x16), 1),
                }, new Point(0, 0), new Point(0.25, 1)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = edge switch
            {
                MenuEdge.Left => new CornerRadius(0, 14, 14, 0),
                MenuEdge.Right => new CornerRadius(14, 0, 0, 14),
                _ => new CornerRadius(0, 0, 14, 14),
            },
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 0,
                Opacity = 0.35,
                Color = Colors.Black,
            },
        };
        _root.Children.Add(glass);

        var grid = new Grid();
        var catColumn = new ColumnDefinition { Width = new GridLength(CategoryWidth) };
        var sepColumn = new ColumnDefinition { Width = new GridLength(1) };
        var subColumn = new ColumnDefinition { Width = new GridLength(SubWidth) };

        var catHost = BuildColumn("应用分类", _categoryScroll, out _);
        var separator = new Border { Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)) };
        var subHost = BuildSubColumn();

        if (edge == MenuEdge.Right)
        {
            grid.ColumnDefinitions.Add(subColumn);
            grid.ColumnDefinitions.Add(sepColumn);
            grid.ColumnDefinitions.Add(catColumn);
            Grid.SetColumn(subHost, 0);
            Grid.SetColumn(separator, 1);
            Grid.SetColumn(catHost, 2);
        }
        else
        {
            grid.ColumnDefinitions.Add(catColumn);
            grid.ColumnDefinitions.Add(sepColumn);
            grid.ColumnDefinitions.Add(subColumn);
            Grid.SetColumn(catHost, 0);
            Grid.SetColumn(separator, 1);
            Grid.SetColumn(subHost, 2);
        }

        grid.Children.Add(catHost);
        grid.Children.Add(separator);
        grid.Children.Add(subHost);
        glass.Child = grid;
        Content = _root;

        BuildCategoryRows();
        if (_fences.Count > 0)
        {
            _categoryIndex = Math.Clamp(_categoryIndex, 0, _fences.Count - 1);
            RebuildSubmenu();
            UpdateSelection();
        }

        _leaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            if (!_mouseOver && !_keyboardMode) Close();
        };

        Loaded += (_, _) =>
        {
            Measure(new Size(double.PositiveInfinity, _maxHeight));
            InvalidateMeasure();
            UpdateLayout();

            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero) NativeMethods.SetForegroundWindow(handle);
                Activate();
                Focus();
            }
            catch
            {
                // 焦点被前台锁拦住时仍可鼠标操作
            }

            if (!_keyboardMode)
            {
                _mouseOver = IsMouseOver;
                if (!_mouseOver) _leaveTimer.Start();
            }
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += (_, _) =>
        {
            _closing = true;
            _leaveTimer.Stop();
        };
        Deactivated += (_, _) =>
        {
            if (!_closing) Close();
        };
        PreviewMouseMove += (_, _) => _mouseOver = true;

        glass.MouseEnter += (_, _) =>
        {
            _mouseOver = true;
            _leaveTimer.Stop();
        };
        glass.MouseLeave += (_, _) =>
        {
            _mouseOver = false;
            if (!_keyboardMode) _leaveTimer.Start();
        };

        // 根据内容尺寸把菜单贴着屏幕边缘放好。
        var screenW = SystemParameters.PrimaryScreenWidth;
        var screenH = SystemParameters.PrimaryScreenHeight;

        Root.Measure(new Size(double.PositiveInfinity, _maxHeight));
        Width = Math.Max(320, Math.Ceiling(Root.DesiredSize.Width));
        Height = Math.Max(140, Math.Ceiling(Math.Min(_maxHeight, Root.DesiredSize.Height)));

        switch (edge)
        {
            case MenuEdge.Left:
                Left = 0;
                Top = Clamp(_anchorY - Height / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
                break;
            case MenuEdge.Right:
                Left = screenW - Width;
                Top = Clamp(_anchorY - Height / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
                break;
            default:
                Top = 0;
                Left = Clamp(_anchorX - 100, 0, Math.Max(0, screenW - Width));
                break;
        }

        _mouseOver = true;
        if (_keyboardMode) _mouseOver = false;
    }

    private FrameworkElement Root => (FrameworkElement)_root.Children[0];

    private static double Clamp(double value, double min, double max)
        => max < min ? min : Math.Min(max, Math.Max(min, value));

    private static Border BuildColumn(string header, ScrollViewer scroll, out TextBlock unused)
    {
        unused = new TextBlock();
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var title = new TextBlock
        {
            Text = header,
            Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0xD6, 0xC0)),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(12, 10, 10, 7),
        };
        Grid.SetRow(title, 0);
        Grid.SetRow(scroll, 1);
        grid.Children.Add(title);
        grid.Children.Add(scroll);
        return new Border { Child = grid, Padding = new Thickness(5, 4, 5, 8) };
    }

    private Border BuildSubColumn()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _subHeader.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0xD6, 0xC0));
        _subHeader.FontSize = 11;
        _subHeader.FontWeight = FontWeights.SemiBold;
        _subHeader.Margin = new Thickness(12, 10, 10, 7);
        Grid.SetRow(_subHeader, 0);
        Grid.SetRow(_itemScroll, 1);
        grid.Children.Add(_subHeader);
        grid.Children.Add(_itemScroll);
        return new Border { Child = grid, Padding = new Thickness(5, 4, 5, 8) };
    }

    private void BuildCategoryRows()
    {
        _categoryStack.Children.Clear();
        _categoryRows.Clear();
        for (var i = 0; i < _fences.Count; i++)
        {
            var fence = _fences[i];
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(3, 2, 3, 2),
                Cursor = Cursors.Hand,
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = new TextBlock
            {
                Text = fence.Title,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xF5, 0xFA)),
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var count = new TextBlock
            {
                Text = fence.Count.ToString(),
                Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xB3, 0xC2)),
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(title, 0);
            Grid.SetColumn(count, 1);
            rowGrid.Children.Add(title);
            rowGrid.Children.Add(count);
            row.Child = rowGrid;

            var index = i;
            row.MouseEnter += (_, _) =>
            {
                _keyboardMode = false;
                _inSubmenu = false;
                SelectCategory(index);
            };
            row.MouseLeftButtonUp += (_, _) =>
            {
                SelectCategory(index);
                _inSubmenu = fence.Items.Count > 0;
                _itemIndex = 0;
                UpdateSelection();
                Focus();
            };
            _categoryRows.Add(row);
            _categoryStack.Children.Add(row);
        }
    }

    private void RebuildSubmenu()
    {
        _itemStack.Children.Clear();
        _itemRows.Clear();
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count)
        {
            _subHeader.Text = "应用";
            return;
        }

        var fence = _fences[_categoryIndex];
        _itemIndex = Math.Clamp(_itemIndex, 0, Math.Max(0, fence.Items.Count - 1));
        _subHeader.Text = $"{fence.Title}  ·  {fence.Count} 项";
        if (fence.Items.Count == 0)
        {
            _itemStack.Children.Add(new TextBlock
            {
                Text = "暂无项目",
                Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xB3, 0xC2)),
                FontSize = 12,
                Margin = new Thickness(12, 10, 10, 10),
            });
            return;
        }

        for (var i = 0; i < fence.Items.Count; i++)
        {
            var item = fence.Items[i];
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(3, 2, 3, 2),
                Cursor = Cursors.Hand,
                ToolTip = item.TooltipText,
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconImage = new Image
            {
                Width = 26,
                Height = 26,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);
            iconImage.SetBinding(Image.SourceProperty, new Binding(nameof(FenceItemModel.Icon)) { Source = item });
            Grid.SetColumn(iconImage, 0);

            var name = new TextBlock
            {
                Text = item.DisplayName,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xF5, 0xFA)),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(name, 1);
            rowGrid.Children.Add(iconImage);
            rowGrid.Children.Add(name);
            row.Child = rowGrid;

            var index = i;
            row.MouseEnter += (_, _) =>
            {
                _keyboardMode = false;
                _inSubmenu = true;
                _itemIndex = index;
                UpdateSelection();
            };
            row.MouseLeftButtonUp += (_, _) =>
            {
                _itemIndex = index;
                LaunchSelected();
            };
            _itemRows.Add(row);
            _itemStack.Children.Add(row);
        }
    }

    private void SelectCategory(int index)
    {
        if (_fences.Count == 0) return;
        index = ((index % _fences.Count) + _fences.Count) % _fences.Count;
        if (index == _categoryIndex)
        {
            UpdateSelection();
            return;
        }

        _categoryIndex = index;
        _itemIndex = 0;
        _inSubmenu = false;
        RebuildSubmenu();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        for (var i = 0; i < _categoryRows.Count; i++)
        {
            var selected = i == _categoryIndex;
            var strong = selected && !_inSubmenu;
            _categoryRows[i].Background = selected
                ? (strong ? SelectedBackground : SubtleBackground)
                : Brushes.Transparent;
            _categoryRows[i].BorderBrush = strong ? SelectedBorder : Brushes.Transparent;
        }

        for (var i = 0; i < _itemRows.Count; i++)
        {
            var selected = i == _itemIndex && _inSubmenu;
            _itemRows[i].Background = selected ? SelectedBackground : Brushes.Transparent;
            _itemRows[i].BorderBrush = selected ? SelectedBorder : Brushes.Transparent;
        }

        if (_inSubmenu && _itemIndex >= 0 && _itemIndex < _itemRows.Count)
        {
            var row = _itemRows[_itemIndex];
            Dispatcher.BeginInvoke(new Action(() => row.BringIntoView()), DispatcherPriority.Background);
        }
        else if (_categoryIndex >= 0 && _categoryIndex < _categoryRows.Count)
        {
            var row = _categoryRows[_categoryIndex];
            Dispatcher.BeginInvoke(new Action(() => row.BringIntoView()), DispatcherPriority.Background);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        _keyboardMode = true;
        if (HandleNavigationKey(e.Key)) e.Handled = true;
    }

    /// <summary>全局键盘钩子转发的按键（菜单失去焦点时也能用方向键和回车操作）。</summary>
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
            return true; // 用 Esc 唤起菜单时忽略按住 Esc 产生的重复键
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
                if (!_inSubmenu && _categoryIndex >= 0 && _categoryIndex < _fences.Count && _fences[_categoryIndex].Items.Count > 0)
                {
                    _inSubmenu = true;
                    _itemIndex = Math.Clamp(_itemIndex, 0, _fences[_categoryIndex].Items.Count - 1);
                    UpdateSelection();
                }
                return true;
            case Key.Left:
                if (_inSubmenu)
                {
                    _inSubmenu = false;
                    UpdateSelection();
                }
                return true;
            case Key.Enter:
                if (_inSubmenu) LaunchSelected();
                else if (_categoryIndex >= 0 && _categoryIndex < _fences.Count && _fences[_categoryIndex].Items.Count > 0)
                {
                    _inSubmenu = true;
                    _itemIndex = 0;
                    UpdateSelection();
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
        UpdateSelection();
    }

    private void MoveItem(int delta)
    {
        if (_categoryIndex < 0 || _categoryIndex >= _fences.Count) return;
        var items = _fences[_categoryIndex].Items;
        if (items.Count == 0) return;
        _itemIndex = ((_itemIndex + delta) % items.Count + items.Count) % items.Count;
        UpdateSelection();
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
