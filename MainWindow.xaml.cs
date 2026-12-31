using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FenceDesk.Controls;
using FenceDesk.Models;
using FenceDesk.Services;
using FenceDesk.Windows;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace FenceDesk;

public partial class MainWindow : Window
{
    private const int HotkeySearch = 0x5101;
    private const int HotkeyToggle = 0x5102;

    private readonly WorkspaceStore _store = new();
    private readonly Dictionary<string, FenceControl> _fences = new();
    private readonly HashSet<string> _launchingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _portalWatchers = new();
    private readonly Dictionary<string, DispatcherTimer> _portalTimers = new();
    private readonly List<FileSystemWatcher> _desktopWatchers = new();
    private readonly SemaphoreSlim _desktopIconLock = new(1, 1);

    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _desktopScanTimer;
    private readonly DispatcherTimer _desktopReconcileTimer;
    private readonly DispatcherTimer _hiddenRequestTimer;
    private readonly DispatcherTimer _zOrderTimer;
    private readonly DispatcherTimer _usageSortTimer;
    private readonly DispatcherTimer _desktopGuardTimer;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private TrayService? _tray;
    private MouseHook? _mouseHook;
    private KeyboardHook? _keyboardHook;
    private MusicIslandControl? _musicIsland;
    private FenceControl? _selectedFence;
    private FenceItemModel? _selectedItem;
    private SearchWindow? _search;
    private SettingsWindow? _settings;
    private readonly Dictionary<string, Image> _systemIconImages = new();
    private readonly Dictionary<string, TextBlock> _systemIconFallbacks = new();
    private readonly Dictionary<string, string> _systemIconSources = new();
    private readonly Dictionary<string, Button> _systemIconButtons = new();

    private bool _initialized;
    private bool _fencesHidden;
    private bool _minimalMode;
    private MinimalMenuWindow? _minimalMenu;
    private DateTime _lastMinimalMenuClosedUtc = DateTime.MinValue;
    private DateTime _lastMinimalEdgeOpenUtc = DateTime.MinValue;
    private DateTime? _captureStuckSince;
    private DateTime _lastIdleDiagUtc = DateTime.MinValue;
    private bool _idleAutoHidden;
    private bool _idleHideArmed;
    private readonly DateTime _appStartedUtc = DateTime.UtcNow;
    private readonly DispatcherTimer _idleHideTimer;
    private bool _watchdogStarted;
    private bool _iconReconcileBusy;
    private DateTime _lastIconReconcileUtc = DateTime.MinValue;
    private DateTime _lastIconCacheRefreshUtc = DateTime.MinValue;
    private DateTime _lastVisibilityChangeUtc = DateTime.MinValue;
    private IconCacheWatcher? _iconCacheWatcher;
    private bool _recycleBinBusy;
    private bool? _recycleBinIconHasItems;
    private bool _recycleBinIconBusy;
    private readonly DispatcherTimer _recycleBinIconTimer;
    private bool _originalDesktopMode;
    private bool _originalDesktopBusy;
    private bool _hideIconsBeforeOriginal;
    private DateTime _showDesktopGuardUntil;
    private bool _allowActivation;
    private bool _desktopAttached;
    private bool _desktopLayerMode;
    private IntPtr _desktopHost;
    private IntPtr _lastForegroundWindow;
    private DateTime _lastGuardTick;
    private DateTime _lastDesktopRefreshUtc;
    private bool _isClosing;
    private bool _closed;
    private int _zCounter;

    public AppState State { get; private set; }
    public Rect WorkAreaRect { get; private set; }

    public MainWindow()
    {
        InitializeComponent();

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized &&
                DateTime.UtcNow < _showDesktopGuardUntil &&
                !_isClosing && !_originalDesktopMode)
            {
                WindowState = WindowState.Normal;
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && DateTime.UtcNow < _showDesktopGuardUntil &&
                !_isClosing && !_originalDesktopMode)
            {
                Show();
            }
        };

        WorkAreaRect = SystemParameters.WorkArea;
        Left = WorkAreaRect.Left;
        Top = WorkAreaRect.Top;
        Width = WorkAreaRect.Width;
        Height = WorkAreaRect.Height;

        State = _store.Load();
        if (!State.Settings.HasInitialized)
        {
            State = LayoutService.CreateInitialState(WorkAreaRect, DesktopService.EnumerateDesktopItems());
            State.Settings.LaunchAtLogin = DesktopService.IsAutoStartEnabled();
            _store.Save(State);
        }
        else
        {
            foreach (var fence in State.Fences)
            {
                LayoutService.ClampFence(fence, WorkAreaRect);
            }
            State.Settings.LaunchAtLogin = DesktopService.IsAutoStartEnabled();
        }

        if (State.Settings.SettingsMigrationVersion < 1)
        {
            // 1.3.18 的启动恢复曾把 HideDesktopIcons 误写成 false，导致桌面图标
            // 和围栏同时显示。这里做一次性迁移；用户之后仍可在设置里关闭。
            if (State.Settings.HasInitialized &&
                !State.Settings.HideDesktopIcons &&
                !State.Settings.OwnsHiddenIcons &&
                State.Fences.Count > 0)
            {
                State.Settings.HideDesktopIcons = true;
            }

            State.Settings.SettingsMigrationVersion = 1;
            _store.Save(State);
        }

        _minimalMode = State.Settings.MinimalMode;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveNow();
        };

        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            FadeOutToast();
        };

        _desktopScanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _desktopScanTimer.Tick += (_, _) =>
        {
            _desktopScanTimer.Stop();
            if (_isClosing) return;
            if (State.Settings.AutoImportNew)
            {
                ImportNewDesktopItems(silent: false);
            }
            else
            {
                PruneMissingItems(notify: false);
            }
        };

        _hiddenRequestTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _hiddenRequestTimer.Tick += (_, _) => ProcessHiddenRequests();
        _hiddenRequestTimer.Start();

        _desktopReconcileTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _desktopReconcileTimer.Tick += (_, _) =>
        {
            if (_isClosing || !_initialized || !State.Settings.AutoImportNew) return;
            var added = ImportNewDesktopItems(silent: true);
            if (added > 0) LogService.Info($"周期扫描补充收纳 {added} 个桌面项目");
        };
        _desktopReconcileTimer.Start();

        _zOrderTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _zOrderTimer.Tick += (_, _) => KeepAtBottom();

        // 启动记录后延迟重排，避免连续点开几个程序时反复洗牌。
        _usageSortTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _usageSortTimer.Tick += (_, _) =>
        {
            _usageSortTimer.Stop();
            if (_isClosing) return;
            foreach (var model in State.Fences.Where(f => f.SortMode == FenceSortMode.Usage).ToList())
            {
                ApplySortOrder(model, FenceSortMode.Usage);
            }

            SaveSoon();
        };

        // 桌面子窗口的 z-order 会被 Explorer 的 SHELLDLL_DefView 改变，
        // 定期把自己提回 WorkerW 的顶层，否则围栏看起来在、鼠标却点到桌面。
        _desktopGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _desktopGuardTimer.Tick += (_, _) =>
        {
            EnsureAboveDesktop();
            CheckDesktopSurfaceRefresh();
            ReconcileFenceCanvasState();
            ReconcileDesktopIcons();
            ReleaseStuckMouseCapture();
        };
        _desktopGuardTimer.Start();
        _lastGuardTick = DateTime.UtcNow;

        // 分辨率/任务栏变化后，把精灵限制回画布内。
        FenceCanvas.SizeChanged += (_, _) => ClampIslandToCanvas();

        // 空闲自动隐藏：让桌面回到纯壁纸，一有输入立刻恢复。
        _idleHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _idleHideTimer.Tick += (_, _) => UpdateIdleHideState();
        _idleHideTimer.Start();

        // 回收站图标随内容变化（清空 / 拖入文件）及时刷新。
        _recycleBinIconTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _recycleBinIconTimer.Tick += (_, _) => _ = CheckRecycleBinIconAsync();
        _recycleBinIconTimer.Start();
        _lastDesktopRefreshUtc = DateTime.UtcNow;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Activated += (_, _) =>
        {
            if (!_allowActivation)
            {
                Dispatcher.BeginInvoke(new Action(KeepAtBottom), DispatcherPriority.Background);
            }
        };
        Deactivated += (_, _) =>
            Dispatcher.BeginInvoke(new Action(EnsureAboveDesktop), DispatcherPriority.Background);
        Closing += OnClosing;
        Closed += OnClosed;

        Dock.MouseEnter += (_, _) =>
            Dock.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        Dock.MouseLeave += (_, _) =>
        {
            if (Dock.Visibility == Visibility.Visible)
            {
                Dock.BeginAnimation(OpacityProperty, new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(160)));
            }
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        LogService.Info("开始桌面挂载");
        AttachToDesktop();
        KeepAtBottom();
        LogService.Info("进程提权状态: " + (DesktopService.IsProcessElevated() ? "管理员" : "普通用户"));

        if (!NativeMethods.RegisterHotKey(_hwnd, HotkeySearch,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, 0x46))
        {
            LogService.Error("注册 Ctrl+Alt+F 热键失败。Win32=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }

        if (!NativeMethods.RegisterHotKey(_hwnd, HotkeyToggle,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, 0x44))
        {
            LogService.Error("注册 Ctrl+Alt+D 热键失败。Win32=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            RenderFences();
            // 分类规则变更后，把已经分错的项目挪回正确的围栏（只跑一次）。
            if (MigrateCategoryAssignments())
            {
                RenderFences();
            }

            // 合并指向同一个程序的重复快捷方式（只跑一次）。
            if (MergeDuplicateApps())
            {
                RenderFences();
            }

            BuildSystemIconsPanel();
            UpdateSystemIconsVisibility();
            UpdateOriginalDesktopButton();

            _tray = new TrayService(
                () => ToggleFences(),
                OpenSearch,
                () => OrganizeDesktop(),
                CreateNewFence,
                OpenSettings,
                ExitApp);
            _tray.UpdateHidden(_fencesHidden);

            _mouseHook = new MouseHook();
            _mouseHook.MouseMoved += point => HandleMinimalEdgeMouseMove(point);
            _mouseHook.TryHandleWheel = TryHandleMinimalMenuWheel;
            _mouseHook.PossibleDesktopDoubleClick += screenPoint =>
                Dispatcher.BeginInvoke(new Action(() => HandleDesktopDoubleClick(screenPoint)));
            _mouseHook.ShowDesktopClicked += () =>
                Dispatcher.BeginInvoke(new Action(HandleShowDesktopClicked));
            _mouseHook.LeftButtonDown += point =>
            {
                try
                {
                    Dispatcher.Invoke(new Action(() =>
                    {
                        CloseMinimalMenuIfOutside(point);
                        if (_desktopAttached) PrepareMouseClick(point);
                    }), DispatcherPriority.Send);
                }
                catch
                {
                    // 关闭过程中忽略
                }
            };

            _keyboardHook = new KeyboardHook
            {
                TryHandle = TryHandleShortcut,
                TryHandleKey = TryHandleMinimalKey,
            };
            UpdateMusicIsland();

            // 图标缓存（iconcache_*.db）被重建时自动重读图标，不需要重启程序。
            _iconCacheWatcher = new IconCacheWatcher();
            _iconCacheWatcher.Changed += () => HandleIconCacheChanged("iconcache 变化");
            _iconCacheWatcher.Start();

            if (DiagEnabled)
            {
                PreviewMouseWheel += (_, e) =>
                    DiagMouse($"WPF WHEEL delta={e.Delta} at={e.GetPosition(this)} hit={e.OriginalSource?.GetType().Name} handled={e.Handled}");
            }

            SetupDesktopWatchers();
            _zOrderTimer.Start();
            _initialized = true;
            if (DesktopService.HasKeepHiddenMarker)
            {
                DesktopService.ClearKeepHiddenMarker();
                LogService.Info("FenceDesk 已接管桌面，清除关机隐藏标记");
            }
            UpdateDockVisibility();
            ApplyIconSize(State.Settings.IconSize);

            if (!State.Settings.WelcomeShown)
            {
                State.Settings.WelcomeShown = true;
                SaveSoon();
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    var count = State.Fences.Sum(f => f.Count);
                    ShowToast(count > 0
                        ? $"已按类型收纳 {count} 个桌面图标 · 双击桌面可隐藏围栏"
                        : "欢迎使用 FenceDesk · 把文件拖进围栏即可开始整理", 3600);
                }), DispatcherPriority.ApplicationIdle);
            }

            _ = InitializeDesktopIconsAsync();
            _ = PlayStartupAnimationAsync();
            // 桌面层模式下 Show() 会把窗口抬到最前，显示完成后立刻压回桌面窗口之上。
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_desktopLayerMode) PlaceAboveDesktopHost();
            }), DispatcherPriority.ApplicationIdle);
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(1600);
                if (!_isClosing) ImportNewDesktopItems(silent: true);
            }));
        }
        catch (Exception ex)
        {
            LogService.Error("初始化桌面围栏失败", ex);
            MessageBox.Show( "桌面围栏初始化失败：\n" + ex.Message, "FenceDesk",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RenderFences()
    {
        DisposePortalWatchers();
        FenceCanvas.Children.Clear();
        _fences.Clear();
        _zCounter = 0;

        foreach (var fence in State.Fences)
        {
            if (fence.IsHidden) continue;
            LayoutService.ClampFence(fence, WorkAreaRect);
            if (fence.IsPortal)
            {
                LoadPortalItems(fence, notify: false);
            }
            else if (fence.SortMode != FenceSortMode.Manual)
            {
                // 恢复围栏保存的排序方式（例如"按使用次数"）
                ApplySortOrder(fence, fence.SortMode);
            }

            AddFenceControl(fence, animate: false);
            if (fence.IsPortal) EnsurePortalWatcher(fence);
        }

        if (_musicIsland is not null)
        {
            FenceCanvas.Children.Add(_musicIsland);
            Panel.SetZIndex(_musicIsland, 1_000_000);
        }
    }

    private void BuildSystemIconsPanel()
    {
        if (SystemIconsPanel.Children.Count > 0) return;

        AddSystemIcon("此电脑", "shell:MyComputerFolder", "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", "\uE7F4");
        AddSystemIcon("回收站", "shell:RecycleBinFolder", "::{645FF040-5081-101B-9F08-00AA002F954E}", "\uE74D");
        AddSystemIcon("网络", "shell:NetworkPlacesFolder", "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", "\uE968");
        AddSystemIcon("用户文件夹", "shell:UserProfile",
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "\uE77B");
    }

    private void AddSystemIcon(string label, string shellTarget, string iconSource, string fallbackGlyph)
    {
        var button = new Button
        {
            Style = (Style)FindResource("DesktopIconButton"),
            ToolTip = label,
        };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var iconGrid = new Grid { Width = 46, Height = 46, HorizontalAlignment = HorizontalAlignment.Center };
        var tile = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
        };
        var fallback = new TextBlock
        {
            Text = fallbackGlyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 22,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xD2, 0xE0)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = 42,
            Height = 42,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        iconGrid.Children.Add(tile);
        iconGrid.Children.Add(fallback);
        iconGrid.Children.Add(image);
        stack.Children.Add(iconGrid);
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEC, 0xF5)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0),
            MaxWidth = 74,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        button.Content = stack;
        button.ContextMenu = BuildSystemIconMenu(label, shellTarget);
        button.Click += (_, _) => OpenSystemShellItem(shellTarget);
        if (label == "回收站")
        {
            button.AllowDrop = true;
            button.DragOver += RecycleBinIcon_DragOver;
            button.Drop += RecycleBinIcon_Drop;
        }
        SystemIconsPanel.Children.Add(button);
        _systemIconButtons[label] = button;

        _systemIconImages[label] = image;
        _systemIconFallbacks[label] = fallback;
        _systemIconSources[label] = iconSource;
        if (label == "回收站")
        {
            _ = RefreshSystemIconAsync(label);
        }
        else
        {
            _ = LoadSystemIconAsync(iconSource, image, fallback);
        }
    }

    private async Task RefreshSystemIconAsync(string label)
    {
        if (!_systemIconImages.TryGetValue(label, out var image) ||
            !_systemIconFallbacks.TryGetValue(label, out var fallback) ||
            !_systemIconSources.TryGetValue(label, out var source))
        {
            return;
        }

        if (label == "回收站")
        {
            // 回收站图标不能只靠 shell:RecycleBinFolder 的图标缓存：清空后它经常还是"有垃圾"的旧图标。
            // 直接看回收站里有没有东西，再取对应的库存图标（空 / 满）。
            var count = await Task.Run(RecycleBinService.QueryCount);
            var hasItems = count > 0;
            _recycleBinIconHasItems = hasItems;

            var stock = await IconService.GetStockIconAsync(
                hasItems ? NativeMethods.SIID_RECYCLERFULL : NativeMethods.SIID_RECYCLER);
            if (stock is null)
            {
                IconService.InvalidateShell(source);
                stock = await IconService.GetShellIconAsync(source);
            }

            if (stock is null) return;
            image.Source = stock;
            fallback.Visibility = Visibility.Collapsed;
            return;
        }

        IconService.InvalidateShell(source);
        await Task.Delay(220);
        var icon = await IconService.GetShellIconAsync(source);
        if (icon is null) return;
        image.Source = icon;
        fallback.Visibility = Visibility.Collapsed;
    }

    /// <summary>定时检查回收站是否为空，变了就换图标（用户在资源管理器里清空也能及时反映）。</summary>
    private async Task CheckRecycleBinIconAsync()
    {
        if (_isClosing || !_initialized || _recycleBinIconBusy) return;
        if (_fencesHidden || _originalDesktopMode) return;
        if (!_systemIconImages.ContainsKey("回收站")) return;

        _recycleBinIconBusy = true;
        try
        {
            var count = await Task.Run(RecycleBinService.QueryCount);
            if (count < 0) return;
            var hasItems = count > 0;
            if (_recycleBinIconHasItems == hasItems) return;
            await RefreshSystemIconAsync("回收站");
        }
        finally
        {
            _recycleBinIconBusy = false;
        }
    }

    private ContextMenu BuildSystemIconMenu(string label, string shellTarget)
    {
        var menu = new ContextMenu();
        AddSystemMenu(menu, "打开", () => OpenSystemShellItem(shellTarget));
        menu.Items.Add(new Separator());

        switch (label)
        {
            case "此电脑":
                AddSystemMenu(menu, "属性", OpenThisPcProperties);
                AddSystemMenu(menu, "管理", OpenComputerManagement);
                break;
            case "回收站":
                AddSystemMenu(menu, "清空回收站", ClearRecycleBin);
                AddSystemMenu(menu, "属性", OpenRecycleBinProperties);
                break;
            case "网络":
                AddSystemMenu(menu, "属性", OpenNetworkProperties);
                break;
            case "用户文件夹":
                AddSystemMenu(menu, "属性", () =>
                {
                    if (!DesktopService.ShowProperties(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), out var error))
                    {
                        ShowToast("无法打开属性：" + error);
                    }
                });
                break;
        }

        return menu;
    }

    private static void AddSystemMenu(ContextMenu menu, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void OpenThisPcProperties()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:about",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogService.Error("打开此电脑属性失败", ex);
            ShowToast("无法打开此电脑属性");
        }
    }

    private void OpenComputerManagement()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "compmgmt.msc",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogService.Error("打开计算机管理失败", ex);
            ShowToast("无法打开计算机管理");
        }
    }

    private async void ClearRecycleBin()
    {
        if (_recycleBinBusy) return;

        var result = ConfirmWindow.Ask("清空回收站",
            "确定清空回收站吗？\n\n回收站中的文件将被永久删除。", "清空", "取消");
        EnsureInteractiveState();
        if (!result) return;

        _recycleBinBusy = true;
        try
        {
            ShowToast("正在清空回收站…");
            var emptyResult = await Task.Run(RecycleBinService.Empty);
            ShowToast(emptyResult == RecycleBinEmptyResult.AlreadyEmpty
                ? "回收站已经是空的"
                : "回收站已清空");

            for (var i = 0; i < 3; i++)
            {
                await RefreshSystemIconAsync("回收站");
                await Task.Delay(240);
            }
        }
        catch (Exception ex)
        {
            ShowToast("清空回收站失败：" + ex.Message);
            DesktopService.PlayErrorSound();
        }
        finally
        {
            _recycleBinBusy = false;
        }
    }

    private void OpenRecycleBinProperties()
    {
        if (!DesktopService.ShowShellProperties("shell:RecycleBinFolder", out var error))
        {
            ShowToast("无法打开回收站属性：" + error);
        }
    }

    private void OpenNetworkProperties()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "control.exe",
                Arguments = "/name Microsoft.NetworkAndSharingCenter",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogService.Error("打开网络属性失败", ex);
            ShowToast("无法打开网络属性");
        }
    }

    private static async Task LoadSystemIconAsync(string source, Image image, TextBlock fallback)
    {
        var icon = await IconService.GetShellIconAsync(source);
        if (icon is null) return;
        image.Source = icon;
        fallback.Visibility = Visibility.Collapsed;
    }

    private static void OpenSystemShellItem(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{target}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogService.Error("打开系统图标失败: " + target, ex);
        }
    }

    private void UpdateSystemIconsVisibility()
    {
        SystemIconsPanel.Visibility =
            !_originalDesktopMode && !_fencesHidden &&
            (State.Settings.HideDesktopIcons || _minimalMode)
                ? Visibility.Visible
                : Visibility.Collapsed;

        if (_systemIconButtons.TryGetValue("用户文件夹", out var userFolderButton))
        {
            userFolderButton.Visibility = _minimalMode ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private FenceControl AddFenceControl(FenceModel fence, bool animate)
    {
        var control = new FenceControl(fence, this)
        {
            IconSize = State.Settings.IconSize,
            Visibility = _minimalMode ? Visibility.Collapsed : Visibility.Visible,
        };
        Canvas.SetLeft(control, fence.X);
        Canvas.SetTop(control, fence.Y);
        Canvas.SetZIndex(control, ++_zCounter);
        FenceCanvas.Children.Add(control);
        _fences[fence.Id] = control;

        if (animate)
        {
            control.Opacity = 0;
            control.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
        }

        return control;
    }

    public void RaiseFence(FenceControl control)
    {
        Canvas.SetZIndex(control, ++_zCounter);
    }

    public List<Rect> GetOtherFenceRects(FenceControl self)
    {
        var result = new List<Rect>();
        foreach (var control in _fences.Values)
        {
            if (ReferenceEquals(control, self)) continue;
            if (control.Visibility != Visibility.Visible) continue;
            var left = double.IsNaN(Canvas.GetLeft(control)) ? control.Model.X : Canvas.GetLeft(control);
            var top = double.IsNaN(Canvas.GetTop(control)) ? control.Model.Y : Canvas.GetTop(control);
            result.Add(new Rect(left, top, control.ActualWidth, control.ActualHeight));
        }
        return result;
    }

    public void ShowGuides(double? x, double? y)
    {
        if (x is not null)
        {
            GuideV.X1 = x.Value;
            GuideV.X2 = x.Value;
            GuideV.Y1 = 0;
            GuideV.Y2 = Math.Max(1, GuideCanvas.ActualHeight);
            GuideV.Visibility = Visibility.Visible;
        }
        else
        {
            GuideV.Visibility = Visibility.Collapsed;
        }

        if (y is not null)
        {
            GuideH.Y1 = y.Value;
            GuideH.Y2 = y.Value;
            GuideH.X1 = 0;
            GuideH.X2 = Math.Max(1, GuideCanvas.ActualWidth);
            GuideH.Visibility = Visibility.Visible;
        }
        else
        {
            GuideH.Visibility = Visibility.Collapsed;
        }
    }

    public void HideGuides()
    {
        GuideV.Visibility = Visibility.Collapsed;
        GuideH.Visibility = Visibility.Collapsed;
    }

    public void SaveSoon()
    {
        if (_isClosing) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveNow()
    {
        try
        {
            State.Settings.LaunchAtLogin = DesktopService.IsAutoStartEnabled();
            _store.Save(State);
        }
        catch (Exception ex)
        {
            LogService.Error("保存状态失败", ex);
        }
    }

    public void SaveSettings()
    {
        SaveSoon();
        UpdateDockVisibility();
    }

    public bool IsDesktopAttached => _desktopAttached;

    public void RenameFence(FenceControl control, FenceModel model)
    {
        if (!InputDialog.Show("重命名围栏", "输入围栏名称", model.Title, out var title)) return;
        if (string.Equals(model.Title, title, StringComparison.Ordinal)) return;
        model.Title = title;
        control.RefreshVisualState();
        SaveSoon();
        ShowToast("围栏已重命名");
    }

    public void BeginInteractiveInput()
    {
        _allowActivation = true;
        try
        {
            Activate();
            NativeMethods.SetForegroundWindow(_hwnd);
        }
        catch
        {
            // ignore foreground lock failures
        }
        Dispatcher.BeginInvoke(new Action(() => _allowActivation = false), DispatcherPriority.ApplicationIdle);
    }

    public void ShowToast(string message, int durationMs = 2400)
    {
        if (_isClosing) return;
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        Toast.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _toastTimer.Start();
    }

    private void FadeOutToast()
    {
        var fade = new DoubleAnimation(Toast.Opacity, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) => Toast.Visibility = Visibility.Collapsed;
        Toast.BeginAnimation(OpacityProperty, fade);
    }

    public void ToggleFences(bool? show = null, bool fromIdle = false)
    {
        if (_originalDesktopMode)
        {
            _ = ToggleOriginalDesktopAsync();
            return;
        }

        // 用户自己切换时，解除"空闲自动隐藏"的自动恢复标记
        if (!fromIdle) _idleAutoHidden = false;

        var shouldShow = show ?? _fencesHidden;
        if (shouldShow == !_fencesHidden) return;
        _fencesHidden = !shouldShow;
        _lastVisibilityChangeUtc = DateTime.UtcNow;

        if (shouldShow)
        {
            FenceCanvas.Visibility = Visibility.Visible;
            FenceCanvas.IsHitTestVisible = true;
            FenceCanvas.Opacity = 1;
            ToolTipService.SetIsEnabled(FenceCanvas, true);
            FenceCanvas.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });

            if (State.Settings.ShowDock)
            {
                Dock.Visibility = Visibility.Visible;
                Dock.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 0.94, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    });
            }

            if (!fromIdle) ShowToast("桌面围栏已显示");
        }
        else
        {
            CloseMinimalMenu();
            FenceCanvas.IsHitTestVisible = false;
            // ToolTip 是独立弹出窗口，收起画布不会带走它，必须主动关掉。
            // 双保险：先按记录关掉已打开的，再临时禁用 ToolTipService（会自动收起当前提示）。
            ToolTipTracker.CloseAll();
            ToolTipService.SetIsEnabled(FenceCanvas, false);
            var fade = new DoubleAnimation(FenceCanvas.Opacity, 0, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };
            fade.Completed += (_, _) =>
            {
                if (_fencesHidden) FenceCanvas.Visibility = Visibility.Collapsed;
            };
            FenceCanvas.BeginAnimation(OpacityProperty, fade);

            if (Dock.Visibility == Visibility.Visible)
            {
                var dockFade = new DoubleAnimation(Dock.Opacity, 0, TimeSpan.FromMilliseconds(150));
                dockFade.Completed += (_, _) =>
                {
                    if (_fencesHidden) Dock.Visibility = Visibility.Collapsed;
                };
                Dock.BeginAnimation(OpacityProperty, dockFade);
            }

            if (!fromIdle) ShowToast("围栏已隐藏 · 双击桌面或 Ctrl+Alt+D 恢复", 2800);
        }

        UpdateSystemIconsVisibility();
        _tray?.UpdateHidden(_fencesHidden);
        DiagMouse($"VIS show={shouldShow} canvasVis={FenceCanvas.Visibility} canvasHit={FenceCanvas.IsHitTestVisible} islandL={IslandLeft():0} islandW={(_musicIsland?.Width ?? 0):0}");
    }

    private void UpdateDockVisibility()
    {
        if (!_initialized || _fencesHidden || !State.Settings.ShowDock)
        {
            Dock.Visibility = Visibility.Collapsed;
            return;
        }

        Dock.Visibility = Visibility.Visible;
        Dock.BeginAnimation(OpacityProperty, new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(120)));
    }

    public void ApplyIconSize(int size)
    {
        State.Settings.IconSize = Math.Clamp(size, 32, 56);
        foreach (var control in _fences.Values)
        {
            control.IconSize = State.Settings.IconSize;
        }
        SaveSoon();
    }

    public void SetDockVisible(bool visible)
    {
        State.Settings.ShowDock = visible;
        UpdateDockVisibility();
        SaveSoon();
    }

    /// <summary>切换简约模式：桌面只保留必要图标，其余内容从围栏菜单里进入。</summary>
    public void SetMinimalMode(bool enabled)
    {
        if (_minimalMode == enabled)
        {
            State.Settings.MinimalMode = enabled;
            SaveSoon();
            return;
        }

        _minimalMode = enabled;
        State.Settings.MinimalMode = enabled;
        CloseMinimalMenu();

        if (enabled)
        {
            if (_idleAutoHidden) RestoreFromIdleHide();
            if (_fencesHidden) ToggleFences(true, fromIdle: true);
            // 简约模式要求桌面上不出现原生桌面图标
            State.Settings.HideDesktopIcons = true;
            _ = ApplyDesktopIconStateAsync(true, takeOwnership: true, notify: false);
        }

        ApplyMinimalFenceVisibility();
        UpdateSystemIconsVisibility();
        UpdateDockVisibility();
        SaveSoon();
        ShowToast(enabled
            ? "简约模式已开启 · 鼠标移到屏幕边缘呼出应用菜单"
            : "简约模式已关闭");
    }

    private void ApplyMinimalFenceVisibility()
    {
        foreach (var control in _fences.Values)
        {
            control.Visibility = _minimalMode ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>
    /// 启动时播放一次"图标被有序收录"动画；简约模式下图标有序飞出屏幕外。
    /// 只是覆盖在桌面层的装饰动画，不拦截鼠标，也不改变任何真实文件。
    /// </summary>
    private async Task PlayStartupAnimationAsync()
    {
        if (_isClosing || !_initialized) return;
        await Task.Delay(650);
        if (_isClosing) return;
        if (!_minimalMode && _fencesHidden) return;

        var screenWidth = RootGrid.ActualWidth > 1 ? RootGrid.ActualWidth : Width;
        var screenHeight = RootGrid.ActualHeight > 1 ? RootGrid.ActualHeight : Height;
        if (screenWidth <= 1 || screenHeight <= 1) return;

        var planned = new List<(FenceItemModel Item, int ItemIndex, double StartX, double StartY,
            double TargetX, double TargetY, double Size)>();
        var index = 0;
        const int maxItems = 60;

        foreach (var fence in State.Fences)
        {
            if (planned.Count >= maxItems) break;
            if (fence.IsHidden || fence.IsPortal || fence.Items.Count == 0) continue;

            var columns = Math.Max(1, (int)((fence.Width - 20) / 80.0));
            var visibleRows = Math.Max(1, (int)((fence.Height - 60) / 88.0));
            var limit = _minimalMode ? fence.Items.Count : Math.Min(fence.Items.Count, columns * visibleRows);

            for (var i = 0; i < limit && planned.Count < maxItems; i++)
            {
                var item = fence.Items[i];
                var size = Math.Clamp(State.Settings.IconSize, 34, 44);

                var gridRows = Math.Max(1, (int)((screenHeight - 40) / 92));
                var col = index / gridRows;
                var row = index % gridRows;
                var startX = 22 + col * 88;
                var startY = 22 + row * 92;

                double targetX;
                double targetY;
                if (_minimalMode)
                {
                    if (startX < screenWidth / 2)
                    {
                        targetX = -size - 30;
                        targetY = startY;
                    }
                    else
                    {
                        targetX = screenWidth + 30;
                        targetY = startY;
                    }
                }
                else
                {
                    if (!_fences.TryGetValue(fence.Id, out var control)) continue;
                    var fenceX = Canvas.GetLeft(control);
                    var fenceY = Canvas.GetTop(control);
                    if (double.IsNaN(fenceX)) fenceX = fence.X;
                    if (double.IsNaN(fenceY)) fenceY = fence.Y;
                    var itemCol = i % columns;
                    var itemRow = i / columns;
                    targetX = fenceX + 8 + itemCol * 80 + 34;
                    targetY = fenceY + 50 + itemRow * 88 + 34;
                }

                planned.Add((item, i, startX, startY, targetX, targetY, size));
                index++;
            }
        }

        if (planned.Count == 0) return;

        // 先把动画要用到的图标准备好，避免一开始全是占位方块
        var iconSources = new ImageSource?[planned.Count];
        await Task.WhenAll(planned.Select(async (entry, i) =>
        {
            var icon = entry.Item.Icon;
            if (icon is null)
            {
                var target = entry.Item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? DesktopService.ResolveShortcutTarget(entry.Item.Path)
                    : null;
                try { icon = await IconService.GetAsync(entry.Item.Path, target); }
                catch { icon = null; }
            }

            iconSources[i] = icon;
        }));
        if (_isClosing) return;

        var ghosts = new List<(FrameworkElement Visual, double StartX, double StartY,
            double TargetX, double TargetY)>();
        for (var p = 0; p < planned.Count; p++)
        {
            var entry = planned[p];
            FrameworkElement visual;
            if (iconSources[p] is { } icon)
            {
                visual = new Image
                {
                    Width = entry.Size,
                    Height = entry.Size,
                    Source = icon,
                    Stretch = Stretch.Uniform,
                };
            }
            else
            {
                var label = string.IsNullOrWhiteSpace(entry.Item.DisplayName)
                    ? "?"
                    : entry.Item.DisplayName[..1];
                visual = new Border
                {
                    Width = entry.Size,
                    Height = entry.Size,
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
                    Child = new TextBlock
                    {
                        Text = label,
                        Foreground = Brushes.White,
                        FontSize = 16,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
            }

            Canvas.SetLeft(visual, entry.StartX);
            Canvas.SetTop(visual, entry.StartY);
            visual.RenderTransform = new TranslateTransform();
            StartupAnimationCanvas.Children.Add(visual);
            ghosts.Add((visual, entry.StartX, entry.StartY, entry.TargetX, entry.TargetY));
        }

        StartupAnimationCanvas.Visibility = Visibility.Visible;
        LogService.Info($"启动动画：{ghosts.Count} 个图标" + (_minimalMode ? "有序飞离屏幕" : "有序收录进围栏"));
        var gap = ghosts.Count > 1 ? Math.Min(34.0, 1150.0 / (ghosts.Count - 1)) : 0;
        const double durationMs = 520;

        for (var i = 0; i < ghosts.Count; i++)
        {
            var ghost = ghosts[i];
            var begin = TimeSpan.FromMilliseconds(i * gap);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var translate = (TranslateTransform)ghost.Visual.RenderTransform;
            translate.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, ghost.TargetX - ghost.StartX,
                    TimeSpan.FromMilliseconds(durationMs)) { BeginTime = begin, EasingFunction = ease });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, ghost.TargetY - ghost.StartY,
                    TimeSpan.FromMilliseconds(durationMs)) { BeginTime = begin, EasingFunction = ease });
            ghost.Visual.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220))
                {
                    BeginTime = begin + TimeSpan.FromMilliseconds(durationMs - 220),
                    EasingFunction = ease,
                });
        }

        await Task.Delay((int)(ghosts.Count * gap + durationMs + 150));
        if (_isClosing) return;
        StartupAnimationCanvas.Children.Clear();
        StartupAnimationCanvas.Visibility = Visibility.Collapsed;
    }
    private void CloseMinimalMenu()
    {
        var menu = _minimalMenu;
        if (menu is null) return;
        try { menu.Dismiss(); }
        catch
        {
            try { menu.Close(); } catch { }
            if (ReferenceEquals(_minimalMenu, menu)) _minimalMenu = null;
        }
    }

    private void OpenMinimalMenu(MinimalMenuWindow.MenuEdge edge, bool keyboardMode,
        double anchorX, double anchorY)
    {
        if (_isClosing || !_minimalMode || !_initialized) return;
        if (_minimalMenu is { IsVisible: true }) return;

        var categories = State.Fences
            .Where(f => !f.IsHidden && !f.IsPortal && f.Items.Count > 0)
            .ToList();
        if (categories.Count == 0)
        {
            ShowToast("简约模式：还没有可以显示的应用分类");
            return;
        }

        var menu = new MinimalMenuWindow(this, categories, edge, anchorX, anchorY, keyboardMode);
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_minimalMenu, menu)) _minimalMenu = null;
            _lastMinimalMenuClosedUtc = DateTime.UtcNow;
        };
        _minimalMenu = menu;
        menu.Show();
        LogService.Info($"简约菜单：已打开（{edge}，{(keyboardMode ? "键盘" : "鼠标")}）");
    }

    private void HandleMinimalEdgeMouseMove(Point point)
    {
        if (!_minimalMode || _isClosing || !_initialized) return;
        // 贴边触发用最高优先级调度，避免排在普通鼠标消息后面产生“慢半拍”的感觉。
        Dispatcher.BeginInvoke(new Action(() => HandleMinimalEdgeOnUi(point)), DispatcherPriority.Send);
    }

    private void HandleMinimalEdgeOnUi(Point point)
    {
        if (!_minimalMode || _isClosing || !_initialized) return;
        if (_minimalMenu is { IsVisible: true }) return;

        var now = DateTime.UtcNow;
        if ((now - _lastMinimalMenuClosedUtc).TotalMilliseconds < 180) return;

        var screenWidth = SystemParameters.PrimaryScreenWidth;
        MinimalMenuWindow.MenuEdge? edge = null;
        // 顶部菜单已取消：只保留左右边缘，顶部整条区域（含两个上角）都不触发。
        if (point.Y <= 3) return;
        if (point.X <= 3) edge = MinimalMenuWindow.MenuEdge.Left;
        else if (point.X >= screenWidth - 4) edge = MinimalMenuWindow.MenuEdge.Right;
        if (edge is null) return;
        // 只有桌面处于前台时才响应边缘，避免在使用其他软件时弹出菜单遮挡界面。
        // 仅在光标真正到达边缘时读取一次前台窗口；不截图，也不启动常驻监测。
        if (!CanOpenMinimalEdgeMenuAt(point)) return;

        _lastMinimalEdgeOpenUtc = now;
        LogService.Info($"简约菜单：{edge} 边缘触发 ({point.X:0},{point.Y:0})");
        OpenMinimalMenu(edge.Value, keyboardMode: false, point.X, point.Y);
    }

    /// <summary>
    /// 边缘菜单是否允许弹出：
    /// - 桌面（或本程序的桌面层窗口）在前台：允许；
    /// - 其他软件最小化后，Windows 可能把前台交给任务栏，此时只要光标所在的边缘
    ///   确实露出桌面（而不是被别的窗口盖住）：也允许；
    /// - 浏览器、聊天软件等普通窗口在前台：不允许，避免菜单遮挡正在使用的界面。
    /// 只做同步的窗口状态查询，不截图、不轮询、不新增常驻监测。
    /// </summary>
    private bool CanOpenMinimalEdgeMenuAt(Point point)
    {
        if (IsDesktopOrSelfForeground()) return true;

        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundClass = NativeMethods.ClassNameOf(foreground);
        var isTaskbar = foregroundClass.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                        foregroundClass.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);
        if (!isTaskbar) return false;

        var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT(
            (int)Math.Round(point.X), (int)Math.Round(point.Y)));
        if (hwnd == IntPtr.Zero) return false;
        if (hwnd == _hwnd || NativeMethods.IsDesktopWindow(hwnd)) return true;

        var root = NativeMethods.GetAncestor(hwnd, 2);
        return root == _hwnd || (root != IntPtr.Zero && NativeMethods.IsDesktopWindow(root));
    }

    /// <summary>
    /// 菜单可见时由全局鼠标钩子接管滚轮：菜单窗口不一定是前台窗口（焦点可能仍在桌面），
    /// 靠 WPF 的鼠标滚轮路由会在空白处失灵。这里只在光标确实位于菜单窗口内时消费滚轮。
    /// </summary>
    private bool TryHandleMinimalMenuWheel(Point point, int delta)
    {
        var menu = _minimalMenu;
        if (menu is null || delta == 0) return false;
        if (Dispatcher.CheckAccess()) return HandleMinimalMenuWheelOnUi(menu, point, delta);
        try
        {
            return (bool)Dispatcher.Invoke(new Func<bool>(() =>
                HandleMinimalMenuWheelOnUi(menu, point, delta)));
        }
        catch
        {
            return false;
        }
    }

    private bool HandleMinimalMenuWheelOnUi(MinimalMenuWindow menu, Point point, int delta)
    {
        if (!ReferenceEquals(_minimalMenu, menu) || !menu.IsVisible) return false;
        try
        {
            var handle = new WindowInteropHelper(menu).Handle;
            if (handle == IntPtr.Zero) return false;
            if (!NativeMethods.GetWindowRect(handle, out var rect)) return false;
            if (point.X < rect.Left || point.X > rect.Right ||
                point.Y < rect.Top || point.Y > rect.Bottom)
            {
                return false;
            }

            menu.HandleGlobalWheel(point, delta);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>全局键盘钩子：菜单打开时转发方向键/回车/Esc；菜单关闭时 Esc 可唤出菜单。</summary>
    private bool TryHandleMinimalKey(int vkCode)
    {
        if (_minimalMenu is { IsVisible: true } menu)
        {
            return menu.HandleGlobalKey(vkCode);
        }

        return vkCode == 0x1B && TryHandleMinimalEscape();
    }

    private void CloseMinimalMenuIfOutside(Point point)
    {
        if (_minimalMenu is not { IsVisible: true } menu) return;

        try
        {
            var handle = new WindowInteropHelper(menu).Handle;
            if (handle == IntPtr.Zero) return;
            if (!NativeMethods.GetWindowRect(handle, out var rect)) return;
            if (point.X >= rect.Left && point.X <= rect.Right &&
                point.Y >= rect.Top && point.Y <= rect.Bottom)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_minimalMenu, menu)) menu.Dismiss();
            }));
        }
        catch
        {
            // 关闭过程中忽略
        }
    }

    /// <summary>ESC：桌面在前台且没有其它菜单/对话框占用时，唤出简约模式菜单。</summary>
    private bool TryHandleMinimalEscape()
    {
        if (!_minimalMode || _isClosing || !_initialized) return false;
        if (_minimalMenu is { IsVisible: true }) return false;

        if (!IsDesktopOrSelfForeground()) return false;

        if (Application.Current is { } app &&
            app.Windows.OfType<Window>().Any(w => !ReferenceEquals(w, this) && w.IsVisible && w.IsActive))
        {
            return false;
        }

        var workArea = SystemParameters.WorkArea;
        Dispatcher.BeginInvoke(new Action(() =>
            OpenMinimalMenu(MinimalMenuWindow.MenuEdge.Left, keyboardMode: true, 0,
                workArea.Top + workArea.Height / 2)));
        return true;
    }

    public void OpenSearch()
    {
        if (_search is { IsVisible: true })
        {
            _search.Activate();
            _search.FocusQuery();
            return;
        }

        var results = new List<SearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fence in State.Fences)
        {
            if (fence.IsHidden) continue;
            foreach (var item in fence.Items)
            {
                if (!seen.Add(item.Path)) continue;
                results.Add(new SearchResult(item, fence.Title, fence.Accent));
            }
        }

        _search = new SearchWindow(this, results);
        _search.Closed += (_, _) =>
        {
            _search = null;
            Dispatcher.BeginInvoke(new Action(EnsureAboveDesktop), DispatcherPriority.Background);
        };
        _search.Show();
        _search.Activate();
        _search.FocusQuery();
    }

    public void OpenSettings()
    {
        if (_settings is { IsVisible: true })
        {
            _settings.Activate();
            return;
        }

        _settings = new SettingsWindow(this);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    public void CreateNewFence()
    {
        if (_fencesHidden) ToggleFences(true);
        var spot = FindFreeSpot(340, 300);
        var accent = State.Fences.Count == 0 ? "teal" : AccentPalette.Next(State.Fences[^1].Accent);
        var fence = new FenceModel
        {
            Title = "新建围栏",
            Accent = accent,
            X = spot.X,
            Y = spot.Y,
            Width = 340,
            Height = 300,
        };
        State.Fences.Add(fence);
        var control = AddFenceControl(fence, animate: true);
        SaveSoon();
        ShowToast("已新建围栏");
        Dispatcher.BeginInvoke(new Action(control.StartRename), DispatcherPriority.Input);
    }

    public void OrganizeDesktop()
    {
        var added = ImportNewDesktopItems(silent: false);
        if (added == 0)
        {
            ShowToast("桌面已经很整洁，没有发现新的图标");
        }
    }

    private int ImportNewDesktopItems(bool silent)
    {
        if (_isClosing) return 0;

        PruneMissingItems(notify: false);

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fence in State.Fences)
        {
            foreach (var item in fence.Items)
            {
                known.Add(item.Path);
            }
        }

        var ignored = new HashSet<string>(State.IgnoredPaths, StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var enumerated = 0;

        // 已经收进围栏的程序（目标程序 + 参数），用来挡住桌面上的重复快捷方式。
        var knownAppKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in known)
        {
            var key = AppKeyOf(path);
            if (key is not null) knownAppKeys.Add(key);
        }

        foreach (var desktopItem in DesktopService.EnumerateDesktopItems(State.Settings.IncludeHiddenDesktopItems))
        {
            enumerated++;
            if (known.Contains(desktopItem.Path)) continue;

            // 被"从围栏移除"过的项目默认跳过，但如果文件本身变过
            // （重装软件、重建快捷方式），就重新收纳，否则会像以前那样永久消失。
            if (ignored.Contains(desktopItem.Path))
            {
                if (!ShouldReimportIgnored(desktopItem)) continue;
                ForgetIgnored(desktopItem.Path);
                ignored.Remove(desktopItem.Path);
            }

            // 同一个程序已经有一个快捷方式在围栏里了（升级残留、手动建了两次），
            // 不再重复显示第二个。文件本身不动，随时可以在设置里恢复。
            var appKey = AppKeyOf(desktopItem.Path);
            if (appKey is not null && knownAppKeys.Contains(appKey))
            {
                IgnoreDesktopPath(desktopItem.Path);
                ignored.Add(desktopItem.Path);
                LogService.Info($"跳过重复的快捷方式: {desktopItem.Path}");
                continue;
            }

            if (appKey is not null) knownAppKeys.Add(appKey);
            var targetPath = desktopItem.IsDirectory
                ? null
                : DesktopService.ResolveShortcutTarget(desktopItem.Path);
            var category = CategoryRules.Classify(desktopItem.Path, desktopItem.IsDirectory, targetPath);
            var target = EnsureCategoryFence(category);
            if (target.Model.Items.Any(i => string.Equals(i.Path, desktopItem.Path, StringComparison.OrdinalIgnoreCase)))
            {
                known.Add(desktopItem.Path);
                continue;
            }

            target.Model.Items.Add(new FenceItemModel(desktopItem.Path));
            known.Add(desktopItem.Path);
            added++;
        }

        if (added > 0)
        {
            SaveSoon();
            if (!silent) ShowToast($"已收纳 {added} 个新图标");
        }

        LogService.Info($"桌面导入: 枚举 {enumerated}，新增 {added}");
        return added;
    }

    private int PruneMissingItems(bool notify)
    {
        var removed = 0;
        foreach (var fence in State.Fences)
        {
            if (fence.IsPortal) continue;
            var missing = fence.Items
                .Where(item => string.IsNullOrWhiteSpace(item.Path) || !DesktopService.PathExists(item.Path))
                .ToList();
            foreach (var item in missing)
            {
                fence.Items.Remove(item);
                IconService.Invalidate(item.Path);
                removed++;
            }
        }

        if (removed > 0)
        {
            SaveSoon();
            if (notify) ShowToast($"已清理 {removed} 个失效项目");
        }

        return removed;
    }

    public void RefreshFence(FenceControl control)
    {
        var removed = PruneMissingItems(notify: false);
        if (control.Model.IsPortal)
        {
            RefreshPortal(control);
        }
        else
        {
            control.RefreshMissing();
            // 手动"刷新围栏"时强制重取图标：图标缓存重建后这是最直接的补救手段。
            IconService.InvalidateAll();
            control.RefreshIcons(force: true);
        }

        ShowToast(removed > 0 ? $"已清理 {removed} 个失效项目" : "围栏已刷新");
    }

    /// <summary>
    /// 一次性整理：让"文件围栏"只装文件、"程序围栏"只装程序。
    /// 图片素材 / 文档资料 / 其他 = 文件围栏；开发 / 常用 / 聊天 / 办公 / 游戏 = 程序围栏。
    /// 只有"类别装错了"才搬运（文件进了程序围栏、或程序进了文件围栏），
    /// 程序之间的位置保持用户手动摆放的样子。
    /// </summary>
    /// <summary>
    /// 一次性整理：文件全部并进唯一的"文件"围栏，应用按类型细分到各自的应用围栏。
    /// 视频、文档、压缩包、文件夹都算"文件"，不再细分；只有应用才分类。
    /// 应用之间的位置完全不动（保留用户手动摆放）。
    /// </summary>
    private bool MigrateCategoryAssignments()
    {
        if (State.Settings.SettingsMigrationVersion >= 6) return false;
        State.Settings.SettingsMigrationVersion = 6;

        var moved = 0;
        var categoryFences = State.Fences
            .Where(f => !f.IsHidden && !f.IsPortal && !string.IsNullOrEmpty(f.CategoryKey))
            .ToList();

        // 复用已有的文件类围栏（图片素材/文档资料/文件夹/其他）当合并目标，
        // 这样它原来的位置和大小保持不变。
        var fileFence = categoryFences.FirstOrDefault(f => CategoryRules.IsFileCategory(f.CategoryKey));
        if (fileFence is null)
        {
            fileFence = new FenceModel
            {
                Title = CategoryRules.Files.Title,
                Accent = CategoryRules.Files.Accent,
                CategoryKey = CategoryRules.Files.Key,
                X = 64,
                Y = 480,
                Width = 340,
                Height = 360,
            };
            State.Fences.Add(fileFence);
        }
        else
        {
            fileFence.Title = CategoryRules.Files.Title;
            fileFence.CategoryKey = CategoryRules.Files.Key;
            fileFence.Accent = CategoryRules.Files.Accent;
        }

        foreach (var fence in categoryFences)
        {
            foreach (var item in fence.Items.ToList())
            {
                if (string.IsNullOrWhiteSpace(item.Path)) continue;

                bool isDirectory;
                try { isDirectory = Directory.Exists(item.Path); }
                catch { isDirectory = false; }

                var isApp = !isDirectory && CategoryRules.IsAppFile(item.Path);

                // 文件（含文件夹、压缩包、图片、文档）：全部并到"文件"围栏
                if (!isApp)
                {
                    if (ReferenceEquals(fence, fileFence)) continue;
                    fence.Items.Remove(item);
                    if (!fileFence.Items.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                    {
                        fileFence.Items.Add(item);
                    }

                    moved++;
                    continue;
                }

                // 应用：只有待在文件围栏里的才需要搬；已经在应用围栏里的保持用户摆放
                if (!CategoryRules.IsFileCategory(fence.CategoryKey)) continue;

                string? target = null;
                if (item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                    item.Path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                {
                    target = DesktopService.ResolveShortcutTarget(item.Path);
                }

                var category = CategoryRules.Classify(item.Path, isDirectory: false, targetPath: target);
                var destination = EnsureCategoryFence(category);
                if (ReferenceEquals(destination.Model, fence) || ReferenceEquals(destination.Model, fileFence)) continue;

                fence.Items.Remove(item);
                if (!destination.Model.Items.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    destination.Model.Items.Add(item);
                }

                moved++;
            }
        }

        // 合并后清空的旧文件围栏去掉（图片素材 / 文档资料 / 文件夹 / 其他）
        foreach (var stale in State.Fences
                     .Where(f => !f.IsHidden && !f.IsPortal
                                 && !ReferenceEquals(f, fileFence)
                                 && CategoryRules.IsFileCategory(f.CategoryKey)
                                 && f.Items.Count == 0)
                     .ToList())
        {
            State.Fences.Remove(stale);
            if (_fences.TryGetValue(stale.Id, out var control))
            {
                _fences.Remove(stale.Id);
                FenceCanvas.Children.Remove(control);
            }
        }

        SaveSoon();
        if (moved > 0) LogService.Info($"文件归入「文件」围栏：调整了 {moved} 个项目");
        return moved > 0;
    }
    private FenceControl EnsureCategoryFence(CategoryDefinition category)
    {
        var existing = State.Fences.FirstOrDefault(f =>
            !f.IsPortal &&
            (string.Equals(f.CategoryKey, category.Key, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(f.Title, category.Title, StringComparison.OrdinalIgnoreCase)));
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.CategoryKey))
            {
                existing.CategoryKey = category.Key;
            }
            if (_fences.TryGetValue(existing.Id, out var existingControl)) return existingControl;
            return AddFenceControl(existing, animate: true);
        }

        var spot = FindFreeSpot(340, 360);
        var fence = new FenceModel
        {
            Title = category.Title,
            Accent = category.Accent,
            CategoryKey = category.Key,
            X = spot.X,
            Y = spot.Y,
            Width = 340,
            Height = 360,
        };
        State.Fences.Add(fence);
        SaveSoon();
        return AddFenceControl(fence, animate: true);
    }

    private Rect FindFreeSpot(double width, double height)
    {
        var occupied = State.Fences
            .Select(f => new Rect(f.X, f.Y, f.Width, f.Collapsed ? LayoutService.HeaderHeight : f.Height))
            .ToList();
        occupied.Add(new Rect(WorkAreaRect.Right - 330, WorkAreaRect.Bottom - 82, 330, 82));
        return LayoutService.FindFreeSpot(WorkAreaRect, occupied, width, height);
    }

    private void RecycleBinIcon_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(FenceDragPayload.Format)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void RecycleBinIcon_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(FenceDragPayload.Format) &&
            e.Data.GetData(FenceDragPayload.Format) is FenceDragPayload payload)
        {
            RecycleDroppedPaths(new[] { payload.Path });
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            RecycleDroppedPaths(files);
            e.Handled = true;
        }
    }

    /// <summary>拖拽结束后调用：把已经被外部移走/删除的项目从围栏里清掉。</summary>
    public void AfterExternalDrag()
    {
        if (_isClosing) return;
        var removed = PruneMissingItems(notify: false);
        if (removed > 0)
        {
            SaveSoon();
            ShowToast($"已清理 {removed} 个已移走的项目");
        }
    }

    /// <summary>把拖到回收站图标上的文件/快捷方式移到回收站。</summary>
    public void RecycleDroppedPaths(IEnumerable<string> paths)
    {
        var moved = 0;
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!DesktopService.PathExists(path)) continue;
            if (!DesktopService.DeleteToRecycleBin(path, out var error))
            {
                LogService.Error("拖到回收站失败: " + path + " " + error);
                ShowToast("移到回收站失败：" + error);
                continue;
            }

            RemovePathFromAllFences(path);
            moved++;
        }

        if (moved > 0)
        {
            SaveSoon();
            ShowToast($"已将 {moved} 项移到回收站");
            _ = RefreshSystemIconAsync("回收站");
        }
    }

    /// <summary>把外部文件拖进文件夹门户围栏，真实移动到该文件夹。</summary>
    public void AddExternalFilesToPortal(FenceControl portal, IEnumerable<string> files)
    {
        if (!portal.Model.IsPortal || string.IsNullOrWhiteSpace(portal.Model.FolderPath)) return;
        MovePathsIntoFolder(files, portal.Model.FolderPath);
    }

    /// <summary>把围栏里的条目拖进文件夹门户围栏。</summary>
    public void MoveItemToPortal(FenceDragPayload payload, FenceControl portal)
    {
        if (!portal.Model.IsPortal || string.IsNullOrWhiteSpace(portal.Model.FolderPath)) return;
        MovePathsIntoFolder(new[] { payload.Path }, portal.Model.FolderPath);
    }

    /// <summary>把围栏里的条目拖到某个文件夹上。</summary>
    public void MoveItemIntoFolder(FenceDragPayload payload, string folderPath)
    {
        MovePathsIntoFolder(new[] { payload.Path }, folderPath);
    }

    /// <summary>把外部文件拖到某个文件夹上。</summary>
    public void MoveExternalFilesIntoFolder(IEnumerable<string> files, string folderPath)
    {
        MovePathsIntoFolder(files, folderPath);
    }

    /// <summary>把文件/文件夹物理移动进目标文件夹，并同步围栏引用。</summary>
    private void MovePathsIntoFolder(IEnumerable<string> paths, string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            ShowToast("目标文件夹不存在");
            return;
        }

        var folder = Path.GetFullPath(folderPath).TrimEnd('\\');
        var moved = 0;

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!DesktopService.PathExists(path)) continue;

            try
            {
                var source = Path.GetFullPath(path).TrimEnd('\\');
                var sourceDir = Directory.Exists(source) ? source : Path.GetDirectoryName(source)?.TrimEnd('\\');

                if (string.Equals(sourceDir, folder, StringComparison.OrdinalIgnoreCase)) continue;
                if (Directory.Exists(source) &&
                    (string.Equals(source, folder, StringComparison.OrdinalIgnoreCase) ||
                     folder.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    ShowToast("不能把文件夹移动到它自己里面");
                    continue;
                }

                var destination = MakeUniqueDestination(folder, Path.GetFileName(source));
                if (Directory.Exists(source))
                {
                    MoveFolder(source, destination);
                }
                else
                {
                    MoveFile(source, destination);
                }

                RemovePathFromAllFences(source);
                if (!string.IsNullOrEmpty(sourceDir)) RefreshPortalsForFolder(sourceDir);
                moved++;
            }
            catch (Exception ex)
            {
                LogService.Error("移动到文件夹失败: " + path + " -> " + folderPath, ex);
                ShowToast("移动失败：" + ex.Message);
            }
        }

        if (moved > 0)
        {
            SaveSoon();
            RefreshPortalsForFolder(folderPath);
            ShowToast($"已移动 {moved} 项到「{Path.GetFileName(folderPath)}」");
        }
    }

    private static string MakeUniqueDestination(string folder, string fileName)
    {
        var destination = Path.Combine(folder, fileName);
        if (!File.Exists(destination) && !Directory.Exists(destination)) return destination;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }

        return Path.Combine(folder, $"{stem} ({DateTime.Now:HHmmss}){ext}");
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination);
        }
        catch (IOException)
        {
            // 跨卷时 File.Move 可能失败，退回复制再删除
            File.Copy(source, destination, overwrite: false);
            File.Delete(source);
        }
    }

    private static void MoveFolder(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            CopyDirectory(source, destination);
            Directory.Delete(source, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    private void RefreshPortalsForFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        foreach (var fence in State.Fences.Where(f =>
                     f.IsPortal &&
                     !string.IsNullOrWhiteSpace(f.FolderPath) &&
                     string.Equals(Path.GetFullPath(f.FolderPath).TrimEnd('\\'), Path.GetFullPath(folderPath).TrimEnd('\\'),
                         StringComparison.OrdinalIgnoreCase)).ToList())
        {
            LoadPortalItems(fence, notify: false);
            if (_fences.TryGetValue(fence.Id, out var control)) control.RefreshVisualState();
        }
    }

    public void AddExternalFiles(FenceControl target, IEnumerable<string> files)
    {
        if (target.Model.IsPortal) return;

        var added = 0;
        foreach (var file in files)
        {
            try
            {
                var fullPath = Path.GetFullPath(file);
                if (!DesktopService.PathExists(fullPath)) continue;
                if (target.Model.Items.Any(i => string.Equals(i.Path, fullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                target.Model.Items.Add(new FenceItemModel(fullPath));
                State.IgnoredPaths.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
                added++;
            }
            catch (Exception ex)
            {
                LogService.Error("添加文件失败: " + file, ex);
            }
        }

        if (added > 0)
        {
            SaveSoon();
            ShowToast($"已添加 {added} 项到「{target.Model.Title}」");
        }
        else
        {
            ShowToast("这些项目已经在围栏中了");
        }
    }

    public void MoveItemToFence(FenceDragPayload payload, FenceControl target)
    {
        if (target.Model.IsPortal) return;
        var source = State.Fences.FirstOrDefault(f => f.Id == payload.FenceId);
        if (source is null || source.Id == target.Model.Id) return;
        var item = source.Items.FirstOrDefault(i =>
            string.Equals(i.Path, payload.Path, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        if (!source.IsPortal) source.Items.Remove(item);
        if (!target.Model.Items.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
        {
            target.Model.Items.Add(new FenceItemModel(item.Path) { CustomName = item.CustomName });
            ShowToast($"已移动到「{target.Model.Title}」");
        }
        else
        {
            ShowToast("目标围栏中已经包含这个项目");
        }

        SaveSoon();
    }

    public void RemoveItem(FenceControl fence, FenceItemModel item)
    {
        if (fence.Model.IsPortal) return;
        if (!fence.Model.Items.Remove(item)) return;
        IgnoreDesktopPath(item.Path);
        SaveSoon();
        ShowToast("已从围栏中移除，桌面文件不会被删除");
    }

    public async void LaunchItem(FenceItemModel item)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path) || !_launchingPaths.Add(path)) return;

        try
        {
            var (ok, error) = await RunOnStaThreadAsync(() =>
            {
                var launched = DesktopService.Launch(path, out var launchError);
                return (launched, launchError);
            });

            if (ok)
            {
                item.IsMissing = false;
                RecordLaunch(item);
                return;
            }

            item.IsMissing = true;
            ShowToast("无法打开「" + item.DisplayName + "」" + (string.IsNullOrWhiteSpace(error) ? "" : "：" + error));
            DesktopService.PlayErrorSound();
        }
        catch (Exception ex)
        {
            LogService.Error("启动失败: " + path, ex);
            ShowToast("无法打开「" + item.DisplayName + "」");
        }
        finally
        {
            await Task.Delay(650);
            _launchingPaths.Remove(path);
        }
    }

    private static Task<T> RunOnStaThreadAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "FenceDesk launch",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    public void RenameItem(FenceItemModel item)
    {
        if (string.IsNullOrWhiteSpace(item.Path) || !DesktopService.PathExists(item.Path))
        {
            RemovePathFromAllFences(item.Path);
            ShowToast("文件已不存在，已从围栏移除");
            SaveSoon();
            return;
        }

        var oldPath = item.Path;
        var isDirectory = Directory.Exists(oldPath);
        var extension = isDirectory ? string.Empty : Path.GetExtension(oldPath);
        var keepExtension = extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                            extension.Equals(".url", StringComparison.OrdinalIgnoreCase);
        var initial = !isDirectory && keepExtension ? item.DisplayName : Path.GetFileName(oldPath);

        if (!InputDialog.Show("重命名", "输入新的名称（扩展名会保留）", initial, out var name)) return;
        name = name.Trim();

        if (keepExtension &&
            name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^extension.Length].Trim();
        }

        var finalName = keepExtension ? name + extension : name;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(finalName) ||
            finalName is "." or ".." ||
            finalName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowToast("名称包含无效字符");
            return;
        }

        if (!DesktopService.RenamePath(oldPath, finalName, out var newPath, out var error) ||
            string.IsNullOrWhiteSpace(newPath))
        {
            ShowToast("重命名失败：" + error);
            DesktopService.PlayErrorSound();
            return;
        }

        State.IgnoredPaths.RemoveAll(p => string.Equals(p, oldPath, StringComparison.OrdinalIgnoreCase));

        foreach (var fence in State.Fences)
        {
            foreach (var other in fence.Items)
            {
                if (!string.Equals(other.Path, oldPath, StringComparison.OrdinalIgnoreCase)) continue;
                IconService.Invalidate(other.Path);
                other.Path = newPath;
                other.Icon = null;
                other.IconLoadStarted = false;
            }
        }

        IconService.Invalidate(oldPath);
        RefreshAllFenceIcons();
        RefreshPortalViews();
        SaveSoon();
        ShowToast("已重命名为「" + Path.GetFileName(newPath) + "」");
    }

    public void SetMusicIslandEnabled(bool enabled)
    {
        State.Settings.ShowMusicIsland = enabled;
        UpdateMusicIsland();
        SaveSoon();
    }

    private void UpdateMusicIsland()
    {
        if (State.Settings.ShowMusicIsland)
        {
            if (_musicIsland is not null) return;

            _musicIsland = new MusicIslandControl();
            FenceCanvas.Children.Add(_musicIsland);
            Panel.SetZIndex(_musicIsland, 1_000_000);
            _musicIsland.Moved += (_, _) => SaveIslandPosition();

            var width = FenceCanvas.ActualWidth > 1
                ? FenceCanvas.ActualWidth
                : SystemParameters.WorkArea.Width;
            var height = FenceCanvas.ActualHeight > 1
                ? FenceCanvas.ActualHeight
                : SystemParameters.WorkArea.Height;

            // 拖动过的位置要记住，否则每次开机都回到默认位置（看起来像"位置变了"）。
            if (State.Settings.MusicIslandX is { } savedX && State.Settings.MusicIslandY is { } savedY)
            {
                Canvas.SetLeft(_musicIsland, Math.Clamp(savedX, 0, Math.Max(0, width - _musicIsland.Width)));
                Canvas.SetTop(_musicIsland, Math.Clamp(savedY, 0, Math.Max(0, height - _musicIsland.Height)));
            }
            else
            {
                Canvas.SetLeft(_musicIsland, Math.Max(0, (width - _musicIsland.Width) / 2));
                Canvas.SetTop(_musicIsland, Math.Max(0, height - _musicIsland.Height - 16));
            }
        }
        else
        {
            if (_musicIsland is null) return;
            FenceCanvas.Children.Remove(_musicIsland);
            _musicIsland.Dispose();
            _musicIsland = null;
        }
    }

    public void SetSelectedItem(FenceControl fence, FenceItemModel item)
    {
        _selectedFence = fence;
        _selectedItem = item;
    }

    private bool TryHandleShortcut(FenceShortcut shortcut)
    {
        if (_isClosing || _fencesHidden || _originalDesktopMode) return false;
        var item = _selectedItem;
        var fence = _selectedFence;
        if (item is null || fence is null) return false;
        if (!fence.Model.Items.Contains(item)) return false;
        if (!IsDesktopOrSelfForeground()) return false;

        switch (shortcut)
        {
            case FenceShortcut.Delete:
                Dispatcher.BeginInvoke(new Action(() => DeleteItem(item)), DispatcherPriority.Input);
                return true;
            case FenceShortcut.Copy:
                Dispatcher.BeginInvoke(new Action(() => CopySelectedItem(item)), DispatcherPriority.Input);
                return true;
            case FenceShortcut.Paste:
                Dispatcher.BeginInvoke(new Action(async () => await PasteIntoSelectedFenceAsync(fence)),
                    DispatcherPriority.Input);
                return true;
            default:
                return false;
        }
    }

    private void CopySelectedItem(FenceItemModel item)
    {
        try
        {
            if (!DesktopService.PathExists(item.Path))
            {
                ShowToast("文件已不存在");
                return;
            }

            var files = new StringCollection { item.Path };
            Clipboard.SetFileDropList(files);
            ShowToast("已复制「" + item.DisplayName + "」");
        }
        catch (Exception ex)
        {
            LogService.Error("复制文件失败", ex);
            ShowToast("复制失败：" + ex.Message);
        }
    }

    private async Task PasteIntoSelectedFenceAsync(FenceControl fence)
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                ShowToast("剪贴板里没有可粘贴的文件");
                return;
            }

            var sources = Clipboard.GetFileDropList()
                .Cast<string>()
                .Where(DesktopService.PathExists)
                .ToList();
            if (sources.Count == 0)
            {
                ShowToast("剪贴板里没有可粘贴的文件");
                return;
            }

            var destination = fence.Model.IsPortal && !string.IsNullOrWhiteSpace(fence.Model.FolderPath) &&
                              Directory.Exists(fence.Model.FolderPath)
                ? fence.Model.FolderPath
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            var copied = await Task.Run(() =>
            {
                var results = new List<string>();
                foreach (var source in sources)
                {
                    try
                    {
                        results.Add(CopyIntoFolder(source, destination));
                    }
                    catch (Exception ex)
                    {
                        LogService.Error("粘贴失败: " + source, ex);
                    }
                }
                return results;
            });

            if (copied.Count == 0)
            {
                ShowToast("粘贴失败，没有文件被复制");
                return;
            }

            if (fence.Model.IsPortal)
            {
                LoadPortalItems(fence.Model, notify: false);
                fence.RefreshVisualState();
            }
            else
            {
                foreach (var path in copied)
                {
                    if (!fence.Model.Items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)))
                    {
                        fence.Model.Items.Add(new FenceItemModel(path));
                    }
                }
                RefreshAllFenceIcons();
            }

            SaveSoon();
            ShowToast($"已粘贴 {copied.Count} 个项目");
        }
        catch (Exception ex)
        {
            LogService.Error("粘贴到围栏失败", ex);
            ShowToast("粘贴失败：" + ex.Message);
        }
    }

    private static string CopyIntoFolder(string source, string destinationFolder)
    {
        Directory.CreateDirectory(destinationFolder);
        var isDirectory = Directory.Exists(source);
        var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name)) name = "未命名";
        var target = UniqueCopyPath(Path.Combine(destinationFolder, name), isDirectory);

        if (isDirectory)
        {
            CopyDirectoryRecursive(source, target);
        }
        else
        {
            File.Copy(source, target, overwrite: false);
        }

        return target;
    }

    private static string UniqueCopyPath(string target, bool isDirectory)
    {
        if (!File.Exists(target) && !Directory.Exists(target)) return target;
        var folder = Path.GetDirectoryName(target) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(target);
        var extension = isDirectory ? string.Empty : Path.GetExtension(target);
        for (var i = 2; i < 10000; i++)
        {
            var candidate = Path.Combine(folder, $"{name} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(folder, name + " (" + Guid.NewGuid().ToString("N") + ")" + extension);
    }

    private static void CopyDirectoryRecursive(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectoryRecursive(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }
    }

    public void DeleteItem(FenceItemModel item)
    {
        if (string.IsNullOrWhiteSpace(item.Path) || !DesktopService.PathExists(item.Path))
        {
            RemovePathFromAllFences(item.Path);
            if (ReferenceEquals(_selectedItem, item))
            {
                _selectedItem = null;
                _selectedFence = null;
            }
            ShowToast("文件已不存在，已从围栏移除");
            SaveSoon();
            return;
        }

        var result = ConfirmWindow.Ask("删除到回收站",
            $"将「{item.DisplayName}」移到回收站？\n\n文件会进入回收站，不会立即永久删除。", "删除", "取消");
        EnsureInteractiveState();
        if (!result) return;

        var oldPath = item.Path;
        var affectedFences = State.Fences
            .Where(f => !f.IsHidden && !f.IsPortal && f.Items.Contains(item))
            .ToList();

        if (!DesktopService.DeleteToRecycleBin(oldPath, out var error))
        {
            ShowToast("删除失败：" + error);
            DesktopService.PlayErrorSound();
            return;
        }

        RemovePathFromAllFences(oldPath);
        if (ReferenceEquals(_selectedItem, item))
        {
            _selectedItem = null;
            _selectedFence = null;
        }

        var removedEmptyFences = 0;
        foreach (var fence in affectedFences.Where(f => f.Items.Count == 0).ToList())
        {
            RemoveFence(fence);
            removedEmptyFences++;
        }

        IgnoreDesktopPath(oldPath);

        RefreshAllFenceIcons();
        RefreshPortalViews();
        SaveSoon();
        ShowToast(removedEmptyFences > 0 ? "已移到回收站，空围栏已自动移除" : "已移到回收站");
    }

    private void RemovePathFromAllFences(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        foreach (var fence in State.Fences)
        {
            var matches = fence.Items
                .Where(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var match in matches)
            {
                fence.Items.Remove(match);
            }
        }
        IconService.Invalidate(path);
    }

    public FenceModel EnsureHiddenFence()
    {
        var fence = State.Fences.FirstOrDefault(f => f.IsHidden);
        if (fence is not null) return fence;

        fence = new FenceModel
        {
            Title = "隐藏应用",
            Accent = "violet",
            IsHidden = true,
            Width = 420,
            Height = 420,
        };
        State.Fences.Add(fence);
        SaveNow();
        return fence;
    }

    public FenceModel? HiddenFence => State.Fences.FirstOrDefault(f => f.IsHidden);

    private void ProcessHiddenRequests()
    {
        if (_isClosing) return;
        foreach (var path in HiddenVaultService.TakeRequests())
        {
            AddToHiddenFence(path);
        }
    }

    public bool AddToHiddenFence(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !DesktopService.PathExists(path))
        {
            ShowToast("文件或文件夹不存在");
            return false;
        }

        var fullPath = Path.GetFullPath(path);
        var fence = EnsureHiddenFence();
        if (fence.Items.Any(i => string.Equals(i.Path, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            ShowToast("已经在隐藏应用中");
            return true;
        }

        if (!HiddenVaultService.TrySetHiddenAttribute(fullPath, true, out var wasHidden, out var error))
        {
            ShowToast("无法设置隐藏属性：" + error);
            return false;
        }

        RemovePathFromAllFences(fullPath);
        fence.Items.Add(new FenceItemModel(fullPath) { WasHidden = wasHidden });
        SaveNow();
        // 不要在右键菜单点击栈里同步重建所有围栏控件，否则 WPF 可能在
        // 菜单关闭前失去鼠标捕获，表现为界面卡住直到切换应用。
        Dispatcher.BeginInvoke(new Action(RenderFences), DispatcherPriority.Background);
        ShowToast("已加入隐藏应用");
        return true;
    }

    public void AddToHiddenFence(FenceItemModel item) => AddToHiddenFence(item.Path);

    public void RestoreHiddenItem(FenceItemModel item)
    {
        var fence = HiddenFence;
        if (fence is null) return;

        if (DesktopService.PathExists(item.Path))
        {
            HiddenVaultService.TrySetHiddenAttribute(item.Path, false, out _, out _);
        }

        fence.Items.Remove(item);
        SaveNow();
        Dispatcher.BeginInvoke(new Action(RenderFences), DispatcherPriority.Background);
        ShowToast("已取消隐藏，文件回到桌面可见状态");
    }

    public void OpenHiddenVault()
    {
        try
        {
            var fence = EnsureHiddenFence();
            var window = new HiddenVaultWindow(this, fence)
            {
                Owner = this,
            };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            LogService.Error("打开隐藏围栏失败", ex);
            ShowToast("打开隐藏应用失败：" + ex.Message);
        }
    }

    public async void CompressItem(FenceItemModel item)
    {
        if (!DesktopService.PathExists(item.Path))
        {
            ShowToast("文件或文件夹已不存在");
            return;
        }

        var name = Path.GetFileName(item.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var dialog = new SaveFileDialog
        {
            Title = "压缩为 ZIP",
            Filter = "ZIP 压缩包|*.zip",
            FileName = name + ".zip",
            DefaultExt = ".zip",
            AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(item.Path) ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dialog.ShowDialog(this) != true) return;

        using var cancellation = new CancellationTokenSource();
        var window = new ArchiveProgressWindow("正在压缩", Path.GetFileName(dialog.FileName));
        window.CancelRequested += (_, _) => cancellation.Cancel();
        window.Show();

        try
        {
            await ArchiveService.CompressAsync(item.Path, dialog.FileName, window.Progress, cancellation.Token);
            CloseProgressWindow(window);
            ShowToast("已压缩为 " + Path.GetFileName(dialog.FileName));
        }
        catch (OperationCanceledException)
        {
            CloseProgressWindow(window);
            // 取消时磁盘上会留下写了一半的压缩包，直接删掉，避免用户拿到坏包。
            try
            {
                if (File.Exists(dialog.FileName)) File.Delete(dialog.FileName);
            }
            catch
            {
                // 文件被占用时留给用户手动删除
            }

            ShowToast("已取消压缩，未完成的压缩包已丢弃");
        }
        catch (Exception ex)
        {
            CloseProgressWindow(window);
            ShowToast("压缩失败：" + ex.Message);
            DesktopService.PlayErrorSound();
        }
    }

    public async void ExtractItem(FenceItemModel item, bool chooseFolder)
    {
        if (!File.Exists(item.Path) || !ArchiveService.IsArchive(item.Path))
        {
            ShowToast("这个文件不是可解压的压缩包");
            return;
        }

        var parent = Path.GetDirectoryName(item.Path) ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var stem = ArchiveStem(item.Path);
        string destinationParent = parent;

        if (chooseFolder)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择解压到哪个文件夹",
                InitialDirectory = parent,
            };
            if (dialog.ShowDialog(this) != true) return;
            destinationParent = dialog.FolderName;
        }

        Directory.CreateDirectory(destinationParent);
        var destination = Path.Combine(destinationParent, SafeFolderName(stem));

        using var cancellation = new CancellationTokenSource();
        var window = new ArchiveProgressWindow("正在解压", Path.GetFileName(item.Path));
        window.CancelRequested += (_, _) => cancellation.Cancel();
        window.Show();

        var options = new ArchiveExtractOptions
        {
            Progress = window.Progress,
            Cancellation = cancellation.Token,
            ResolveConflict = conflict => AskArchiveConflict(conflict),
        };

        try
        {
            await ArchiveService.ExtractAsync(item.Path, destination, options);
            CloseProgressWindow(window);
            ShowToast("已解压到 " + Path.GetFileName(destination));
            DesktopService.OpenDirectory(destination);
        }
        catch (OperationCanceledException)
        {
            CloseProgressWindow(window);
            ShowToast("已取消解压，已经解出的文件会保留");
        }
        catch (Exception ex)
        {
            CloseProgressWindow(window);
            ShowToast("解压失败：" + ex.Message);
            DesktopService.PlayErrorSound();
        }
    }

    private static void CloseProgressWindow(ArchiveProgressWindow window)
    {
        window.Finish();
        window.Close();
    }

    /// <summary>解压线程遇到同名文件时切回 UI 线程询问用户。</summary>
    private ArchiveConflictAnswer AskArchiveConflict(ArchiveConflict conflict)
    {
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(() => AskArchiveConflict(conflict));
        return ArchiveConflictWindow.Ask(conflict);
    }

    public void OpenWithItem(FenceItemModel item)
    {
        if (!DesktopService.OpenWith(item.Path, out var error))
        {
            ShowToast("无法打开“打开方式”：" + error);
        }
    }

    private static string ArchiveStem(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var suffix in new[] { ".tar.gz", ".tar.bz2", ".tar.xz" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return name[..^suffix.Length];
            }
        }
        return Path.GetFileNameWithoutExtension(name);
    }

    private static string SafeFolderName(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return "解压文件";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = stem.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var name = new string(chars).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) ? "解压文件" : name;
    }

    public void ShowItemProperties(FenceItemModel item)
    {
        if (!DesktopService.ShowProperties(item.Path, out var error))
        {
            ShowToast("无法打开属性：" + error);
        }
    }

    private void RefreshAllFenceIcons(bool force = false)
    {
        foreach (var control in _fences.Values)
        {
            control.RefreshMissing();
            control.RefreshIcons(force);
        }
    }

    /// <summary>
    /// 图标缓存被重建（iconcache 刷新、优化工具替换、Explorer 重启）后重新取图标。
    /// 桌面图标由围栏自己绘制，进程里缓存的旧位图会变成白方块，只能靠重新请求恢复。
    /// </summary>
    private void HandleIconCacheChanged(string reason)
    {
        if (_isClosing) return;

        var now = DateTime.UtcNow;
        if ((now - _lastIconCacheRefreshUtc).TotalSeconds < 8) return;
        _lastIconCacheRefreshUtc = now;

        try
        {
            IconService.InvalidateAll();
            RefreshAllFenceIcons(force: true);
            LogService.Info("图标缓存变化（" + reason + "），已重新读取围栏图标");
        }
        catch (Exception ex)
        {
            LogService.Error("图标缓存变化后刷新失败", ex);
        }
    }

    private void RefreshPortalViews()
    {
        foreach (var control in _fences.Values.Where(c => c.Model.IsPortal).ToList())
        {
            RefreshPortal(control);
        }
    }

    public void SortFence(FenceControl control, FenceSortMode mode)
    {
        control.Model.SortMode = mode;
        ApplySortOrder(control.Model, mode);
        SaveSoon();

        ShowToast(mode switch
        {
            FenceSortMode.Usage => "已按使用次数排序（常用在前）",
            FenceSortMode.Manual => "已保持当前顺序，不再自动排序",
            FenceSortMode.Type => "已按类型排序",
            FenceSortMode.Modified => "已按修改日期排序",
            _ => "已按名称排序",
        });
    }

    /// <summary>按指定方式排列围栏里的图标；Manual 不做任何调整。</summary>
    private void ApplySortOrder(FenceModel model, FenceSortMode mode)
    {
        if (mode == FenceSortMode.Manual) return;

        var ordered = UsageRanking.Order(model.Items, mode, DateTime.UtcNow);
        var changed = false;
        for (var i = 0; i < ordered.Count && i < model.Items.Count; i++)
        {
            if (ReferenceEquals(ordered[i], model.Items[i])) continue;
            changed = true;
            break;
        }

        if (!changed) return;

        model.Items.Clear();
        foreach (var item in ordered)
        {
            model.Items.Add(item);
        }
    }

    /// <summary>记录一次启动，用于"按使用次数"排序。</summary>
    private void RecordLaunch(FenceItemModel item)
    {
        UsageRanking.Record(item, DateTime.UtcNow);
        SaveSoon();

        // 如果围栏是按使用次数排序的，稍后重排一次；
        // 用定时器去抖，避免连续启动多个程序时反复重排。
        _usageSortTimer.Stop();
        _usageSortTimer.Start();
    }

    private static DateTime GetModifiedTime(FenceItemModel item)
    {
        try
        {
            return File.GetLastWriteTime(item.Path);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    public void ConfirmDeleteFence(FenceControl control)
    {
        var fence = control.Model;
        var message = fence.IsPortal
            ? $"删除「{fence.Title}」门户围栏？\n只会移除围栏，不会删除文件夹里的任何内容。"
            : $"删除「{fence.Title}」？\n围栏里的文件不会被删除。";
        var result = ConfirmWindow.Ask("删除围栏", message, "删除", "取消");
        EnsureInteractiveState();
        if (!result) return;

        RemoveFence(fence);
        SaveNow();
        ShowToast("围栏已删除");
    }

    private void RemoveFence(FenceModel fence)
    {
        StopPortal(fence.Id);
        if (_fences.Remove(fence.Id, out var control))
        {
            FenceCanvas.Children.Remove(control);
        }
        State.Fences.Remove(fence);
    }

    public void ChoosePortalFolder(FenceControl control)
    {
        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "选择要实时显示在围栏里的文件夹",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            SelectedPath = control.Model.FolderPath ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog() != WinForms.DialogResult.OK) return;

        control.Model.FolderPath = dialog.SelectedPath;
        control.Model.CategoryKey = null;
        LoadPortalItems(control.Model, notify: true);
        EnsurePortalWatcher(control.Model);
        control.RefreshVisualState();
        SaveSoon();
        ShowToast("文件夹门户已创建，内容会实时更新");
    }

    public void OpenPortalFolder(FenceControl control)
    {
        if (control.Model.FolderPath is { } folder) DesktopService.OpenDirectory(folder);
    }

    public void RefreshPortal(FenceControl control)
    {
        if (!control.Model.IsPortal) return;
        LoadPortalItems(control.Model, notify: true);
        control.RefreshVisualState();
    }

    public void UnlinkPortal(FenceControl control)
    {
        if (!control.Model.IsPortal) return;
        StopPortal(control.Model.Id);
        control.Model.FolderPath = null;
        foreach (var item in control.Model.Items)
        {
            item.IsPortalItem = false;
        }
        control.Model.CategoryKey = null;
        control.RefreshVisualState();
        SaveSoon();
        ShowToast("已转为普通围栏");
    }

    private void LoadPortalItems(FenceModel fence, bool notify)
    {
        if (string.IsNullOrWhiteSpace(fence.FolderPath)) return;
        var folder = fence.FolderPath;
        if (!Directory.Exists(folder))
        {
            fence.Items.Clear();
            fence.RaiseCountChanged();
            if (notify) ShowToast("文件夹不存在或无法访问");
            return;
        }

        try
        {
            var entries = Directory.EnumerateFileSystemEntries(folder)
                .Where(IsVisibleEntry)
                .Select(path => new
                {
                    Path = path,
                    IsDirectory = Directory.Exists(path),
                    Name = Path.GetFileName(path),
                })
                .OrderByDescending(x => x.IsDirectory)
                .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(400)
                .ToList();

            fence.Items.Clear();
            foreach (var entry in entries)
            {
                fence.Items.Add(new FenceItemModel(entry.Path, portalItem: true));
            }
            fence.RaiseCountChanged();
        }
        catch (Exception ex)
        {
            LogService.Error("读取门户文件夹失败: " + folder, ex);
            if (notify) ShowToast("读取文件夹失败：" + ex.Message);
        }
    }

    private static bool IsVisibleEntry(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.StartsWith("~$", StringComparison.Ordinal)) return false;
            var attrs = File.GetAttributes(path);
            return !attrs.HasFlag(FileAttributes.Hidden) && !attrs.HasFlag(FileAttributes.System);
        }
        catch
        {
            return false;
        }
    }

    private void EnsurePortalWatcher(FenceModel fence)
    {
        StopPortal(fence.Id);
        if (!fence.IsPortal || string.IsNullOrWhiteSpace(fence.FolderPath) || !Directory.Exists(fence.FolderPath))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(fence.FolderPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };

            FileSystemEventHandler handler = (_, _) => Dispatcher.BeginInvoke(new Action(() => SchedulePortalRefresh(fence)));
            watcher.Created += handler;
            watcher.Deleted += handler;
            watcher.Changed += handler;
            watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(new Action(() => SchedulePortalRefresh(fence)));
            watcher.Error += (_, args) => LogService.Error("门户监视失败: " + fence.FolderPath, args.GetException());
            _portalWatchers[fence.Id] = watcher;
        }
        catch (Exception ex)
        {
            LogService.Error("创建门户监视失败: " + fence.FolderPath, ex);
        }
    }

    private void SchedulePortalRefresh(FenceModel fence)
    {
        if (_isClosing) return;
        if (!_portalTimers.TryGetValue(fence.Id, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_isClosing) return;
                if (_fences.TryGetValue(fence.Id, out var control))
                {
                    LoadPortalItems(fence, notify: false);
                    control.RefreshVisualState();
                }
            };
            _portalTimers[fence.Id] = timer;
        }

        timer.Stop();
        timer.Start();
    }

    private void StopPortal(string fenceId)
    {
        if (_portalWatchers.Remove(fenceId, out var watcher))
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        if (_portalTimers.Remove(fenceId, out var timer))
        {
            timer.Stop();
        }
    }

    private void SetupDesktopWatchers()
    {
        foreach (var directory in DesktopService.DesktopDirectories())
        {
            try
            {
                var watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true,
                };
                FileSystemEventHandler handler = (_, _) => ScheduleDesktopScan();
                watcher.Created += handler;
                watcher.Deleted += handler;
                watcher.Changed += handler;
                watcher.Renamed += (_, _) => ScheduleDesktopScan();
                watcher.Error += (_, args) => LogService.Error("桌面监视失败: " + directory, args.GetException());
                _desktopWatchers.Add(watcher);
            }
            catch (Exception ex)
            {
                LogService.Error("创建桌面监视失败: " + directory, ex);
            }
        }
    }

    private void ScheduleDesktopScan()
    {
        if (_isClosing || !_initialized) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _desktopScanTimer.Stop();
            _desktopScanTimer.Start();
        }));
    }

    private void HandleDesktopDoubleClick(Point screenPoint)
    {
        if (_isClosing || _originalDesktopMode || !State.Settings.DoubleClickHide) return;
        if (!IsDesktopOrSelfForeground()) return;
        if (IsPointOnFenceOrDock(screenPoint)) return;
        ToggleFences();
    }

    private void HandleShowDesktopClicked()
    {
        if (_isClosing || _originalDesktopMode) return;
        _showDesktopGuardUntil = DateTime.UtcNow.AddSeconds(2.5);
        _ = RestoreAfterShowDesktopAsync();
    }

    private async Task RestoreAfterShowDesktopAsync()
    {
        // Windows 的“显示桌面”可能会把顶层窗口最小化甚至隐藏；围栏本身要保持显示。
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(120);
            if (_isClosing || _originalDesktopMode) return;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (!IsVisible) Show();
            if (!_fencesHidden)
            {
                FenceCanvas.Visibility = Visibility.Visible;
                FenceCanvas.IsHitTestVisible = true;
                Dock.Visibility = State.Settings.ShowDock ? Visibility.Visible : Visibility.Collapsed;
                UpdateSystemIconsVisibility();
            }
            EnsureAboveDesktop();
        }
    }

    private void EnsureAboveDesktop()
    {
        if (_hwnd == IntPtr.Zero || _isClosing) return;

        if (!NativeMethods.IsWindowVisible(_hwnd))
        {
            NativeMethods.ShowWindow(_hwnd, 5);
        }

        if (_desktopLayerMode)
        {
            PlaceAboveDesktopHost();
            return;
        }

        if (_desktopAttached)
        {
            EnsureDesktopHost();
        }

        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOP, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER |
            NativeMethods.SWP_SHOWWINDOW);
    }

    private void EnsureDesktopHost()
    {
        if (_hwnd == IntPtr.Zero || _isClosing || _desktopLayerMode) return;

        var defView = NativeMethods.GetDesktopListView();
        if (defView == IntPtr.Zero) return;
        var host = NativeMethods.GetParent(defView);
        if (host == IntPtr.Zero || !NativeMethods.IsWindow(host)) return;

        var currentParent = NativeMethods.GetParent(_hwnd);
        if (currentParent == host) return;

        // Explorer 在“显示桌面”、切换桌面等操作后会重建 WorkerW。
        // 原宿主销毁后围栏会变成不可点击的孤儿子窗口，必须重新挂载。
        LogService.Info("桌面宿主变化，重新挂载: " + currentParent + " -> " + host);
        AttachToDesktop();
    }

    private void CheckDesktopSurfaceRefresh()
    {
        var now = DateTime.UtcNow;
        var gap = now - _lastGuardTick;
        _lastGuardTick = now;

        var foreground = NativeMethods.GetForegroundWindow();
        var previousForeground = _lastForegroundWindow;
        _lastForegroundWindow = foreground;

        var wasDesktop = previousForeground == _hwnd || NativeMethods.IsDesktopWindow(previousForeground);
        var desktopVisible = foreground == _hwnd || NativeMethods.IsDesktopWindow(foreground);
        var enteredDesktop = desktopVisible && !wasDesktop;
        var uiWasStalled = gap > TimeSpan.FromSeconds(2);
        if (!enteredDesktop && !(desktopVisible && uiWasStalled)) return;
        if (now - _lastDesktopRefreshUtc < TimeSpan.FromSeconds(10)) return;

        _lastDesktopRefreshUtc = now;
        LogService.Info(uiWasStalled
            ? "检测到界面短暂停顿，刷新桌面壁纸"
            : "检测到桌面重新成为前台，刷新桌面壁纸");
        _ = RefreshDesktopSurfaceAsync();
        _ = CheckRecycleBinIconAsync();
    }

    private async Task RefreshDesktopSurfaceAsync()
    {
        await Task.Run(() => DesktopService.RefreshDesktopSurface(out _));
        if (_isClosing) return;
        InvalidateVisual();
        FenceCanvas.InvalidateVisual();
    }

    private void EnsureInteractiveState()
    {
        Mouse.Capture(null);
        EnsureAboveDesktop();
    }

    private void PrepareMouseClick(Point screenPoint)
    {
        if (_isClosing || !ShouldPrepareMouseClick(screenPoint)) return;

        if (!IsEnabled)
        {
            Mouse.Capture(null);
        }

        EnsureAboveDesktop();

        if (IsEnabled) return;
        var modalOpen = Application.Current.Windows.OfType<Window>().Any(w =>
            w != this && w.IsVisible && (w is ConfirmWindow || w is InputDialog));
        if (!modalOpen)
        {
            LogService.Info("鼠标点击前恢复主窗口交互状态");
            IsEnabled = true;
        }
    }

    private bool ShouldPrepareMouseClick(Point screenPoint)
    {
        try
        {
            var hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT(
                (int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y)));
            if (hwnd == IntPtr.Zero) return false;

            NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == (uint)Environment.ProcessId)
            {
                // 围栏本身已经是最上层且可用时，不要在点击前做任何 z-order/捕获操作。
                // 只有窗口被禁用时才需要恢复；右键菜单等弹窗一律跳过。
                return hwnd == _hwnd && !IsEnabled;
            }

            var root = NativeMethods.GetAncestor(hwnd, 2);
            return NativeMethods.IsDesktopWindow(hwnd) ||
                   (root != IntPtr.Zero && NativeMethods.IsDesktopWindow(root));
        }
        catch
        {
            return false;
        }
    }

    private bool IsDesktopOrSelfForeground()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        return foreground == _hwnd || NativeMethods.IsDesktopWindow(foreground);
    }

    private bool IsPointOnFenceOrDock(Point screenPoint)
    {
        try
        {
            var point = PointFromScreen(screenPoint);
            return IsPointOnFenceOrDockLocal(point);
        }
        catch
        {
            return false;
        }
    }

    private bool IsPointOnFenceOrDockLocal(Point point)
    {
        if (_originalDesktopMode)
        {
            if (Dock.Visibility != Visibility.Visible) return false;
            var dockTopLeft = Dock.TranslatePoint(new Point(0, 0), this);
            return new Rect(dockTopLeft.X, dockTopLeft.Y, Dock.ActualWidth, Dock.ActualHeight)
                .Contains(point);
        }

        foreach (var control in _fences.Values)
        {
            if (control.Visibility != Visibility.Visible) continue;
            var topLeft = control.TranslatePoint(new Point(0, 0), this);
            var rect = new Rect(topLeft.X, topLeft.Y, control.ActualWidth, control.ActualHeight);
            if (rect.Contains(point)) return true;
        }

        if (_musicIsland is not null && _musicIsland.Visibility == Visibility.Visible)
        {
            var topLeft = _musicIsland.TranslatePoint(new Point(0, 0), this);
            if (new Rect(topLeft.X, topLeft.Y, _musicIsland.ActualWidth, _musicIsland.ActualHeight)
                .Contains(point)) return true;
        }

        if (Dock.Visibility == Visibility.Visible)
        {
            var topLeft = Dock.TranslatePoint(new Point(0, 0), this);
            if (new Rect(topLeft.X, topLeft.Y, Dock.ActualWidth, Dock.ActualHeight).Contains(point)) return true;
        }

        if (SystemIconsPanel.Visibility == Visibility.Visible)
        {
            var topLeft = SystemIconsPanel.TranslatePoint(new Point(0, 0), this);
            if (new Rect(topLeft.X, topLeft.Y, SystemIconsPanel.ActualWidth, SystemIconsPanel.ActualHeight)
                .Contains(point)) return true;
        }

        return false;
    }

    private bool IsInteractivePoint(Point point)
    {
        if (!_initialized || _fencesHidden) return false;
        return IsPointOnFenceOrDockLocal(point);
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var position = e.GetPosition(this);
        if (IsPointOnFenceOrDockLocal(position)) return;
        ShowDesktopMenu();
        e.Handled = true;
    }

    private void ShowDesktopMenu()
    {
        var menu = new ContextMenu();
        AddMenu(menu, "新建围栏", CreateNewFence);
        AddMenu(menu, "整理桌面", OrganizeDesktop);
        AddMenu(menu, "搜索围栏    Ctrl+Alt+F", OpenSearch);
        menu.Items.Add(new Separator());
        AddMenu(menu, "设置", OpenSettings);
        AddMenu(menu, _fencesHidden ? "显示围栏" : "隐藏围栏", () => ToggleFences());
        menu.Items.Add(BuildIdleHideMenu());
        AddMenu(menu, State.Settings.HideDesktopIcons ? "显示系统桌面图标" : "隐藏系统桌面图标",
            () => _ = SetDesktopIconsVisibilityAsync(!State.Settings.HideDesktopIcons));
        menu.Items.Add(new Separator());
        AddMenu(menu, "退出 FenceDesk", ExitApp);

        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static MenuItem AddMenu(ItemsControl parent, string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        parent.Items.Add(item);
        return item;
    }

    private void AttachToDesktop()
    {
        try
        {
            var defView = NativeMethods.GetDesktopListView();
            var host = defView != IntPtr.Zero
                ? NativeMethods.GetParent(defView)
                : NativeMethods.FindWindow("Progman", null);
            if (host == IntPtr.Zero)
            {
                LogService.Info("桌面挂载跳过：未找到 Progman/WorkerW");
                return;
            }

            // Windows 11 的 Progman 带 WS_EX_NOREDIRECTIONBITMAP，没有 DWM 重定向表面，
            // SetParent 进去的子窗口永远不会被合成（Win32 里“可见”，屏幕上是空白）。
            // 这种情况下改用桌面层模式：窗口保持顶层，靠 z 序停在桌面之上、应用窗口之下。
            if (!NativeMethods.HasRedirectionSurface(host))
            {
                AttachAsDesktopLayer(host);
                return;
            }

            var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
            style |= NativeMethods.WS_CHILD;
            style &= ~NativeMethods.WS_POPUP;
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

            var previous = NativeMethods.SetParent(_hwnd, host);
            if (previous == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            {
                LogService.Error("桌面挂载失败: Win32=" + Marshal.GetLastWin32Error());
                return;
            }

            _desktopLayerMode = false;
            _desktopHost = host;
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOP, 0, 0,
                (int)Width, (int)Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW |
                NativeMethods.SWP_FRAMECHANGED);
            _desktopAttached = true;
            LogService.Info("已挂载到桌面窗口: " + host);
        }
        catch (Exception ex)
        {
            LogService.Error("桌面挂载异常", ex);
        }
    }

    /// <summary>
    /// 桌面层模式：窗口仍是普通顶层窗口，只把自己插到桌面窗口（Progman）正上方。
    /// 这样围栏盖住壁纸、又被所有应用窗口盖住；不能再用 SetParent，
    /// 因为 Win11 的 Progman 没有重定向表面，子窗口不会被绘制。
    /// </summary>
    private void AttachAsDesktopLayer(IntPtr host)
    {
        var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        if ((style & NativeMethods.WS_CHILD) != 0)
        {
            style &= ~NativeMethods.WS_CHILD;
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));
        }

        _desktopLayerMode = true;
        _desktopHost = host;
        _desktopAttached = true;

        NativeMethods.ShowWindow(_hwnd, 5);
        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero,
            (int)WorkAreaRect.Left, (int)WorkAreaRect.Top,
            (int)WorkAreaRect.Width, (int)WorkAreaRect.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER |
            NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
        PlaceAboveDesktopHost();
        LogService.Info("桌面层模式（Progman 无重定向表面）：窗口置于桌面窗口上方 " + host);
    }

    /// <summary>
    /// 找到桌面宿主窗口。Explorer 重启后句柄会失效，而且部分系统上
    /// FindWindow("Progman") 会返回 0（但窗口其实还在），所以这里按
    /// Progman → 枚举 Progman → WorkerW → 桌面窗口 逐级兜底。
    /// </summary>
    private static IntPtr ResolveDesktopHost(IntPtr fallback)
    {
        if (fallback != IntPtr.Zero && NativeMethods.IsWindow(fallback)) return fallback;

        var progman = NativeMethods.FindWindow("Progman", null);
        if (progman != IntPtr.Zero) return progman;

        var found = IntPtr.Zero;
        NativeMethods.EnumWindows((handle, _) =>
        {
            var name = NativeMethods.ClassNameOf(handle);
            if (string.Equals(name, "Progman", StringComparison.OrdinalIgnoreCase))
            {
                found = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        if (found != IntPtr.Zero) return found;

        var worker = NativeMethods.FindWindow("WorkerW", null);
        if (worker != IntPtr.Zero) return worker;

        return NativeMethods.GetDesktopWindow();
    }

    /// <summary>
    /// 桌面层模式下维护 z 序：把自己插到“桌面窗口正上方那个窗口”的下面，
    /// 也就是紧贴桌面窗口之上、所有应用窗口之下。
    /// </summary>
    private void PlaceAboveDesktopHost()
    {
        if (_hwnd == IntPtr.Zero || _isClosing || !_desktopLayerMode) return;

        var host = ResolveDesktopHost(_desktopHost);
        if (host == IntPtr.Zero) return;
        if (_desktopHost != IntPtr.Zero && host != _desktopHost)
        {
            // 桌面宿主换了 = Explorer 重启过，图标缓存和图标索引都可能重建。
            LogService.Info("桌面宿主变化，重新读取图标");
            _iconCacheWatcher?.Trigger();
        }

        _desktopHost = host;

        var above = NativeMethods.GetWindow(host, NativeMethods.GW_HWNDPREV);
        // above 为空说明桌面窗口已经在 z 序最底部，没有可以插队的目标；
        // above 就是自己说明已经停在对的位置，无需重复设置。
        if (above == IntPtr.Zero || above == _hwnd) return;

        NativeMethods.SetWindowPos(_hwnd, above, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
    }

    private void KeepAtBottom()
    {
        if (_hwnd == IntPtr.Zero || _isClosing) return;

        if (_desktopLayerMode)
        {
            // 桌面层模式：不沉底（沉底会跑到 Progman 后面看不见），
            // 只把自己压回桌面窗口正上方。
            PlaceAboveDesktopHost();
            return;
        }

        if (_desktopAttached)
        {
            EnsureAboveDesktop();
            return;
        }

        // 桌面成为前台时不要把围栏沉到桌面下面，否则“显示桌面”后围栏会看不到。
        if (NativeMethods.IsDesktopWindow(NativeMethods.GetForegroundWindow()))
        {
            return;
        }

        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WM_MOUSEACTIVATE:
                // 桌面层模式下窗口是顶层窗口，一旦被激活就会跳到应用窗口上面，
                // 所以点击围栏同样不激活，保持“不抢前台、不闪烁”。
                if ((_desktopLayerMode || !_desktopAttached) && !_allowActivation)
                {
                    handled = true;
                    return new IntPtr(NativeMethods.MA_NOACTIVATE);
                }
                break;
            case NativeMethods.WM_NCHITTEST:
            {
                if (TryGetScreenPoint(lParam, out var screenPoint))
                {
                    try
                    {
                        var point = PointFromScreen(screenPoint);
                        if (!IsInteractivePoint(point))
                        {
                            DiagHitTest("transparent", screenPoint, point);
                            handled = true;
                            return new IntPtr(NativeMethods.HTTRANSPARENT);
                        }

                        DiagHitTest("client", screenPoint, point);
                    }
                    catch
                    {
                        // ignore
                    }
                }
                break;
            }
            case 0x020A: // WM_MOUSEWHEEL
                // 桌面层模式下窗口几乎从不被激活，WPF 对非激活窗口的滚轮分发并不可靠：
                // 消息能到窗口，但 ScrollViewer 经常收不到。这里直接滚动鼠标下的滚动区，
                // 让围栏在没被激活时也能用滚轮。
                if (TryScrollUnderCursor(wParam))
                {
                    handled = true;
                }
                break;
            case 0x0201: // WM_LBUTTONDOWN
                DiagMouse($"LBUTTONDOWN client={ClientPoint(lParam)} hidden={_fencesHidden} canvasHit={FenceCanvas.IsHitTestVisible} canvasOpacity={FenceCanvas.Opacity:0.##} canvasVis={FenceCanvas.Visibility}");
                break;
            case 0x0204: // WM_RBUTTONDOWN
                DiagMouse($"RBUTTONDOWN client={ClientPoint(lParam)} hidden={_fencesHidden} canvasHit={FenceCanvas.IsHitTestVisible} canvasOpacity={FenceCanvas.Opacity:0.##} canvasVis={FenceCanvas.Visibility}");
                break;
            case NativeMethods.WM_HOTKEY:
            {
                var id = wParam.ToInt32();
                if (id == HotkeySearch)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(OpenSearch));
                }
                else if (id == HotkeyToggle)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(() => ToggleFences()));
                }
                break;
            }
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x001A: // WM_SETTINGCHANGE
                Dispatcher.BeginInvoke(new Action(UpdateWorkArea), DispatcherPriority.Background);
                break;
        }

        return IntPtr.Zero;
    }

    /// <summary>把精灵限制在画布可见范围内（换分辨率、改任务栏高度后）。</summary>
    private void ClampIslandToCanvas()
    {
        if (_musicIsland is null) return;
        var width = FenceCanvas.ActualWidth;
        var height = FenceCanvas.ActualHeight;
        if (width <= 1 || height <= 1) return;

        var left = Canvas.GetLeft(_musicIsland);
        var top = Canvas.GetTop(_musicIsland);
        if (double.IsNaN(left) || double.IsNaN(top)) return;

        Canvas.SetLeft(_musicIsland, Math.Clamp(left, 0, Math.Max(0, width - _musicIsland.Width)));
        Canvas.SetTop(_musicIsland, Math.Clamp(top, 0, Math.Max(0, height - _musicIsland.Height)));
    }

    /// <summary>把桌面精灵的位置存进设置。</summary>
    private void SaveIslandPosition()
    {
        if (_musicIsland is null) return;
        var left = Canvas.GetLeft(_musicIsland);
        var top = Canvas.GetTop(_musicIsland);
        if (double.IsNaN(left) || double.IsNaN(top)) return;

        State.Settings.MusicIslandX = left;
        State.Settings.MusicIslandY = top;
        SaveSoon();
    }

    private double IslandLeft()
        => _musicIsland is null ? double.NaN : Canvas.GetLeft(_musicIsland);

    /// <summary>
    /// 把 WM_MOUSEWHEEL 直接作用到鼠标下方的滚动区域。
    /// 桌面层模式下窗口不被激活，WPF 的滚轮分发在部分系统上会丢事件，
    /// 这里不依赖激活状态，自己找鼠标下的 ScrollViewer 滚动。
    /// </summary>
    private bool TryScrollUnderCursor(IntPtr wParam)
    {
        var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
        if (delta == 0) return false;
        if (!NativeMethods.GetCursorPos(out var cursor)) return false;

        try
        {
            var point = PointFromScreen(new Point(cursor.X, cursor.Y));
            if (!IsInteractivePoint(point)) return false;

            var scroll = FindScrollAncestor(InputHitTest(point) as DependencyObject);
            if (scroll is null || scroll.ScrollableHeight <= 0) return false;

            var lines = SystemParameters.WheelScrollLines;
            var step = lines > 0 ? lines * 52.0 : 52.0;
            var target = scroll.VerticalOffset - Math.Sign(delta) * step;
            scroll.ScrollToVerticalOffset(Math.Clamp(target, 0, scroll.ScrollableHeight));
            DiagMouse($"WHEEL scrolled to {scroll.VerticalOffset:0}/{scroll.ScrollableHeight:0} delta={delta}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ScrollViewer? FindScrollAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ScrollViewer viewer) return viewer;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    private static bool TryGetScreenPoint(IntPtr lParam, out Point point)
    {
        var value = lParam.ToInt64();
        var x = unchecked((short)(value & 0xFFFF));
        var y = unchecked((short)((value >> 16) & 0xFFFF));
        point = new Point(x, y);
        return true;
    }

    private static bool DiagEnabled { get; } =
        Environment.GetEnvironmentVariable("FENCEDESK_DIAG") == "1";

    private static int _diagLines;
    private string? _lastHitTestDiag;
    private DateTime _lastHitTestDiagUtc;

    private void DiagMouse(string message)
    {
        if (!DiagEnabled || _diagLines > 600) return;
        _diagLines++;
        LogService.Info("[diag] " + message);
    }

    /// <summary>只在命中结果或状态发生变化时记一行，避免每次鼠标移动都写日志。</summary>
    private void DiagHitTest(string result, Point screenPoint, Point dipPoint)
    {
        if (!DiagEnabled || _diagLines > 600) return;
        var line = $"{result} screen={screenPoint} dip={dipPoint} hidden={_fencesHidden} init={_initialized} " +
                   $"canvasVis={FenceCanvas.Visibility} canvasHit={FenceCanvas.IsHitTestVisible} " +
                   $"canvasOpacity={FenceCanvas.Opacity:0.##} original={_originalDesktopMode} " +
                   $"islandL={IslandLeft():0} fences={_fences.Count}";
        if (line == _lastHitTestDiag) return;
        if ((DateTime.UtcNow - _lastHitTestDiagUtc).TotalMilliseconds < 250) return;
        _lastHitTestDiag = line;
        _lastHitTestDiagUtc = DateTime.UtcNow;
        _diagLines++;
        LogService.Info("[diag] NCHITTEST " + line);
    }

    private static Point ClientPoint(IntPtr lParam)
    {
        var value = lParam.ToInt64();
        return new Point(unchecked((short)(value & 0xFFFF)), unchecked((short)((value >> 16) & 0xFFFF)));
    }

    private void UpdateWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (area.Equals(WorkAreaRect)) return;

        WorkAreaRect = area;
        Left = area.Left;
        Top = area.Top;
        Width = area.Width;
        Height = area.Height;

        foreach (var fence in State.Fences)
        {
            LayoutService.ClampFence(fence, area);
            if (_fences.TryGetValue(fence.Id, out var control))
            {
                Canvas.SetLeft(control, fence.X);
                Canvas.SetTop(control, fence.Y);
                control.Width = Math.Min(fence.Width, Math.Max(250, area.Width - 24));
                if (!fence.Collapsed) control.Height = Math.Min(fence.Height, Math.Max(150, area.Height - 40));
            }
        }

        KeepAtBottom();
        SaveSoon();
    }

    public async Task<bool> SetDesktopIconsVisibilityAsync(bool hidden)
    {
        return await ApplyDesktopIconStateAsync(hidden, takeOwnership: hidden, notify: true);
    }

    private async Task InitializeDesktopIconsAsync()
    {
        await Task.Delay(250);
        if (_isClosing) return;

        var wantHidden = State.Settings.HideDesktopIcons || State.Settings.MinimalMode;

        if (DesktopService.AreDesktopIconsHidden())
        {
            if (wantHidden)
            {
                // 已经处于隐藏状态且用户希望隐藏：直接接管，不要再“恢复→隐藏”，
                // 否则每次开机围栏启动前都会先闪出凌乱的原生桌面。
                DesktopService.AdoptOwnershipIfHidden();
                State.Settings.OwnsHiddenIcons = true;
                SaveSoon();
                LogService.Info("桌面图标已处于隐藏状态，直接由 FenceDesk 接管（无闪烁）");
            }
            else
            {
                // 用户关闭了隐藏图标设置：才恢复可见。
                LogService.Info("启动恢复桌面图标可见状态");
                await Task.Run(() => DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 1800));
                State.Settings.OwnsHiddenIcons = false;
                SaveSoon();
            }
        }

        if (wantHidden)
        {
            if (DesktopService.AreDesktopIconsHidden())
            {
                if (State.Settings.OwnsHiddenIcons)
                {
                    DesktopService.AdoptOwnershipIfHidden();
                    SaveSoon();
                }
            }
            else
            {
                await ApplyDesktopIconStateAsync(true, takeOwnership: true, notify: false);
            }
        }
        else if (State.Settings.OwnsHiddenIcons)
        {
            await ApplyDesktopIconStateAsync(false, takeOwnership: false, notify: false);
        }

        // 图标隐藏时必须有看门狗：即使走的是"直接接管已隐藏图标"的快速路径，
        // 也要补上看门狗，否则主进程被强杀后没人恢复桌面图标。
        if (wantHidden && DesktopService.AreDesktopIconsHidden())
        {
            StartIconWatchdog();
        }

        // 开机启动项必须指向当前这个 exe：升级到新目录、或旧版本遗留了别的路径时，
        // 这里自动改写，否则下次登录会去启动一个已经不存在的程序（桌面就空了）。
        if (State.Settings.HideDesktopIcons || State.Settings.LaunchAtLogin)
        {
            if (!SetAutoStart(true, out var autoStartError))
            {
                LogService.Info("启动时刷新开机启动失败：" + autoStartError);
            }
        }
    }

    private async Task<bool> ApplyDesktopIconStateAsync(bool hidden, bool takeOwnership, bool notify)
    {
        await _desktopIconLock.WaitAsync();
        try
        {
            var ok = await Task.Run(() => DesktopService.SetDesktopIconsHidden(hidden, takeOwnership, 1800));
            if (ok)
            {
                State.Settings.HideDesktopIcons = hidden;
                State.Settings.OwnsHiddenIcons = DesktopService.OwnsHiddenIcons;
                UpdateSystemIconsVisibility();
                SaveSoon();

                if (hidden)
                {
                    // 图标一旦隐藏，就必须保证重启后还有程序把围栏画出来，
                    // 否则一次强杀或直接重启就会留下一个全空的桌面。
                    // 每次都刷新开机启动项：既能补齐丢失的注册项，
                    // 也能在程序换目录（例如升级到新版本目录）后把路径改对。
                    var wasEnabled = State.Settings.LaunchAtLogin;
                    if (!SetAutoStart(true, out var autoStartError))
                    {
                        LogService.Error("无法开启开机启动，回滚为显示桌面图标：" + autoStartError);
                        await Task.Run(() => DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 1800));
                        State.Settings.HideDesktopIcons = false;
                        State.Settings.OwnsHiddenIcons = false;
                        SaveSoon();
                        UpdateSystemIconsVisibility();
                        ShowToast("无法开启开机启动，已保留系统桌面图标，避免重启后桌面空白");
                        return false;
                    }

                    if (!wasEnabled)
                    {
                        LogService.Info("已自动开启开机启动，保证隐藏图标后重启仍能看到桌面");
                    }

                    StartIconWatchdog();
                }

                if (notify)
                {
                    ShowToast(hidden ? "已隐藏系统桌面图标" : "已显示系统桌面图标");
                }
            }
            else if (notify)
            {
                ShowToast("切换桌面图标失败，请稍后重试");
            }

            return ok;
        }
        catch (Exception ex)
        {
            LogService.Error("切换桌面图标异常", ex);
            if (notify) ShowToast("切换桌面图标失败：" + ex.Message);
            return false;
        }
        finally
        {
            _desktopIconLock.Release();
        }
    }

    /// <summary>
    /// 隐藏桌面图标后启动一个看门狗进程。它只等主进程结束：
    /// 如果主进程是被强杀的（任务管理器、崩溃），退出清理不会执行，
    /// 图标就会一直藏着，由看门狗负责恢复。
    /// </summary>
    private void StartIconWatchdog()
    {
        if (_watchdogStarted) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--watchdog " + Environment.ProcessId,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            };

            if (Process.Start(startInfo) is { } watchdog)
            {
                _watchdogStarted = true;
                LogService.Info("已启动桌面图标看门狗 pid=" + watchdog.Id);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("启动桌面图标看门狗失败", ex);
        }
    }

    public bool SetAutoStart(bool enabled, out string? error)
    {
        if (!DesktopService.SetAutoStart(enabled, out error))
        {
            var directError = error;
            if (!DesktopService.TryElevateAutoStart(enabled, out var elevatedError))
            {
                error = (directError ?? "直接写入失败") + "；提权设置：" + elevatedError;
                ShowToast("设置开机启动失败：" + error);
                return false;
            }
        }

        State.Settings.LaunchAtLogin = enabled;
        SaveSoon();

        // 关掉开机启动后，隐藏的桌面图标就没有"下次启动来救场"的人了，
        // 直接恢复图标，避免重启后桌面空白。
        if (!enabled && State.Settings.HideDesktopIcons)
        {
            _ = ApplyDesktopIconStateAsync(false, takeOwnership: false, notify: false);
            ShowToast("已关闭开机启动，同时恢复系统桌面图标");
        }

        error = null;
        return true;
    }

    public void OpenStartupFolder() => DesktopService.OpenStartupFolder();

    public bool GenerateStartupShortcut(out string? path, out string? error)
        => DesktopService.GenerateStartupShortcut(out path, out error);

    public void ExportLayoutTo(string path)
    {
        try
        {
            _store.Export(State, path);
            ShowToast("布局已导出");
        }
        catch (Exception ex)
        {
            LogService.Error("导出布局失败", ex);
            ShowToast("导出失败：" + ex.Message);
        }
    }

    public async Task<bool> ImportLayoutAsync(string path)
    {
        try
        {
            var imported = _store.Import(path);
            var currentSettings = State.Settings;
            State.Fences = imported.Fences;
            State.IgnoredPaths = imported.IgnoredPaths;
            State.Settings = currentSettings;
            State.Settings.HasInitialized = true;
            foreach (var fence in State.Fences) LayoutService.ClampFence(fence, WorkAreaRect);
            RenderFences();
            SaveNow();
            ShowToast("布局已导入");
            await Task.CompletedTask;
            return true;
        }
        catch (Exception ex)
        {
            LogService.Error("导入布局失败", ex);
            ShowToast("导入失败：" + ex.Message);
            return false;
        }
    }

    public void ResetLayout()
    {
        var result = ConfirmWindow.Ask("重新扫描桌面",
            "重新扫描桌面并按类型重建所有围栏？\n当前围栏布局会被替换，桌面文件不会被移动或删除。", "重建", "取消");
        EnsureInteractiveState();
        if (!result) return;

        var fresh = LayoutService.CreateInitialState(WorkAreaRect,
            DesktopService.EnumerateDesktopItems(State.Settings.IncludeHiddenDesktopItems));
        var hiddenFences = State.Fences.Where(f => f.IsHidden).ToList();
        State.Fences = fresh.Fences;
        State.Fences.AddRange(hiddenFences);
        State.IgnoredPaths.Clear();
        State.Settings.HasInitialized = true;
        RenderFences();
        SaveNow();
        ShowToast("已重新整理桌面");
    }

    public void OpenDataFolder() => DesktopService.OpenDataDirectory();

    public void ClearIgnoredPaths()
    {
        State.IgnoredPaths.Clear();
        State.IgnoredPathStamps.Clear();
        SaveSoon();
        ShowToast("已恢复之前从围栏移除的项目，重新整理桌面即可再次收纳");
    }

    /// <summary>快捷方式 -> "目标程序|参数" 的缓存，避免每次都走 COM 解析。</summary>
    private readonly Dictionary<string, string> _appKeyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取快捷方式代表的应用标识（目标程序 + 参数）；不是快捷方式返回 null。</summary>
    private string? AppKeyOf(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (_appKeyCache.TryGetValue(path, out var cached)) return cached.Length == 0 ? null : cached;

        string? key = null;
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
            DesktopService.TryResolveShortcut(path, out var target, out var arguments) &&
            !string.IsNullOrWhiteSpace(target))
        {
            key = AppShortcut.MakeKey(target, arguments);
        }

        _appKeyCache[path] = key ?? string.Empty;
        return key;
    }

    /// <summary>
    /// 把"指向同一个程序、参数也相同"的多个快捷方式合并成一个显示。
    /// 只从围栏里移除多余的那几个（并记进忽略列表），**桌面上的文件一个都不删**。
    /// </summary>
    private bool MergeDuplicateApps()
    {
        if (State.Settings.SettingsMigrationVersion >= 7) return false;
        State.Settings.SettingsMigrationVersion = 7;

        var paths = State.Fences
            .Where(f => !f.IsHidden && !f.IsPortal)
            .SelectMany(f => f.Items)
            .Select(i => i.Path)
            .ToList();

        var groups = DuplicateAppFinder.Find(DuplicateAppFinder.Describe(paths));
        var removed = 0;
        foreach (var group in groups)
        {
            foreach (var extra in group.Extras)
            {
                var owner = State.Fences.FirstOrDefault(f =>
                    !f.IsPortal && f.Items.Any(i => string.Equals(i.Path, extra.Path, StringComparison.OrdinalIgnoreCase)));
                if (owner is null) continue;

                var item = owner.Items.First(i => string.Equals(i.Path, extra.Path, StringComparison.OrdinalIgnoreCase));
                owner.Items.Remove(item);
                IgnoreDesktopPath(extra.Path);
                removed++;
            }

            LogService.Info("重复应用：保留 " + group.Keeper.Path + "，隐藏 " +
                            string.Join(" / ", group.Extras.Select(e => e.Path)));
        }

        SaveSoon();
        if (removed > 0)
        {
            ShowToast($"已合并 {removed} 个重复的快捷方式（桌面文件未删除，可在设置里恢复）");
            LogService.Info($"重复应用合并：隐藏了 {removed} 个重复快捷方式");
        }

        return removed > 0;
    }

    /// <summary>把路径记进"已忽略"，同时记下它当时的文件时间。</summary>
    private void IgnoreDesktopPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!State.IgnoredPaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
        {
            State.IgnoredPaths.Add(path);
        }

        State.IgnoredPathStamps[path] = LastWriteOf(path);
    }

    private void ForgetIgnored(string path)
    {
        State.IgnoredPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        foreach (var key in State.IgnoredPathStamps.Keys
                     .Where(k => string.Equals(k, path, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            State.IgnoredPathStamps.Remove(key);
        }
    }

    /// <summary>忽略过的项目是否应该重新收纳：文件在"忽略之后"被改过/重建过。</summary>
    private bool ShouldReimportIgnored(DesktopItem item)
    {
        var current = LastWriteOf(item.Path);
        if (current == DateTime.MinValue) return false; // 文件已不存在，保持忽略

        if (State.IgnoredPathStamps.TryGetValue(item.Path, out var stamp))
        {
            return current > stamp;
        }

        // 旧版本留下的忽略项没有时间戳：以当前时间建档，之后文件再变就会重新收录。
        State.IgnoredPathStamps[item.Path] = current;
        SaveSoon();
        return false;
    }

    private static DateTime LastWriteOf(string path)
    {
        try
        {
            if (File.Exists(path)) return File.GetLastWriteTimeUtc(path);
            if (Directory.Exists(path)) return Directory.GetLastWriteTimeUtc(path);
        }
        catch
        {
            // ignore
        }

        return DateTime.MinValue;
    }

    private void DockAdd_Click(object sender, RoutedEventArgs e) => CreateNewFence();

    private void DockOrganize_Click(object sender, RoutedEventArgs e) => OrganizeDesktop();

    private void DockSearch_Click(object sender, RoutedEventArgs e) => OpenSearch();

    private void DockSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void DockHiddenVault_Click(object sender, RoutedEventArgs e) => OpenHiddenVault();

    private void DockHide_Click(object sender, RoutedEventArgs e)
    {
        if (_originalDesktopMode)
        {
            _ = ToggleOriginalDesktopAsync();
            return;
        }

        ToggleFences(false);
    }

    private async void DockOriginalDesktop_Click(object sender, RoutedEventArgs e)
    {
        await ToggleOriginalDesktopAsync();
    }

    private async Task ToggleOriginalDesktopAsync()
    {
        if (_isClosing || _originalDesktopBusy) return;
        _originalDesktopBusy = true;
        try
        {
            if (_originalDesktopMode)
            {
                await ExitOriginalDesktopAsync();
            }
            else
            {
                await EnterOriginalDesktopAsync();
            }
        }
        finally
        {
            _originalDesktopBusy = false;
        }
    }

    /// <summary>
    /// 兜底：FenceDesk 接管桌面图标期间，如果图标被外部恢复可见
    /// （资源管理器重启、"显示桌面图标"被点、重复启动的实例跑了启动自检等），
    /// 这里重新藏起来，避免围栏和系统图标同时出现在桌面上。
    /// </summary>
    private void ReconcileDesktopIcons()
    {
        if (_isClosing || !_initialized || _originalDesktopMode || _fencesHidden) return;
        if (!State.Settings.HideDesktopIcons || !State.Settings.OwnsHiddenIcons) return;
        if (_iconReconcileBusy) return;

        var now = DateTime.UtcNow;
        if ((now - _lastIconReconcileUtc).TotalSeconds < 6) return;
        _lastIconReconcileUtc = now;

        if (DesktopService.AreDesktopIconsHidden()) return;

        _iconReconcileBusy = true;
        _ = Task.Run(() =>
        {
            var ok = false;
            try
            {
                ok = DesktopService.SetDesktopIconsHidden(true, takeOwnership: false, 1800);
            }
            finally
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _iconReconcileBusy = false;
                    if (!ok) return;
                    State.Settings.OwnsHiddenIcons = true;
                    SaveSoon();
                    LogService.Info("[state] 桌面图标被外部恢复，已重新接管");
                }));
            }
        });
    }

    /// <summary>
    /// 兜底修复状态错位："隐藏围栏 / 返回原桌面 / 显示桌面" 都会直接改
    /// Visibility、IsHitTestVisible、Opacity，一旦某条路径漏改，就会出现
    /// "围栏看着在、鼠标点不动、滚轮也没反应"。这里每 650ms 对齐一次。
    /// </summary>
    /// <summary>
    /// 兜底：某个控件拖拽没正常收尾时，鼠标捕获会一直挂着，
    /// 结果是"整个桌面点不动、只有围栏精灵还能跟手"。
    /// 这里检测"持有捕获 + 左键已松开"超过 1.5 秒就强制释放。
    /// </summary>
    private void ReleaseStuckMouseCapture()
    {
        if (_isClosing || !_initialized) return;

        var captured = Mouse.Captured;
        if (captured is null)
        {
            _captureStuckSince = null;
            return;
        }

        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            _captureStuckSince = null;
            return;
        }

        _captureStuckSince ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - _captureStuckSince.Value).TotalMilliseconds < 1500) return;

        Mouse.Capture(null);
        _captureStuckSince = null;
        LogService.Info("[state] 自动释放卡住的鼠标捕获（" + captured.GetType().Name + "），避免整个桌面点不动");
    }

    /// <summary>
    /// 空闲自动隐藏：鼠标键盘停了一会儿就把围栏淡出，只留壁纸；
    /// 任何一次输入都会立刻淡回来。这样不用牺牲可读性去调透明度。
    /// </summary>
    /// <summary>
    /// 空闲自动隐藏：直接复用「隐藏围栏」（Ctrl+Alt+D 那一套），
    /// 所以隐藏范围和手动隐藏完全一致——围栏、右下角控制条、桌面精灵一起收起。
    /// 动一下鼠标或按键就再调一次「显示围栏」恢复。
    /// </summary>
    private void UpdateIdleHideState()
    {
        if (_isClosing || !_initialized) return;

        // 简约模式已经有干净桌面，不再自动隐藏必要图标和控制条
        if (_minimalMode)
        {
            if (_idleAutoHidden) RestoreFromIdleHide();
            return;
        }

        if (!State.Settings.IdleHideFences)
        {
            if (_idleAutoHidden) RestoreFromIdleHide();
            return;
        }

        if (_originalDesktopMode) return;
        if (Mouse.Captured is not null) return;

        // 我们自己的对话框（设置、重命名、密码框…）处于激活状态时不隐藏。
        // 不能用 GetForegroundWindow() == 主窗口 判断：主窗口就是桌面层窗口，
        // 点一下桌面它就成了前台，那样永远不会自动隐藏。
        var hasActiveDialog = Application.Current is { } app &&
                              app.Windows.OfType<Window>().Any(w =>
                                  !ReferenceEquals(w, this) && w.IsVisible && w.IsActive);
        if (hasActiveDialog) return;

        var idle = NativeMethods.GetIdleTime();
        var threshold = Math.Max(3, State.Settings.IdleHideSeconds);

        // 启动时系统最后输入可能是很久以前（开机/登录留下的空闲），
        // 如果直接拿来判断，围栏一启动就会被判为空闲而自动隐藏。
        // 只有检测到"启动之后的真实输入"（空闲时间小于启动后经过的时间）才开始计时。
        if (!_idleHideArmed)
        {
            var uptime = DateTime.UtcNow - _appStartedUtc;
            if (idle < uptime - TimeSpan.FromMilliseconds(500))
            {
                _idleHideArmed = true;
            }
            else
            {
                return;
            }
        }

        if ((DateTime.UtcNow - _lastIdleDiagUtc).TotalSeconds >= 5)
        {
            _lastIdleDiagUtc = DateTime.UtcNow;
            DiagMouse($"IDLE idle={idle.TotalSeconds:0.0}s threshold={threshold} " +
                      $"fencesHidden={_fencesHidden} auto={_idleAutoHidden}");
        }

        if (!_fencesHidden)
        {
            if (idle.TotalSeconds < threshold) return;
            _idleAutoHidden = true;
            ToggleFences(false, fromIdle: true);
            LogService.Info($"空闲 {threshold} 秒，自动隐藏围栏");
        }
        else if (_idleAutoHidden && idle.TotalSeconds < 0.8)
        {
            RestoreFromIdleHide();
        }
    }

    /// <summary>用户一有输入就把空闲隐藏的围栏收回来（复用「显示围栏」）。</summary>
    private void RestoreFromIdleHide()
    {
        if (!_idleAutoHidden) return;
        _idleAutoHidden = false;
        if (_fencesHidden) ToggleFences(true, fromIdle: true);
        LogService.Info("检测到操作，恢复围栏显示");
    }
    /// <summary>设置窗口：开关空闲自动隐藏。</summary>
    public void SetIdleHideEnabled(bool enabled)
    {
        State.Settings.IdleHideFences = enabled;
        if (!enabled) RestoreFromIdleHide();
        SaveSoon();
    }

    /// <summary>设置窗口：空闲多少秒后隐藏。</summary>
    public void SetIdleHideSeconds(int seconds)
    {
        State.Settings.IdleHideSeconds = Math.Clamp(seconds, 5, 600);
        SaveSoon();
    }

    /// <summary>右键菜单：空闲自动隐藏的开关与延时。</summary>
    private MenuItem BuildIdleHideMenu()
    {
        var menu = new MenuItem { Header = "空闲自动隐藏围栏" };
        var options = new (string Label, int Seconds)[]
        {
            ("关闭", 0), ("10 秒", 10), ("15 秒", 15), ("30 秒", 30), ("60 秒", 60),
        };

        foreach (var (label, seconds) in options)
        {
            var enabled = seconds > 0;
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = enabled
                    ? State.Settings.IdleHideFences && State.Settings.IdleHideSeconds == seconds
                    : !State.Settings.IdleHideFences,
            };
            item.Click += (_, _) =>
            {
                State.Settings.IdleHideFences = enabled;
                if (enabled) State.Settings.IdleHideSeconds = seconds;
                if (!enabled) RestoreFromIdleHide();
                SaveSoon();
                ShowToast(enabled ? $"空闲 {seconds} 秒后自动隐藏围栏" : "已关闭空闲自动隐藏");
            };
            menu.Items.Add(item);
        }

        return menu;
    }

    private void ReconcileFenceCanvasState()
    {
        if (_isClosing || !_initialized) return;
        if ((DateTime.UtcNow - _lastVisibilityChangeUtc).TotalMilliseconds < 1500) return;

        var shouldShow = !_fencesHidden && !_originalDesktopMode;
        if (shouldShow)
        {
            var repaired = false;
            if (FenceCanvas.Visibility != Visibility.Visible)
            {
                FenceCanvas.Visibility = Visibility.Visible;
                repaired = true;
            }

            if (!FenceCanvas.IsHitTestVisible)
            {
                FenceCanvas.IsHitTestVisible = true;
                repaired = true;
            }

            if (FenceCanvas.Opacity < 0.99)
            {
                FenceCanvas.Opacity = 1;
                repaired = true;
            }

            if (repaired)
            {
                LogService.Info("[state] 自动修复围栏画布：已恢复显示与鼠标命中");
            }
        }
        else if (FenceCanvas.IsHitTestVisible)
        {
            FenceCanvas.IsHitTestVisible = false;
            LogService.Info("[state] 自动修复围栏画布：隐藏状态下关闭鼠标命中");
        }
    }

    private async Task EnterOriginalDesktopAsync()
    {
        _hideIconsBeforeOriginal = State.Settings.HideDesktopIcons;
        _originalDesktopMode = true;
        _lastVisibilityChangeUtc = DateTime.UtcNow;
        FenceCanvas.Visibility = Visibility.Collapsed;
        FenceCanvas.IsHitTestVisible = false;
        SystemIconsPanel.Visibility = Visibility.Collapsed;
        UpdateOriginalDesktopButton();

        if (_hideIconsBeforeOriginal)
        {
            var ok = await SetDesktopIconsForOriginalAsync(showOriginal: true);
            if (!ok)
            {
                _originalDesktopMode = false;
                FenceCanvas.Visibility = _fencesHidden ? Visibility.Collapsed : Visibility.Visible;
                FenceCanvas.IsHitTestVisible = !_fencesHidden;
                UpdateSystemIconsVisibility();
                UpdateOriginalDesktopButton();
                ShowToast("切换原桌面失败，请稍后重试");
                return;
            }
        }

        ShowToast("已切换到原桌面 · 点击桌面按钮返回围栏");
    }

    private async Task ExitOriginalDesktopAsync()
    {
        _originalDesktopMode = false;
        _lastVisibilityChangeUtc = DateTime.UtcNow;
        // 从原桌面返回时，如果围栏之前处于“隐藏”状态，就保持隐藏。
        // 早先这里无条件显示画布，会造成“围栏看着在、鼠标却点不动”的状态。
        FenceCanvas.Visibility = _fencesHidden ? Visibility.Collapsed : Visibility.Visible;
        FenceCanvas.IsHitTestVisible = !_fencesHidden;
        if (!_fencesHidden) FenceCanvas.Opacity = 1;
        UpdateSystemIconsVisibility();
        UpdateOriginalDesktopButton();

        if (_hideIconsBeforeOriginal)
        {
            await SetDesktopIconsForOriginalAsync(showOriginal: false);
        }

        ShowToast("已返回 FenceDesk 围栏桌面");
    }

    private async Task<bool> SetDesktopIconsForOriginalAsync(bool showOriginal)
    {
        await _desktopIconLock.WaitAsync();
        try
        {
            var hidden = !showOriginal;
            var ok = await Task.Run(() =>
                DesktopService.SetDesktopIconsHidden(hidden, takeOwnership: hidden, 1800));
            if (ok)
            {
                State.Settings.OwnsHiddenIcons = DesktopService.OwnsHiddenIcons;
                SaveSoon();
            }
            return ok;
        }
        finally
        {
            _desktopIconLock.Release();
        }
    }

    private void UpdateOriginalDesktopButton()
    {
        if (DockOriginalDesktopGlyph == null) return;
        DockOriginalDesktop.ToolTip = _originalDesktopMode
            ? "返回 FenceDesk 围栏桌面"
            : "切换到原桌面（显示 Windows 桌面图标）";
        DockOriginalDesktopGlyph.Foreground = (Brush)FindResource(
            _originalDesktopMode ? "AccentBrush" : "TextPrimaryBrush");
    }

    private void DisposePortalWatchers()
    {
        foreach (var watcher in _portalWatchers.Values)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // ignore
            }
        }
        _portalWatchers.Clear();

        foreach (var timer in _portalTimers.Values) timer.Stop();
        _portalTimers.Clear();
    }

    private void DisposeDesktopWatchers()
    {
        foreach (var watcher in _desktopWatchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // ignore
            }
        }
        _desktopWatchers.Clear();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isClosing) return;
        _isClosing = true;
        CloseMinimalMenu();

        _saveTimer.Stop();
        _toastTimer.Stop();
        _desktopScanTimer.Stop();
        _zOrderTimer.Stop();
        DisposeDesktopWatchers();
        DisposePortalWatchers();

        try
        {
            SaveNow();
        }
        catch
        {
            // ignore
        }

        try
        {
            if (DesktopService.SuppressRestoreForSessionEnding || DesktopService.HasKeepHiddenMarker)
            {
                LogService.Info("系统关机/注销：保留桌面图标隐藏状态，下次开机直接接管");
            }
            else
            {
                DesktopService.RestoreIconsIfOwned();
                State.Settings.OwnsHiddenIcons = false;
                _store.Save(State);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("退出时恢复桌面图标失败", ex);
        }

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeySearch);
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyToggle);
        }

        _mouseHook?.Dispose();
        _mouseHook = null;
        _keyboardHook?.Dispose();
        _keyboardHook = null;
        _musicIsland?.Dispose();
        _musicIsland = null;
        _iconCacheWatcher?.Dispose();
        _iconCacheWatcher = null;
        _tray?.Dispose();
        _tray = null;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _search?.Close();
        _settings?.Close();
        DesktopService.EmergencyRestore();
        Application.Current.Shutdown();
    }

    private void ExitApp()
    {
        Close();
    }
}
