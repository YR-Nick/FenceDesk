using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using FenceDesk.Services;

namespace FenceDesk;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private MainWindow? _main;

    /// <summary>
    /// 抢单实例互斥量。给"提权重启"留出旧进程退出的时间：那次重启会先起新进程、
    /// 旧进程随后退出，如果新进程立刻失败就会变成"一个都没起来"。
    /// </summary>
    private static bool TryAcquireInstanceMutex(Mutex mutex, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            try
            {
                if (mutex.WaitOne(0)) return true;
            }
            catch (AbandonedMutexException)
            {
                return true; // 上一个实例被强杀，互斥量归我们
            }

            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(150);
        }
    }

    /// <summary>
    /// 带参数的“副进程”（设置开机启动、应急恢复、看门狗）不接管桌面图标，
    /// 退出时也就不能去改桌面图标状态——否则会把正在运行的主实例藏起来的图标放出来。
    /// </summary>
    private bool _suppressIconRestore;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--set-autostart-elevated", StringComparison.OrdinalIgnoreCase)))
        {
            _suppressIconRestore = true;
            var enable = !e.Args.Any(a => a.Equals("--disable-autostart", StringComparison.OrdinalIgnoreCase));
            var ok = DesktopService.SetAutoStartElevated(enable, out var helperError);
            LogService.Info("提权设置开机启动：" + (ok ? "成功" : "失败 " + helperError));
            Shutdown(ok ? 0 : 1);
            return;
        }

        // 应急恢复：桌面图标被隐藏、围栏窗口却起不来时，双击带这个参数的快捷方式即可恢复。
        if (e.Args.Any(a => a.Equals("--restore-desktop", StringComparison.OrdinalIgnoreCase)))
        {
            _suppressIconRestore = true;
            var restored = DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 2500);
            LogService.Info("命令行恢复桌面图标：" + (restored ? "成功" : "失败"));
            Shutdown(restored ? 0 : 1);
            return;
        }

        // 看门狗：主进程被任务管理器强杀时，Windows 不会执行任何退出清理，
        // 桌面图标会一直保持隐藏。这个隐藏进程只做一件事——等主进程结束后
        // 把图标恢复出来。
        var watchdogIndex = Array.FindIndex(e.Args,
            a => a.Equals("--watchdog", StringComparison.OrdinalIgnoreCase));
        if (watchdogIndex >= 0)
        {
            _suppressIconRestore = true;
            var exitCode = RunIconWatchdog(watchdogIndex + 1 < e.Args.Length ? e.Args[watchdogIndex + 1] : null);
            Shutdown(exitCode);
            return;
        }

        // 单实例判定必须放在最前面：第二个实例（重复自启、用户又点了一次图标、
        // 提权重启留下的旧进程）绝不能再执行"启动自检"把图标放出来，
        // 否则正在运行的围栏就会和系统桌面图标同时出现。
        _instanceMutex = new Mutex(false, @"Local\FenceDesk.DesktopFences.1.0");
        _ownsMutex = TryAcquireInstanceMutex(_instanceMutex, 2500);
        if (!_ownsMutex)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            // 重复启动的实例也不能在退出时"恢复图标"，否则会把主实例藏起来的图标放出来。
            _suppressIconRestore = true;
            LogService.Info("已有一个 FenceDesk 在运行，本次启动直接退出（不改动桌面图标）");
            Shutdown();
            return;
        }

        // 系统关机/注销时保留桌面图标隐藏状态：
        // 下次开机桌面先只有壁纸，等 FenceDesk 接管后再画围栏，不会先闪出凌乱的原生桌面。
        SessionEnding += (_, _) =>
        {
            try
            {
                if (DesktopService.AreDesktopIconsHidden())
                {
                    DesktopService.SuppressRestoreForSessionEnding = true;
                    DesktopService.MarkKeepHiddenOnShutdown();
                    LogService.Info("系统关机/注销：保留桌面图标隐藏状态，等待下次开机直接接管");
                }
            }
            catch (Exception ex)
            {
                LogService.Error("标记关机隐藏状态失败", ex);
            }
        };

        // 启动自检：如果是上次系统关机/注销留下的隐藏状态，直接保持隐藏（避免先闪一下原生桌面）；
        // 否则（上次可能是被强杀 / 直接重启）先恢复可见，保证先有一个正常桌面。
        try
        {
            if (DesktopService.HasKeepHiddenMarker)
            {
                LogService.Info("检测到上次系统关机留下的隐藏状态，跳过启动自检恢复，直接等待围栏接管");
            }
            else if (DesktopService.AreDesktopIconsHidden())
            {
                LogService.Info("启动自检：桌面图标处于隐藏状态，先恢复可见");
                DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 2500);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("启动自检恢复桌面图标失败", ex);
        }

        var hiddenIndex = Array.FindIndex(e.Args,
            a => a.Equals("--add-hidden", StringComparison.OrdinalIgnoreCase));
        if (hiddenIndex >= 0 && hiddenIndex + 1 < e.Args.Length)
        {
            HiddenVaultService.EnqueueRequest(e.Args[hiddenIndex + 1]);
        }

        HiddenVaultService.RegisterExplorerMenu();

        // 跟踪打开的 ToolTip：围栏隐藏时要把悬浮窗一起关掉
        ToolTipTracker.Register();

        var elevatedRestartMarker = Path.Combine(AppPaths.DataDirectory, "elevated-restart.flag");
        var fromElevatedRestart = File.Exists(elevatedRestartMarker);
        if (fromElevatedRestart)
        {
            try { File.Delete(elevatedRestartMarker); } catch { }
        }

        if (!fromElevatedRestart && DesktopService.IsProcessElevated())
        {
            try
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    File.WriteAllText(elevatedRestartMarker, "1");
                    LogService.Info("检测到管理员启动，尝试通过 Explorer 以普通权限重启");
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{exe}\"",
                        UseShellExecute = true,
                    });
                    Shutdown();
                    return;
                }
            }
            catch (Exception ex)
            {
                LogService.Error("普通权限重启失败，继续以管理员运行", ex);
            }
        }

        if (e.Args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase)))
        {
            var demoDir = Path.Combine(AppContext.BaseDirectory, "demo-data");
            Environment.SetEnvironmentVariable("FENCEDESK_DATA", demoDir);
        }

        if (e.Args.Any(a => a.Equals("--portable", StringComparison.OrdinalIgnoreCase)))
        {
            var portableDir = Path.Combine(AppContext.BaseDirectory, "data");
            Environment.SetEnvironmentVariable("FENCEDESK_DATA", portableDir);
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogService.Error("AppDomain unhandled: " + args.ExceptionObject);
            DesktopService.EmergencyRestore();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DesktopService.EmergencyRestore();

        try
        {
            _main = new MainWindow();
            MainWindow = _main;
            _main.Show();
        }
        catch (Exception ex)
        {
            LogService.Error("Startup failed", ex);
            DesktopService.ClearKeepHiddenMarker();
            DesktopService.SuppressRestoreForSessionEnding = false;
            DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 2500);
            MessageBox.Show("FenceDesk 启动失败：\n" + ex.Message, "FenceDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    /// <summary>
    /// 看门狗：等主进程退出后，如果桌面图标仍然隐藏就恢复。
    /// 覆盖“任务管理器结束进程 / 崩溃”这类完全不执行退出清理的场景。
    /// </summary>
    private static int RunIconWatchdog(string? pidText)
    {
        if (!int.TryParse(pidText, out var pid) || pid <= 0) return 1;

        Process? main;
        try
        {
            main = Process.GetProcessById(pid);
        }
        catch
        {
            return 0; // 主进程已经不在
        }

        try
        {
            main.WaitForExit();
        }
        catch
        {
            // ignore
        }

        // 正常退出会自己恢复图标，这里留一点时间给它先做完。
        Thread.Sleep(1200);

        if (DesktopService.HasKeepHiddenMarker)
        {
            LogService.Info("看门狗：检测到系统关机标记，保留桌面图标隐藏状态");
            return 0;
        }

        try
        {
            if (DesktopService.AreDesktopIconsHidden())
            {
                LogService.Info("看门狗：主进程已退出但桌面图标仍隐藏，恢复可见");
                DesktopService.SetDesktopIconsHidden(false, takeOwnership: false, 2500);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("看门狗恢复桌面图标失败", ex);
        }

        return 0;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogService.Error("Dispatcher unhandled", e.Exception);
        DesktopService.EmergencyRestore();
        try
        {
            _main?.SaveNow();
        }
        catch
        {
            // ignore
        }

        MessageBox.Show("FenceDesk 遇到错误，桌面图标已恢复：\n" + e.Exception.Message,
            "FenceDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
        Shutdown(-1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 副进程（--watchdog / --restore-desktop / --set-autostart-elevated）没有接管桌面，
        // 退出时不能碰图标状态，否则会把主实例藏起来的图标放出来。
        if (!_suppressIconRestore)
        {
            DesktopService.EmergencyRestore();
        }

        if (_ownsMutex)
        {
            try
            {
                _instanceMutex?.ReleaseMutex();
            }
            catch
            {
                // ignore
            }
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}

