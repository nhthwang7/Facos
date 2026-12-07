using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using TopBar.Services;

namespace TopBar.Helpers
{
    /// <summary>
    /// Cạnh màn hình nơi đặt AppBar.
    /// </summary>
    public enum AppBarEdge : uint
    {
        Left = NativeMethods.ABE_LEFT,
        Top = NativeMethods.ABE_TOP,
        Right = NativeMethods.ABE_RIGHT,
        Bottom = NativeMethods.ABE_BOTTOM
    }

    /// <summary>
    /// Quản lý đăng ký AppBar (SHAppBarMessage) dùng chung cho thanh trên (Top) và Dock (Bottom),
    /// giúp cửa sổ maximize của các ứng dụng khác không đè lên thanh/Dock.
    /// Tính toán vị trí theo MONITORINFO và DPI thực tế (không dùng SystemParameters).
    /// </summary>
    public sealed class AppBarHelper : IDisposable
    {
        private static readonly uint AppBarCallbackMsg = NativeMethods.RegisterWindowMessage("TopBar_AppBar_Callback_Msg");

        private HwndSource? _hwndSource;
        private IntPtr _hwnd;
        private AppBarEdge _edge;
        private double _thicknessDip;
        private bool _autoPositionWindow;
        private bool _isRegistered;
        private bool _isUpdatingPosition;
        private bool _disposed;

        /// <summary>
        /// Kích hoạt khi Windows yêu cầu AppBar cập nhật lại vị trí (ABN_POSCHANGED) hoặc sau mỗi lần tính lại vùng.
        /// Tham số là vùng RECT (pixel vật lý) đã được hệ thống cấp cho AppBar.
        /// </summary>
        public event Action<NativeMethods.RECT>? PositionUpdated;

        /// <summary>
        /// Kích hoạt khi Windows gửi ABN_FULLSCREENAPP (có/không có app fullscreen).
        /// </summary>
        public event Action<bool>? FullscreenAppChanged;

        /// <summary>
        /// Cho biết AppBar hiện có đang đăng ký với Shell hay không.
        /// </summary>
        public bool IsRegistered => _isRegistered;

        /// <summary>
        /// Vùng chữ nhật cuối cùng (pixel vật lý) được cấp bởi ABM_SETPOS.
        /// </summary>
        public NativeMethods.RECT LastReservedRect { get; private set; }

        /// <summary>
        /// Đăng ký cửa sổ làm AppBar trên màn hình chính.
        /// </summary>
        /// <param name="window">Cửa sổ WPF cần đăng ký.</param>
        /// <param name="edge">Cạnh màn hình (Top hoặc Bottom).</param>
        /// <param name="thicknessDip">Độ dày vùng giữ chỗ tính theo DIP (vd 30 cho thanh trên, 72 cho Dock).</param>
        /// <param name="autoPositionWindow">
        /// True nếu muốn AppBarHelper tự đặt vị trí/kích thước cửa sổ khớp với vùng giữ chỗ (BarWindow).
        /// False nếu cửa sổ có kích thước lớn hơn vùng giữ chỗ (vd DockWindow cần khoảng trống phía trên để phóng to icon).
        /// </param>
        public void Register(Window window, AppBarEdge edge, double thicknessDip, bool autoPositionWindow = true)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(AppBarHelper));
            }

            if (window == null)
            {
                throw new ArgumentNullException(nameof(window));
            }

            if (_isRegistered)
            {
                Unregister();
            }

            _edge = edge;
            _thicknessDip = thicknessDip;
            _autoPositionWindow = autoPositionWindow;

            var helper = new WindowInteropHelper(window);
            _hwnd = helper.EnsureHandle();
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            if (_hwndSource == null)
            {
                throw new InvalidOperationException("Không lấy được HwndSource cho cửa sổ AppBar.");
            }

            _hwndSource.AddHook(WndProc);

            var abd = new NativeMethods.APPBARDATA
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
                hWnd = _hwnd,
                uCallbackMessage = AppBarCallbackMsg
            };

            NativeMethods.SHAppBarMessage(NativeMethods.ABM_NEW, ref abd);
            _isRegistered = true;

            UpdatePosition(_thicknessDip);
        }

        /// <summary>
        /// Cập nhật lại vị trí và vùng giữ chỗ AppBar theo DPI thực tế của màn hình chính.
        /// </summary>
        public void UpdatePosition(double? newThicknessDip = null)
        {
            if (!_isRegistered || _hwnd == IntPtr.Zero || _isUpdatingPosition)
            {
                return;
            }

            _isUpdatingPosition = true;
            try
            {
                if (newThicknessDip.HasValue)
                {
                    _thicknessDip = newThicknessDip.Value;
                }

                NativeMethods.RECT monitorRect = GetPrimaryMonitorRect(out double dpiScale);
                int thicknessPx = Math.Max(1, (int)Math.Round(_thicknessDip * dpiScale));

                var abd = new NativeMethods.APPBARDATA
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
                    hWnd = _hwnd,
                    uEdge = (uint)_edge,
                    rc = monitorRect
                };

                // Hỏi Shell vùng khả dụng để tránh đè lên taskbar/AppBar khác
                NativeMethods.SHAppBarMessage(NativeMethods.ABM_QUERYPOS, ref abd);

                // Điều chỉnh cạnh đối diện để giữ đúng độ dày mong muốn
                switch (_edge)
                {
                    case AppBarEdge.Top:
                        abd.rc.Bottom = abd.rc.Top + thicknessPx;
                        break;
                    case AppBarEdge.Bottom:
                        abd.rc.Top = abd.rc.Bottom - thicknessPx;
                        break;
                    case AppBarEdge.Left:
                        abd.rc.Right = abd.rc.Left + thicknessPx;
                        break;
                    case AppBarEdge.Right:
                        abd.rc.Left = abd.rc.Right - thicknessPx;
                        break;
                }

                // Khóa vùng giữ chỗ với Shell
                NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETPOS, ref abd);
                LastReservedRect = abd.rc;

                if (_autoPositionWindow)
                {
                    NativeMethods.SetWindowPos(
                        _hwnd,
                        NativeMethods.HWND_TOPMOST,
                        abd.rc.Left,
                        abd.rc.Top,
                        abd.rc.Width,
                        abd.rc.Height,
                        NativeMethods.SWP_NOACTIVATE);
                }

                PositionUpdated?.Invoke(abd.rc);
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi cập nhật vị trí AppBar.", ex);
            }
            finally
            {
                _isUpdatingPosition = false;
            }
        }

        /// <summary>
        /// Gỡ bỏ AppBar khỏi Shell (ABM_REMOVE). Dùng khi tạm ẩn hoặc thoát ứng dụng.
        /// </summary>
        public void Unregister()
        {
            if (!_isRegistered)
            {
                return;
            }

            try
            {
                if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
                {
                    var abd = new NativeMethods.APPBARDATA
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
                        hWnd = _hwnd
                    };
                    NativeMethods.SHAppBarMessage(NativeMethods.ABM_REMOVE, ref abd);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi ABM_REMOVE khi gỡ AppBar.", ex);
            }
            finally
            {
                if (_hwndSource != null)
                {
                    _hwndSource.RemoveHook(WndProc);
                    _hwndSource = null;
                }

                _isRegistered = false;
                _hwnd = IntPtr.Zero;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == (int)AppBarCallbackMsg)
            {
                int notification = wParam.ToInt32();
                if (notification == NativeMethods.ABN_POSCHANGED)
                {
                    UpdatePosition();
                }
                else if (notification == NativeMethods.ABN_FULLSCREENAPP)
                {
                    bool isFullscreen = lParam != IntPtr.Zero;
                    FullscreenAppChanged?.Invoke(isFullscreen);
                }
            }

            return IntPtr.Zero;
        }

        /// <summary>
        /// Lấy kích thước pixel vật lý và hệ số DPI của màn hình chính.
        /// </summary>
        public static NativeMethods.RECT GetPrimaryMonitorRect(out double dpiScale)
        {
            IntPtr hMonitor = NativeMethods.MonitorFromPoint(
                new NativeMethods.POINT { X = 0, Y = 0 },
                NativeMethods.MONITOR_DEFAULTTOPRIMARY);

            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };

            if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
            {
                dpiScale = 1.0;
                return new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
            }

            dpiScale = GetMonitorDpiScale(hMonitor);
            return mi.rcMonitor;
        }

        /// <summary>
        /// Lấy hệ số tỷ lệ DPI (1.0 = 96 DPI) của một màn hình cụ thể.
        /// </summary>
        public static double GetMonitorDpiScale(IntPtr hMonitor)
        {
            try
            {
                int hr = NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out uint _);
                if (hr == 0 && dpiX > 0)
                {
                    return dpiX / 96.0;
                }
            }
            catch
            {
                // Fallback về 96 DPI nếu API không khả dụng
            }

            return 1.0;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Unregister();
            _disposed = true;
        }
    }
}
