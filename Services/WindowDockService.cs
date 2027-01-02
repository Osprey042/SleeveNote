using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AppleMusicCompanion.Services;

public sealed class WindowDockService : IDisposable
{
    private readonly Window _companionWindow;
    private readonly DispatcherTimer _timer;
    private string _dockSide = "right";
    private bool _autoHideWhenClosed = true;
    private bool _isCollapsed;
    private bool _isHoverPeek;
    private bool _holdOpenForInteraction;
    private bool _modalDialogOpen;
    private bool _autoRetractPending;
    private DateTime? _hoverEnterUtc;
    private DateTime? _hoverLeaveUtc;
    private DateTime _suppressHoverUntilUtc = DateTime.MinValue;
    private bool _isDrawerMode;
    private bool _forceVisible;
    private bool _hiddenToTray;
    private double _expandedWidth = 364;
    private const double CollapsedWidth = 10;
    private const double CollapsedHeight = 88;
    private const double GapDip = 10;
    private double? _savedFloatLeft;
    private double? _savedFloatTop;
    private double? _savedFloatHeight;
    private IntPtr _cachedHostHwnd;
    private string _preferredPlayer = string.Empty;
    private DateTime _lastWindowScanUtc = DateTime.MinValue;

    public event Action<bool, bool>? DockModeChanged; // (isDrawerMode, isCollapsed)
    public event Action? AutoRetractRequested;
    public event Action? AutoRetractCancelled;

    public bool IsDrawerMode => _isDrawerMode;
    public bool IsCollapsed => _isCollapsed;
    public bool IsHoverPeek => _isHoverPeek;
    public bool IsHiddenToTray => _hiddenToTray;

    public WindowDockService(Window companionWindow)
    {
        _companionWindow = companionWindow;
        _timer = new DispatcherTimer(DispatcherPriority.Background, companionWindow.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _timer.Tick += (_, _) => UpdatePosition();
    }

    public static void ApplyWindows11RoundedCorners(Window window, bool isDark = true)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        int preference = 2;
        DwmSetWindowAttributeInt(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));

        // DWMWA_BORDER_COLOR = 34, DWMWA_COLOR_NONE = 0xFFFFFFFE (prevents gray outline on slim edge line)
        const int DWMWA_BORDER_COLOR = 34;
        int noBorder = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttributeInt(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        ApplyDwmTheme(window, isDark);
    }

    public static void ApplyDwmTheme(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        int dark = isDark ? 1 : 0;
        DwmSetWindowAttributeInt(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    public static void BeginNativeDrag(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    public void Configure(string dockSide, double panelWidth, bool autoHideWhenClosed)
    {
        _dockSide = string.IsNullOrWhiteSpace(dockSide) ? "right" : dockSide.ToLowerInvariant();
        _expandedWidth = Math.Clamp(panelWidth, 330, 440);
        _autoHideWhenClosed = autoHideWhenClosed;
        UpdatePosition();
    }

    public void SetPreferredPlayer(string? sourceAppId)
    {
        var next = ResolvePlayerKind(sourceAppId);
        void Apply()
        {
            if (!string.Equals(_preferredPlayer, next, StringComparison.Ordinal))
            {
                _preferredPlayer = next;
                _cachedHostHwnd = IntPtr.Zero;
                _lastWindowScanUtc = DateTime.MinValue;
                UpdatePosition();
            }
        }

        if (_companionWindow.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _companionWindow.Dispatcher.BeginInvoke(Apply);
        }
    }

    private static string ResolvePlayerKind(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return string.Empty;
        if (sourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("NetEase", StringComparison.OrdinalIgnoreCase)) return "cloudmusic";
        if (sourceAppId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)) return "qqmusic";
        if (sourceAppId.Contains("SodaMusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("Qishui", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("com.luna.music", StringComparison.OrdinalIgnoreCase)) return "sodamusic";
        if (sourceAppId.Contains("KuGou", StringComparison.OrdinalIgnoreCase)) return "kugou";
        if (sourceAppId.Contains("kwmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("KuWo", StringComparison.OrdinalIgnoreCase)) return "kuwo";
        if (sourceAppId.Contains("Spotify.exe", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("SpotifyAB.SpotifyMusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return "spotify";
        if (sourceAppId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase)) return "apple";
        return string.Empty;
    }

    private void SyncTimerInterval()
    {
        var desired = TimeSpan.FromMilliseconds((_isCollapsed || _isHoverPeek) ? 100 : 220);
        if (_timer.Interval != desired)
        {
            _timer.Interval = desired;
        }
    }

    public void ClearPendingAutoRetract()
    {
        _autoRetractPending = false;
        _hoverLeaveUtc = null;
    }

    public void CommitAutoRetractCollapse()
    {
        _autoRetractPending = false;
        _hoverLeaveUtc = null;
        if (_isCollapsed) return;

        _isHoverPeek = false;
        _suppressHoverUntilUtc = DateTime.UtcNow.AddMilliseconds(450);

        if (_dockSide == "floating")
        {
            _savedFloatLeft = _companionWindow.Left;
            _savedFloatTop = _companionWindow.Top;
            _savedFloatHeight = _companionWindow.Height;
        }

        _isCollapsed = true;
        SyncTimerInterval();
        UpdatePosition();
        DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
    }

    public void PinOpen()
    {
        _autoRetractPending = false;
        if (!_isHoverPeek) return;
        _isHoverPeek = false;
        _hoverLeaveUtc = null;
        SyncTimerInterval();
        DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
    }

    public void SetHoldOpen(bool hold)
    {
        _holdOpenForInteraction = hold;
        if (hold)
        {
            _hoverLeaveUtc = null;
        }
    }

    public void SetModalDialogOpen(bool open)
    {
        _modalDialogOpen = open;
        if (open)
        {
            _hoverLeaveUtc = null;
        }
    }

    public void SetCollapsed(bool collapsed)
    {
        _autoRetractPending = false;
        if (collapsed == _isCollapsed)
        {
            if (!collapsed && _isHoverPeek)
            {
                PinOpen();
                return;
            }
            UpdatePosition();
            return;
        }

        if (collapsed)
        {
            _isHoverPeek = false;
            _hoverEnterUtc = null;
            _hoverLeaveUtc = null;
            _suppressHoverUntilUtc = DateTime.UtcNow.AddMilliseconds(650);
        }
        else
        {
            _isHoverPeek = false;
            _hoverEnterUtc = null;
            _hoverLeaveUtc = null;
        }

        if (_dockSide == "floating")
        {
            if (collapsed)
            {
                _savedFloatLeft = _companionWindow.Left;
                _savedFloatTop = _companionWindow.Top;
                _savedFloatHeight = _companionWindow.Height;
            }
            else if (_savedFloatHeight.HasValue)
            {
                var restoreHwnd = new WindowInteropHelper(_companionWindow).Handle;
                double rl = _savedFloatLeft ?? _companionWindow.Left;
                double rt = _savedFloatTop ?? _companionWindow.Top;
                if (restoreHwnd != IntPtr.Zero)
                {
                    ApplyWindowBoundsAtomic(restoreHwnd, rl, rt, _expandedWidth, _savedFloatHeight.Value, tolerance: 0.5);
                }
                else
                {
                    _companionWindow.Width = _expandedWidth;
                    _companionWindow.Height = _savedFloatHeight.Value;
                    if (_savedFloatLeft.HasValue) _companionWindow.Left = _savedFloatLeft.Value;
                    if (_savedFloatTop.HasValue) _companionWindow.Top = _savedFloatTop.Value;
                }
                ClampFloatingToWorkArea();
            }
        }

        _isCollapsed = collapsed;
        SyncTimerInterval();
        UpdatePosition();
        DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
    }

    public void SetHiddenToTray(bool hidden)
    {
        _hiddenToTray = hidden;
        if (hidden)
        {
            _autoRetractPending = false;
            _forceVisible = false;
            _isHoverPeek = false;
            _hoverEnterUtc = null;
            _hoverLeaveUtc = null;
            if (_companionWindow.Topmost)
            {
                _companionWindow.Topmost = false;
            }
            if (_companionWindow.IsVisible)
            {
                _companionWindow.Hide();
            }
            SyncTimerInterval();
            return;
        }

        if (!_companionWindow.IsVisible)
        {
            _companionWindow.Show();
        }
        UpdatePosition();
    }

    public void SetForceVisible(bool forceVisible)
    {
        if (forceVisible)
        {
            _hiddenToTray = false;
        }
        _forceVisible = forceVisible;
        if (forceVisible && !_companionWindow.IsVisible)
        {
            _companionWindow.Show();
        }
        UpdatePosition();
    }

    public void Start()
    {
        _timer.Start();
        UpdatePosition();
    }

    public void Dispose()
    {
        _timer.Stop();
    }

    private void UpdatePosition()
    {
        if (_hiddenToTray)
        {
            if (_companionWindow.IsVisible)
            {
                _companionWindow.Hide();
            }
            return;
        }

        var selfHwnd = new WindowInteropHelper(_companionWindow).Handle;
        if (selfHwnd == IntPtr.Zero) return;
        if (_modalDialogOpen) return;

        if (_dockSide == "floating")
        {
            if (_isDrawerMode)
            {
                _isDrawerMode = false;
                DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
            }

            // Never stay pinned Topmost from an earlier drawer mode
            if (_companionWindow.Topmost)
            {
                _companionWindow.Topmost = false;
            }

            if (_isCollapsed)
            {
                var fWorkPx = GetMonitorWorkArea(selfHwnd);
                var fDpi = GetDpiScale(_companionWindow);
                double fWorkLeft = fWorkPx.Left / fDpi.X;
                double fWorkTop = fWorkPx.Top / fDpi.Y;
                double fWorkRight = fWorkPx.Right / fDpi.X;
                double fWorkBottom = fWorkPx.Bottom / fDpi.Y;
                double mid = (fWorkLeft + fWorkRight) / 2.0;

                double refLeft = _savedFloatLeft ?? _companionWindow.Left;
                double refTop = _savedFloatTop ?? _companionWindow.Top;
                double refH = _savedFloatHeight ?? Math.Max(_companionWindow.Height, 480);
                bool snapRight = (refLeft + _expandedWidth / 2.0) >= mid;

                double targetFloatLeft = snapRight ? (fWorkRight - CollapsedWidth) : fWorkLeft;
                double targetFloatTop = Math.Clamp(
                    refTop + refH / 2.0 - CollapsedHeight / 2.0,
                    fWorkTop + 40,
                    Math.Max(fWorkTop + 40, fWorkBottom - CollapsedHeight - 40));

                ApplyWindowBoundsAtomic(selfHwnd, targetFloatLeft, targetFloatTop, CollapsedWidth, CollapsedHeight, tolerance: 1.5);
                if (_companionWindow.IsVisible)
                    HandleHoverWakeAndRetract(selfHwnd);
                return;
            }

            if (Math.Abs(_companionWindow.Width - _expandedWidth) > 1.5)
            {
                _companionWindow.Width = _expandedWidth;
            }
            if (_companionWindow.Height < 320)
            {
                _companionWindow.Height = _savedFloatHeight ?? 660;
            }

            ClampFloatingToWorkArea();
            if (_companionWindow.IsVisible)
                HandleHoverWakeAndRetract(selfHwnd);
            return;
        }

        // Fast O(1) cache check before falling back to throttled EnumWindows scan (>= 1000ms)
        IntPtr amHwnd = IntPtr.Zero;
        if (_cachedHostHwnd != IntPtr.Zero && IsWindow(_cachedHostHwnd) && IsWindowVisible(_cachedHostHwnd))
        {
            amHwnd = _cachedHostHwnd;
        }
        else
        {
            _cachedHostHwnd = IntPtr.Zero;
            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - _lastWindowScanUtc).TotalMilliseconds >= 1000)
            {
                _lastWindowScanUtc = nowUtc;
                amHwnd = FindHostMusicWindow(selfHwnd, _preferredPlayer);
                _cachedHostHwnd = amHwnd;
            }
            else
            {
                return;
            }
        }

        if (amHwnd == IntPtr.Zero)
        {
            if (_autoHideWhenClosed && !_forceVisible)
            {
                if (_companionWindow.IsVisible)
                {
                    _companionWindow.Hide();
                }
            }
            else if (!_companionWindow.IsVisible)
            {
                _companionWindow.Show();
            }
            return;
        }

        if (IsIconic(amHwnd))
        {
            if (_autoHideWhenClosed && !_forceVisible && _companionWindow.IsVisible)
            {
                _companionWindow.Hide();
            }
            return;
        }

        // Apple Music window is alive & visible; clear initial forceVisible latch so auto-hide works afterward
        if (_forceVisible)
        {
            _forceVisible = false;
        }

        if (!_companionWindow.IsVisible)
        {
            _companionWindow.Show();
        }

        if (!TryGetVisualRect(amHwnd, out var amRectPx))
        {
            return;
        }

        var dpiScale = GetDpiScale(_companionWindow);
        double amLeft = amRectPx.Left / dpiScale.X;
        double amTop = amRectPx.Top / dpiScale.Y;
        double amRight = amRectPx.Right / dpiScale.X;
        double amBottom = amRectPx.Bottom / dpiScale.Y;
        double amHeight = Math.Max(540, amBottom - amTop);

        var workAreaPx = GetMonitorWorkArea(amHwnd);
        double workLeft = workAreaPx.Left / dpiScale.X;
        double workTop = workAreaPx.Top / dpiScale.Y;
        double workRight = workAreaPx.Right / dpiScale.X;
        double workBottom = workAreaPx.Bottom / dpiScale.Y;
        double workHeight = workBottom - workTop;

        double targetWidth;
        double targetHeight;
        double targetTop;
        double targetLeft;
        bool drawerMode = false;

        if (_isCollapsed)
        {
            targetWidth = CollapsedWidth;
            targetHeight = CollapsedHeight;
            double amMidY = (amTop + amBottom) / 2.0;
            targetTop = Math.Clamp(amMidY - targetHeight / 2.0, workTop + 36, Math.Max(workTop + 36, workBottom - targetHeight - 36));

            if (_dockSide == "left")
            {
                drawerMode = (amLeft - targetWidth < workLeft + 2) || IsZoomed(amHwnd);
                targetLeft = drawerMode ? workLeft : amLeft - targetWidth;
            }
            else
            {
                drawerMode = (amRight + targetWidth > workRight - 2) || IsZoomed(amHwnd);
                targetLeft = drawerMode ? (workRight - targetWidth) : amRight;
            }
        }
        else
        {
            targetWidth = _expandedWidth;
            double maxHeight = Math.Max(420, Math.Min(920, workHeight - 16));
            double minHeight = Math.Min(540, maxHeight);
            targetHeight = Math.Clamp(amHeight - 16, minHeight, maxHeight);
            targetTop = Math.Clamp(amTop + 8, workTop + 8, Math.Max(workTop + 8, workBottom - targetHeight - 8));

            if (_dockSide == "left")
            {
                double candidateLeft = amLeft - targetWidth - GapDip;
                if (candidateLeft < workLeft + 6 || IsZoomed(amHwnd))
                {
                    drawerMode = true;
                    targetLeft = workLeft + 8;
                }
                else
                {
                    targetLeft = candidateLeft;
                }
            }
            else // right (default)
            {
                double candidateLeft = amRight + GapDip;
                if (candidateLeft + targetWidth > workRight - 6 || IsZoomed(amHwnd))
                {
                    drawerMode = true;
                    targetLeft = workRight - targetWidth - 8;
                }
                else
                {
                    targetLeft = candidateLeft;
                }
            }
        }

        if (drawerMode != _isDrawerMode)
        {
            _isDrawerMode = drawerMode;
            DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
        }

        // Resolve root foreground window (WebView2 child HWND belongs to selfHwnd root)
        var fg = GetForegroundWindow();
        var fgRoot = fg != IntPtr.Zero ? GetAncestor(fg, GA_ROOT) : IntPtr.Zero;
        bool selfActive = fg == selfHwnd || fgRoot == selfHwnd || _companionWindow.IsActive;
        bool amActive = fg == amHwnd || fgRoot == amHwnd;

        // Avoid flipping Topmost while the user is actively interacting inside our WebView2;
        // Never stay pinned Topmost over other applications!
        if (!selfActive)
        {
            if (amActive || (_isHoverPeek && (fg == selfHwnd || fgRoot == selfHwnd)))
            {
                if (!_companionWindow.Topmost)
                {
                    _companionWindow.Topmost = true;
                }
            }
            else
            {
                if (_companionWindow.Topmost)
                {
                    _companionWindow.Topmost = false;
                }
                if (fgRoot != IntPtr.Zero && fgRoot != selfHwnd)
                {
                    SetWindowPos(selfHwnd, fgRoot, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
            }
        }

        ApplyWindowBoundsAtomic(selfHwnd, targetLeft, targetTop, targetWidth, targetHeight, tolerance: 2.0);

        if (_companionWindow.IsVisible)
        {
            HandleHoverWakeAndRetract(selfHwnd);
        }
    }

    private void HandleHoverWakeAndRetract(IntPtr selfHwnd)
    {
        if (!GetCursorPos(out var pt) || !TryGetVisualRect(selfHwnd, out var rect))
        {
            return;
        }

        var work = GetMonitorWorkArea(selfHwnd);
        var now = DateTime.UtcNow;

        if (_isCollapsed)
        {
            if (now < _suppressHoverUntilUtc)
            {
                _hoverEnterUtc = null;
                return;
            }

            int left = rect.Left - 8;
            int right = rect.Right + 8;
            if (_dockSide == "right" || rect.Right >= work.Right - 20)
            {
                right = Math.Max(right, work.Right + 4);
            }
            if (_dockSide == "left" || rect.Left <= work.Left + 20)
            {
                left = Math.Min(left, work.Left - 4);
            }

            bool onLine = pt.X >= left && pt.X <= right && pt.Y >= rect.Top - 8 && pt.Y <= rect.Bottom + 8;
            if (onLine)
            {
                _hoverEnterUtc ??= now;
                if ((now - _hoverEnterUtc.Value).TotalMilliseconds >= 150)
                {
                    _hoverEnterUtc = null;
                    _hoverLeaveUtc = null;
                    _isHoverPeek = true;
                    _isCollapsed = false;

                    if (_dockSide == "floating" && _savedFloatHeight.HasValue)
                    {
                        double rl = _savedFloatLeft ?? _companionWindow.Left;
                        double rt = _savedFloatTop ?? _companionWindow.Top;
                        ApplyWindowBoundsAtomic(selfHwnd, rl, rt, _expandedWidth, _savedFloatHeight.Value, tolerance: 0.5);
                        ClampFloatingToWorkArea();
                    }

                    SyncTimerInterval();
                    UpdatePosition();
                    DockModeChanged?.Invoke(_isDrawerMode, _isCollapsed);
                }
            }
            else
            {
                _hoverEnterUtc = null;
            }
        }
        else if (_isHoverPeek)
        {
            if (_holdOpenForInteraction)
            {
                _hoverLeaveUtc = null;
                _autoRetractPending = false;
                return;
            }

            int left = rect.Left - 14;
            int right = rect.Right + 14;
            if (_dockSide != "left" && rect.Right >= work.Right - 40)
            {
                right = work.Right + 6;
            }
            if (_dockSide == "left" && rect.Left <= work.Left + 40)
            {
                left = work.Left - 6;
            }

            bool inside = pt.X >= left && pt.X <= right && pt.Y >= rect.Top - 14 && pt.Y <= rect.Bottom + 14;
            if (inside)
            {
                _hoverLeaveUtc = null;
                if (_autoRetractPending)
                {
                    _autoRetractPending = false;
                    AutoRetractCancelled?.Invoke();
                }
            }
            else if (!_autoRetractPending)
            {
                _hoverLeaveUtc ??= now;
                if ((now - _hoverLeaveUtc.Value).TotalMilliseconds >= 420)
                {
                    if (AutoRetractRequested != null)
                    {
                        _autoRetractPending = true;
                        AutoRetractRequested.Invoke();
                    }
                    else
                    {
                        CommitAutoRetractCollapse();
                    }
                }
            }
        }
    }

    private static bool IsIgnoredAuxiliaryWindow(IntPtr hwnd, string title, string cls)
    {
        if (IsIconic(hwnd)) return true;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

        if (!string.IsNullOrWhiteSpace(cls)
            && (cls.Contains("Lyric", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("DesktopLyric", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("OSD", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("Mini", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("Notify", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("Popup", StringComparison.OrdinalIgnoreCase)
                || cls.Contains("Splash", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(title)
            && (title.Contains("桌面歌词", StringComparison.OrdinalIgnoreCase)
                || title.Contains("歌词", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Desktop Lyric", StringComparison.OrdinalIgnoreCase)
                || title.Contains("迷你模式", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static IntPtr FindHostMusicWindow(IntPtr selfHwnd, string preferredPlayer)
    {
        IntPtr bestApple = IntPtr.Zero;
        long bestAppleArea = 0;
        IntPtr bestQq = IntPtr.Zero;
        long bestQqArea = 0;
        bool bestQqIsTxGui = false;
        IntPtr bestNcm = IntPtr.Zero;
        long bestNcmArea = 0;
        bool bestNcmIsOrpheus = false;
        IntPtr bestSpotify = IntPtr.Zero;
        long bestSpotifyArea = 0;
        bool bestSpotifyIsChrome = false;
        IntPtr bestSoda = IntPtr.Zero;
        long bestSodaArea = 0;
        bool bestSodaIsChrome = false;
        IntPtr bestKuGou = IntPtr.Zero;
        long bestKuGouArea = 0;
        IntPtr bestKuWo = IntPtr.Zero;
        long bestKuWoArea = 0;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == selfHwnd || !IsWindowVisible(hwnd))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return true;

            string procName;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return true;
            }

            if (procName.Equals("AppleMusic", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w > 300 && h > 250 && area > bestAppleArea)
                    {
                        bestApple = hwnd;
                        bestAppleArea = area;
                    }
                }
            }
            else if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                var title = GetWindowTitle(hwnd);
                if (title.Equals("Apple Music", StringComparison.OrdinalIgnoreCase) && TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w > 300 && h > 250 && area > bestAppleArea)
                    {
                        bestApple = hwnd;
                        bestAppleArea = area;
                    }
                }
            }
            else if (procName.Equals("QQMusic", StringComparison.OrdinalIgnoreCase))
            {
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                {
                    return true;
                }

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w > 400 && h > 300)
                    {
                        var cls = GetWindowClassName(hwnd);
                        bool isTxGui = cls.Equals("TXGuiFoundation", StringComparison.OrdinalIgnoreCase);
                        if (bestQq == IntPtr.Zero
                            || (isTxGui && !bestQqIsTxGui)
                            || (isTxGui == bestQqIsTxGui && area > bestQqArea))
                        {
                            bestQq = hwnd;
                            bestQqArea = area;
                            bestQqIsTxGui = isTxGui;
                        }
                    }
                }
            }
            else if (procName.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase))
            {
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                {
                    return true;
                }

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w > 400 && h > 300)
                    {
                        var cls = GetWindowClassName(hwnd);
                        bool isOrpheus = cls.Equals("OrpheusBrowserHost", StringComparison.OrdinalIgnoreCase);
                        if (bestNcm == IntPtr.Zero
                            || (isOrpheus && !bestNcmIsOrpheus)
                            || (isOrpheus == bestNcmIsOrpheus && area > bestNcmArea))
                        {
                            bestNcm = hwnd;
                            bestNcmArea = area;
                            bestNcmIsOrpheus = isOrpheus;
                        }
                    }
                }
            }
            else if (procName.Equals("Spotify", StringComparison.OrdinalIgnoreCase))
            {
                if (IsIconic(hwnd))
                {
                    return true;
                }

                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                {
                    return true;
                }

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w > 400 && h > 300)
                    {
                        var cls = GetWindowClassName(hwnd);
                        bool isChrome = cls.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase);
                        if (bestSpotify == IntPtr.Zero
                            || (isChrome && !bestSpotifyIsChrome)
                            || (isChrome == bestSpotifyIsChrome && area > bestSpotifyArea))
                        {
                            bestSpotify = hwnd;
                            bestSpotifyArea = area;
                            bestSpotifyIsChrome = isChrome;
                        }
                    }
                }
            }
            else if (procName.Contains("SodaMusic", StringComparison.OrdinalIgnoreCase)
                || procName.Contains("Qishui", StringComparison.OrdinalIgnoreCase))
            {
                var cls = GetWindowClassName(hwnd);
                var title = GetWindowTitle(hwnd);
                if (IsIgnoredAuxiliaryWindow(hwnd, title, cls)) return true;

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w >= 420 && h >= 320)
                    {
                        bool isChrome = cls.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase);
                        if (bestSoda == IntPtr.Zero
                            || (isChrome && !bestSodaIsChrome)
                            || (isChrome == bestSodaIsChrome && area > bestSodaArea))
                        {
                            bestSoda = hwnd;
                            bestSodaArea = area;
                            bestSodaIsChrome = isChrome;
                        }
                    }
                }
            }
            else if (procName.Contains("KuGou", StringComparison.OrdinalIgnoreCase))
            {
                var cls = GetWindowClassName(hwnd);
                var title = GetWindowTitle(hwnd);
                if (IsIgnoredAuxiliaryWindow(hwnd, title, cls)) return true;

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w >= 480 && h >= 360 && area > bestKuGouArea)
                    {
                        bestKuGou = hwnd;
                        bestKuGouArea = area;
                    }
                }
            }
            else if (procName.Contains("kwmusic", StringComparison.OrdinalIgnoreCase)
                || procName.Contains("KuWo", StringComparison.OrdinalIgnoreCase))
            {
                var cls = GetWindowClassName(hwnd);
                var title = GetWindowTitle(hwnd);
                if (IsIgnoredAuxiliaryWindow(hwnd, title, cls)) return true;

                if (TryGetVisualRect(hwnd, out var rect))
                {
                    long w = rect.Right - rect.Left;
                    long h = rect.Bottom - rect.Top;
                    long area = w * h;
                    if (w >= 480 && h >= 360 && area > bestKuWoArea)
                    {
                        bestKuWo = hwnd;
                        bestKuWoArea = area;
                    }
                }
            }

            return true;
        }, IntPtr.Zero);

        (string Kind, IntPtr Hwnd)[] allCandidates =
        [
            ("apple", bestApple),
            ("spotify", bestSpotify),
            ("qqmusic", bestQq),
            ("cloudmusic", bestNcm),
            ("sodamusic", bestSoda),
            ("kugou", bestKuGou),
            ("kuwo", bestKuWo)
        ];

        if (!string.IsNullOrEmpty(preferredPlayer))
        {
            foreach (var c in allCandidates)
            {
                if (c.Kind == preferredPlayer && c.Hwnd != IntPtr.Zero) return c.Hwnd;
            }
        }

        // Prefer whichever supported player is currently foreground
        var fg = GetForegroundWindow();
        var fgRoot = fg != IntPtr.Zero ? GetAncestor(fg, GA_ROOT) : IntPtr.Zero;
        foreach (var c in allCandidates)
        {
            if (c.Hwnd != IntPtr.Zero && (fg == c.Hwnd || fgRoot == c.Hwnd)) return c.Hwnd;
        }

        // Fallback default priority order
        foreach (var c in allCandidates)
        {
            if (c.Hwnd != IntPtr.Zero) return c.Hwnd;
        }
        return IntPtr.Zero;
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static bool TryGetVisualRect(IntPtr hwnd, out RECT rect)
    {
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>());
        if (hr == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rect);
    }

    private static RECT GetMonitorWorkArea(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(monitor, ref info))
        {
            return info.rcWork;
        }

        return new RECT
        {
            Left = 0,
            Top = 0,
            Right = (int)SystemParameters.PrimaryScreenWidth,
            Bottom = (int)SystemParameters.PrimaryScreenHeight
        };
    }

    public void ClampFloatingToWorkArea()
    {
        var selfHwnd = new WindowInteropHelper(_companionWindow).Handle;
        if (selfHwnd == IntPtr.Zero) return;

        var workPx = GetMonitorWorkArea(selfHwnd);
        var dpi = GetDpiScale(_companionWindow);
        double workLeft = workPx.Left / dpi.X;
        double workTop = workPx.Top / dpi.Y;
        double workRight = workPx.Right / dpi.X;
        double workBottom = workPx.Bottom / dpi.Y;
        double workHeight = workBottom - workTop;

        double maxH = Math.Max(320, workHeight - 16);
        if (_companionWindow.Height > maxH)
        {
            _companionWindow.Height = maxH;
        }

        double maxLeft = Math.Max(workLeft + 6, workRight - _companionWindow.Width - 6);
        double clampedLeft = Math.Clamp(_companionWindow.Left, workLeft + 6, maxLeft);
        if (Math.Abs(_companionWindow.Left - clampedLeft) > 2.0)
        {
            _companionWindow.Left = clampedLeft;
        }

        double maxTop = Math.Max(workTop + 6, workBottom - _companionWindow.Height - 6);
        double clampedTop = Math.Clamp(_companionWindow.Top, workTop + 6, maxTop);
        if (Math.Abs(_companionWindow.Top - clampedTop) > 2.0)
        {
            _companionWindow.Top = clampedTop;
        }
    }

    public string? CheckEdgeSnapAfterDrag()
    {
        var selfHwnd = new WindowInteropHelper(_companionWindow).Handle;
        if (selfHwnd == IntPtr.Zero) return null;

        var workPx = GetMonitorWorkArea(selfHwnd);
        var dpi = GetDpiScale(_companionWindow);
        double workLeft = workPx.Left / dpi.X;
        double workRight = workPx.Right / dpi.X;

        if (workRight - (_companionWindow.Left + _companionWindow.Width) <= 42)
            return "right";
        if (_companionWindow.Left - workLeft <= 42)
            return "left";
        return null;
    }

    private static (double X, double Y) GetDpiScale(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi > 0)
            {
                double scale = dpi / 96.0;
                return (scale, scale);
            }
        }

        var source = PresentationSource.FromVisual(window);
        if (source?.CompositionTarget != null)
        {
            return (source.CompositionTarget.TransformToDevice.M11, source.CompositionTarget.TransformToDevice.M22);
        }
        return (1.0, 1.0);
    }

    private const uint GA_ROOT = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private void ApplyWindowBoundsAtomic(IntPtr selfHwnd, double targetLeft, double targetTop, double targetWidth, double targetHeight, double tolerance = 1.5)
    {
        bool changed = Math.Abs(_companionWindow.Left - targetLeft) > tolerance
            || Math.Abs(_companionWindow.Top - targetTop) > tolerance
            || Math.Abs(_companionWindow.Width - targetWidth) > tolerance
            || Math.Abs(_companionWindow.Height - targetHeight) > tolerance;
        if (!changed) return;

        var dpi = GetDpiScale(_companionWindow);
        int pxLeft = (int)Math.Round(targetLeft * dpi.X);
        int pxTop = (int)Math.Round(targetTop * dpi.Y);
        int pxWidth = Math.Max(1, (int)Math.Round(targetWidth * dpi.X));
        int pxHeight = Math.Max(1, (int)Math.Round(targetHeight * dpi.Y));
        SetWindowPos(selfHwnd, IntPtr.Zero, pxLeft, pxTop, pxWidth, pxHeight, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int DwmSetWindowAttributeInt(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
}
