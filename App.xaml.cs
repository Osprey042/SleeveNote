using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using AppleMusicCompanion.Services;
using Forms = System.Windows.Forms;

namespace AppleMusicCompanion;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateListenerCts;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private DatabaseService? _db;
    private int _crashDialogShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppLogger.Initialize();
        RegisterGlobalExceptionHandlers();

        _singleInstanceMutex = new Mutex(true, "AppleMusicCompanion_SingleInstance_Mutex", out bool isNew);
        _ownsMutex = isNew;
        if (!isNew)
        {
            // Signal the already-running instance to restore its window & tray icon immediately
            try
            {
                if (EventWaitHandle.TryOpenExisting("SleeveNote_Activate_Event", out var existingEvt))
                {
                    existingEvt.Set();
                    existingEvt.Dispose();
                    Shutdown();
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SingleInstance", $"Failed to signal existing instance: {ex.Message}");
            }

            System.Windows.MessageBox.Show("Sleeve Note 已在后台托盘运行。", "Sleeve Note", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            bool startInTray = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
            _db = new DatabaseService();
            _mainWindow = new MainWindow(_db, startInTray);
            InitializeTrayIcon();
            StartActivateEventListener();
            if (startInTray)
            {
                _mainWindow.ShowActivated = false;
                _mainWindow.Opacity = 0;
            }
            _mainWindow.Show();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Startup", "Fatal error during application startup", ex);
            ShowFatalErrorDialog("启动失败", $"Sleeve Note 启动时发生异常：\n{ex.Message}", isFatal: true);
            Shutdown(1);
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("UI", "Unhandled WPF dispatcher exception", args.Exception);
            args.Handled = true;
            ShowFatalErrorDialog("运行异常", $"界面处理时发生未预期异常：\n{args.Exception.Message}\n\n程序将尝试继续运行；若界面异常请退出重开。", isFatal: false);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            AppLogger.Error("AppDomain", $"Unhandled domain exception (terminating={args.IsTerminating})", ex);
            if (args.IsTerminating)
            {
                ShowFatalErrorDialog("严重错误", $"程序遇到无法恢复的错误即将退出：\n{ex?.Message ?? args.ExceptionObject?.ToString()}", isFatal: true);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("TaskScheduler", "Unobserved background task exception", args.Exception);
            args.SetObserved();
        };
    }

    private void ShowFatalErrorDialog(string title, string detail, bool isFatal)
    {
        if (Interlocked.Exchange(ref _crashDialogShown, 1) == 1) return;
        try
        {
            var prompt = $"{detail}\n\n日志位置：{AppLogger.CurrentLogPath}\n\n是否立即打开日志目录？";
            var res = System.Windows.MessageBox.Show(
                prompt,
                $"Sleeve Note - {title}",
                MessageBoxButton.YesNo,
                isFatal ? MessageBoxImage.Error : MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                AppLogger.OpenLogDirectory();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("UI", $"Failed to display error dialog: {ex.Message}");
        }
        finally
        {
            if (!isFatal)
            {
                Interlocked.Exchange(ref _crashDialogShown, 0);
            }
        }
    }

    private void InitializeTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "Sleeve Note · 音乐乐评与聆听伴侣",
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示 / 置前伴侣面板", null, (_, _) => ShowMainWindow());
        menu.Items.Add("折叠 / 展开侧边栏", null, (_, _) => _mainWindow?.ToggleCollapseFromTray());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("贴靠主窗口右侧", null, (_, _) => _mainWindow?.SetDockSideFromTray("right"));
        menu.Items.Add("贴靠主窗口左侧", null, (_, _) => _mainWindow?.SetDockSideFromTray("left"));
        menu.Items.Add("自由悬浮模式", null, (_, _) => _mainWindow?.SetDockSideFromTray("floating"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        var startupItem = new Forms.ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = false
        };
        startupItem.Click += (_, _) =>
        {
            if (_mainWindow == null) return;
            var next = !_mainWindow.IsLaunchAtStartupEnabled;
            _mainWindow.SetLaunchAtStartupFromTray(next);
            startupItem.Checked = next;
        };
        menu.Opening += (_, _) =>
        {
            if (_mainWindow != null)
            {
                startupItem.Checked = _mainWindow.IsLaunchAtStartupEnabled;
            }
        };
        menu.Items.Add(startupItem);
        menu.Items.Add("打开本地数据目录", null, (_, _) =>
        {
            if (_db != null)
            {
                AppLogger.OpenFolderInExplorer(_db.DatabaseDirectory);
            }
        });
        menu.Items.Add("打开运行日志", null, (_, _) => AppLogger.OpenLogDirectory());
        menu.Items.Add("检查更新", null, (_, _) => _mainWindow?.TriggerUpdateCheckFromTray());
        menu.Items.Add("退出", null, (_, _) => ExitApp());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowMainWindow();
            }
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    public void RefreshTrayIcon()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_trayIcon == null) return;
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Visible = true;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Tray", $"RefreshTrayIcon failed: {ex.Message}");
            }
        });
    }

    private void StartActivateEventListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "SleeveNote_Activate_Event");
            _activateListenerCts = new CancellationTokenSource();
            var ct = _activateListenerCts.Token;
            var handles = new WaitHandle[] { _activateEvent, ct.WaitHandle };
            var listener = new Thread(() =>
            {
                while (!ct.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                    {
                        RefreshTrayIcon();
                        ShowMainWindow();
                    }
                    else
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true
            };
            listener.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SingleInstance", $"Failed to start activation event listener: {ex.Message}");
        }
    }

    private void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_mainWindow == null) return;
            _mainWindow.ShowAndFocusFromTray();
        });
    }

    private void ExitApp()
    {
        Dispatcher.Invoke(() =>
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            _mainWindow?.ShutdownServices();
            _mainWindow?.Close();
            Shutdown();
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateListenerCts?.Cancel(); } catch (Exception ex) { AppLogger.Warn("Startup", $"Exit cancel listener error: {ex.Message}"); }
        _activateListenerCts?.Dispose();
        _activateEvent?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        if (_ownsMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch (Exception ex) { AppLogger.Warn("Startup", $"Exit release mutex error: {ex.Message}"); }
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var path = new GraphicsPath();
            int r = 8;
            path.AddArc(1, 1, r * 2, r * 2, 180, 90);
            path.AddArc(31 - r * 2, 1, r * 2, r * 2, 270, 90);
            path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(1, 31 - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();

            using var bgBrush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(46, 46, 50),
                Color.FromArgb(18, 18, 20),
                45f);
            g.FillPath(bgBrush, path);

            using var rimPen = new Pen(Color.FromArgb(48, 255, 255, 255), 1f);
            g.DrawPath(rimPen, path);

            // Minimal white music note glyph
            using var noteBrush = new SolidBrush(Color.White);
            using var notePen = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(notePen, 13, 21, 13, 10);
            g.DrawLine(notePen, 22, 19, 22, 8);
            g.DrawLine(notePen, 13, 10, 22, 8);
            g.FillEllipse(noteBrush, 8.5f, 19f, 5.8f, 4.5f);
            g.FillEllipse(noteBrush, 17.5f, 17f, 5.8f, 4.5f);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
