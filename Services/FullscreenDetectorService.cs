using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using TopBar.Helpers;

namespace TopBar.Services
{
    /// <summary>
    /// Phát hiện khi cửa sổ foreground đang ở chế độ toàn màn hình (Fullscreen) trên màn hình chính.
    /// Dùng SetWinEventHook (debounce ~150ms); chỉ fallback sang DispatcherTimer 1 giây nếu hook thất bại.
    /// </summary>
    public sealed class FullscreenDetectorService : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _debounceTimer;
        private DispatcherTimer? _fallbackTimer;

        // Giữ delegate trong field để tránh bị GC thu hồi gây crash khi native gọi callback
        private readonly NativeMethods.WinEventDelegate _winEventProc;
        private IntPtr _foregroundHook;
        private IntPtr _locationHook;
        private bool _isFullscreenOnPrimary;
        private bool _disposed;

        /// <summary>
        /// Kích hoạt khi trạng thái Fullscreen trên màn hình chính thay đổi.
        /// </summary>
        public event Action<bool>? FullscreenOnPrimaryChanged;

        public bool IsFullscreenOnPrimary => _isFullscreenOnPrimary;

        public FullscreenDetectorService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _winEventProc = OnWinEvent;

            _debounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _debounceTimer.Tick += (_, _) =>
            {
                _debounceTimer.Stop();
                EvaluateNow();
            };

            StartMonitoring();
        }

        private void StartMonitoring()
        {
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);

            _locationHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);

            if (_foregroundHook == IntPtr.Zero || _locationHook == IntPtr.Zero)
            {
                Logger.Warn("Cài đặt WinEventHook cho FullscreenDetector thất bại, dùng fallback DispatcherTimer 1 giây.");
                CleanupHooks();
                _fallbackTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _fallbackTimer.Tick += (_, _) => EvaluateNow();
                _fallbackTimer.Start();
            }

            EvaluateNow();
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_disposed) return;

            // Chỉ xử lý sự kiện cấp cửa sổ (OBJID_WINDOW == 0)
            if (idObject != 0 || hwnd == IntPtr.Zero) return;

            if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (hwnd != fg) return;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _debounceTimer.Stop();
                _debounceTimer.Start();
            });
        }

        /// <summary>
        /// Kiểm tra ngay lập tức xem màn hình chính có đang bị phủ fullscreen hay không.
        /// </summary>
        public void EvaluateNow()
        {
            if (_disposed) return;

            bool fullscreenNow = CheckFullscreenOnPrimary();
            if (fullscreenNow != _isFullscreenOnPrimary)
            {
                _isFullscreenOnPrimary = fullscreenNow;
                FullscreenOnPrimaryChanged?.Invoke(fullscreenNow);
            }
        }

        private static bool CheckFullscreenOnPrimary()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero || !NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
            {
                return false;
            }

            if (WindowHelper.IsInternalWindow(fg))
            {
                return false;
            }

            string className = NativeMethods.GetWindowClassName(fg);
            if (className == "Progman" ||
                className == "WorkerW" ||
                className == "Shell_TrayWnd" ||
                className == "Shell_SecondaryTrayWnd" ||
                className == "Windows.UI.Core.CoreWindow")
            {
                return false;
            }

            // Kiểm tra cửa sổ đang nằm trên màn hình nào; nếu ở màn hình phụ thì KHÔNG ẩn thanh trên/Dock
            IntPtr primaryMonitor = NativeMethods.MonitorFromPoint(
                new NativeMethods.POINT { X = 0, Y = 0 },
                NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            IntPtr windowMonitor = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);

            if (windowMonitor != primaryMonitor)
            {
                return false;
            }

            if (!NativeMethods.GetWindowRect(fg, out NativeMethods.RECT winRect))
            {
                return false;
            }

            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            if (!NativeMethods.GetMonitorInfoW(windowMonitor, ref mi))
            {
                return false;
            }

            // Phủ kín toàn bộ monitor (sai số tối đa 1px do làm tròn DPI)
            bool coversMonitor =
                winRect.Left <= mi.rcMonitor.Left + 1 &&
                winRect.Top <= mi.rcMonitor.Top + 1 &&
                winRect.Right >= mi.rcMonitor.Right - 1 &&
                winRect.Bottom >= mi.rcMonitor.Bottom - 1;

            if (coversMonitor)
            {
                return true;
            }

            // Kết hợp SHQueryUserNotificationState cho game D3D hoặc chế độ trình chiếu
            if (NativeMethods.SHQueryUserNotificationState(out var state) == 0)
            {
                if (state == NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                    state == NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
                {
                    return true;
                }
            }

            return false;
        }

        private void CleanupHooks()
        {
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }

            if (_locationHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_locationHook);
                _locationHook = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _debounceTimer.Stop();
            _fallbackTimer?.Stop();
            CleanupHooks();
        }
    }
}
