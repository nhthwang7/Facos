using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using TopBar.Models;
using TopBar.Services;
using WpfColor = System.Windows.Media.Color;
using WpfWindow = System.Windows.Window;

namespace TopBar.Helpers
{
    /// <summary>
    /// Tiện ích cấu hình cửa sổ Win32/WPF: ẩn khỏi Alt+Tab (WS_EX_TOOLWINDOW),
    /// không cướp focus (WS_EX_NOACTIVATE), nền kính mờ / kính lỏng 3D và theo dõi HWND nội bộ.
    /// </summary>
    public static class WindowHelper
    {
        private static readonly object HwndLock = new object();
        private static readonly HashSet<IntPtr> InternalWindowHandles = new HashSet<IntPtr>();

        public static void RegisterInternalWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (HwndLock)
            {
                InternalWindowHandles.Add(hwnd);
            }
        }

        public static void UnregisterInternalWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (HwndLock)
            {
                InternalWindowHandles.Remove(hwnd);
            }
        }

        public static bool IsInternalWindow(IntPtr hwnd)
        {
            lock (HwndLock)
            {
                return InternalWindowHandles.Contains(hwnd);
            }
        }

        public static IntPtr ConfigureToolWindow(WpfWindow window, bool noActivate = false)
        {
            IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
            RegisterInternalWindow(hwnd);

            int exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt32();
            exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
            exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
            if (noActivate)
            {
                exStyle |= NativeMethods.WS_EX_NOACTIVATE;
            }

            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);

            return hwnd;
        }

        /// <summary>
        /// Áp dụng nền cho thanh TopBar:
        /// - LiquidGlass hoặc BarTheme == Transparent: TopBar giữ nền trong suốt (chỉ bảng mở rộng có kính lỏng 3D).
        /// - Blur: nền kính mờ Acrylic.
        /// - Simple: màu nền bình thường, tiết kiệm GPU/RAM tối đa.
        /// </summary>
        public static bool ApplyBarBackdrop(
            WpfWindow window,
            GlassEffectMode glassMode,
            BarThemeMode themeMode,
            BarGeometryMode geometryMode,
            WpfColor tintColor,
            bool isLightTheme)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
                HwndSource? source = HwndSource.FromHwnd(hwnd);
                if (source?.CompositionTarget != null)
                {
                    source.CompositionTarget.BackgroundColor = Colors.Transparent;
                }

                var margins = new NativeMethods.MARGINS
                {
                    LeftWidth = -1,
                    RightWidth = -1,
                    TopHeight = -1,
                    BottomHeight = -1
                };
                NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                int darkMode = isLightTheme ? 0 : 1;
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                // Khi Floating: không dùng DWM blur hình chữ nhật ở HWND để giữ viền bo góc sạch
                if (geometryMode == BarGeometryMode.Floating ||
                    glassMode == GlassEffectMode.LiquidGlass ||
                    themeMode == BarThemeMode.Transparent)
                {
                    ClearDwmAndAccent(hwnd);
                    var bg = geometryMode == BarGeometryMode.Floating
                        ? new SolidColorBrush(WpfColor.FromArgb(0x01, 0x00, 0x00, 0x00))
                        : new SolidColorBrush(WpfColor.FromArgb(0x01, 0x00, 0x00, 0x00));
                    bg.Freeze();
                    window.Background = bg;
                    return true;
                }

                if (glassMode == GlassEffectMode.Simple)
                {
                    ClearDwmAndAccent(hwnd);
                    var solidBrush = new SolidColorBrush(WpfColor.FromArgb(0xED, tintColor.R, tintColor.G, tintColor.B));
                    solidBrush.Freeze();
                    window.Background = solidBrush;
                    return false;
                }

                // Blur mode
                window.Background = Brushes.Transparent;
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
                {
                    int backdrop = NativeMethods.DWMSBT_TRANSIENTWINDOW;
                    if (NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0)
                    {
                        return true;
                    }
                }

                ApplyWin10Acrylic(hwnd, tintColor);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không bật được nền DWM cho TopBar: {ex.Message}");
            }

            var fallback = new SolidColorBrush(WpfColor.FromArgb(0xE6, tintColor.R, tintColor.G, tintColor.B));
            fallback.Freeze();
            window.Background = fallback;
            return false;
        }

        /// <summary>
        /// Cấu hình cửa sổ SettingsWindow dùng nền tối gốc của Windows 11 (không AllowsTransparency, không DropShadowEffect)
        /// để tránh phình RAM thêm hàng trăm MB từ layered bitmap surface.
        /// </summary>
        public static void ApplyNativeDarkRoundedWindow(WpfWindow window)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
                int darkMode = 1;
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    int roundPref = 2; // DWMWCP_ROUND
                    NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
                }

                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
                {
                    HwndSource? source = HwndSource.FromHwnd(hwnd);
                    if (source?.CompositionTarget != null)
                    {
                        source.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }
                    var margins = new NativeMethods.MARGINS { LeftWidth = -1, RightWidth = -1, TopHeight = -1, BottomHeight = -1 };
                    NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                    int mica = NativeMethods.DWMSBT_MAINWINDOW;
                    NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
                    window.Background = Brushes.Transparent;
                }
            }
            catch { }
        }

        /// <summary>
        /// Áp dụng kính lỏng (làm mờ nền phía sau nhìn xuyên qua + bo góc Win11) cho Popup mở rộng.
        /// </summary>
        public static void ApplyPopupGlass(Popup popup, GlassEffectMode glassMode, WpfColor tintColor)
        {
            if (popup.Child == null) return;
            if (PresentationSource.FromVisual(popup.Child) is not HwndSource src) return;

            IntPtr hwnd = src.Handle;
            if (hwnd == IntPtr.Zero) return;

            try
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                {
                    int roundPref = 2; // DWMWCP_ROUND
                    NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
                }

                if (glassMode == GlassEffectMode.LiquidGlass)
                {
                    // Kính lỏng sử dụng nền thấu kính giọt nước khúc xạ trực tiếp (LiquidGlassRenderer),
                    // nên TẮT lớp phủ Acrylic tối màu của Windows 10 để giữ độ trong suốt pha lê rực sáng.
                    DisableWin10Accent(hwnd);
                }
                else if (glassMode == GlassEffectMode.Blur)
                {
                    var blurTint = WpfColor.FromArgb(0x88, tintColor.R, tintColor.G, tintColor.B);
                    ApplyWin10Acrylic(hwnd, blurTint);
                }
                else
                {
                    DisableWin10Accent(hwnd);
                }
            }
            catch { }
        }

        /// <summary>
        /// Tạo viền tán xạ ánh sáng kiểu giọt nước 3D cho Popup khi chọn Kính lỏng (LiquidGlass).
        /// </summary>
        public static Brush CreatePopupBorderBrush(GlassEffectMode glassMode, bool isLight)
        {
            if (glassMode != GlassEffectMode.LiquidGlass)
            {
                var simple = new SolidColorBrush(isLight
                    ? WpfColor.FromArgb(0x36, 0x00, 0x00, 0x00)
                    : WpfColor.FromArgb(0x42, 0xFF, 0xFF, 0xFF));
                simple.Freeze();
                return simple;
            }

            // Viền tán xạ ánh sáng kiểu Apple Liquid Glass (góc ~165°: trắng 90% -> 10% -> 3% -> 55%)
            var rim = new LinearGradientBrush
            {
                StartPoint = new Point(0.15, 0),
                EndPoint = new Point(0.85, 1)
            };
            rim.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), 0.0));
            rim.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0.35));
            rim.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x08, 0xFF, 0xFF, 0xFF), 0.60));
            rim.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x8C, 0xFF, 0xFF, 0xFF), 1.0));
            rim.Freeze();
            return rim;
        }

        /// <summary>
        /// Tạo Brush viền riêng cho thanh TopBar (Không viền / Viền mảnh / Viền kính 3D / Màu nhấn / Tùy chỉnh).
        /// </summary>
        public static Brush CreateBarBorderBrush(
            BarBorderMode borderMode,
            GlassEffectMode glassMode,
            WpfColor customColor,
            WpfColor accentColor,
            bool isLight)
        {
            switch (borderMode)
            {
                case BarBorderMode.None:
                    return Brushes.Transparent;

                case BarBorderMode.LiquidRim:
                    return CreatePopupBorderBrush(GlassEffectMode.LiquidGlass, isLight);

                case BarBorderMode.AccentGlow:
                    var glow = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0),
                        EndPoint = new Point(1, 0)
                    };
                    glow.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x45, accentColor.R, accentColor.G, accentColor.B), 0.0));
                    glow.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0xD8, accentColor.R, accentColor.G, accentColor.B), 0.5));
                    glow.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x45, accentColor.R, accentColor.G, accentColor.B), 1.0));
                    glow.Freeze();
                    return glow;

                case BarBorderMode.Custom:
                    var customBrush = new SolidColorBrush(customColor);
                    customBrush.Freeze();
                    return customBrush;

                default: // Hairline
                    WpfColor hairColor = isLight
                        ? WpfColor.FromArgb(0x28, 0x00, 0x00, 0x00)
                        : WpfColor.FromArgb(glassMode == GlassEffectMode.LiquidGlass ? (byte)0x38 : (byte)0x26, 0xFF, 0xFF, 0xFF);
                    var hair = new SolidColorBrush(hairColor);
                    hair.Freeze();
                    return hair;
            }
        }

        private static void ClearDwmAndAccent(IntPtr hwnd)
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                int none = NativeMethods.DWMSBT_NONE;
                NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
            }
            DisableWin10Accent(hwnd);
        }

        private static void ApplyWin10Acrylic(IntPtr hwnd, WpfColor tint)
        {
            uint abgr = ((uint)tint.A << 24) | ((uint)tint.B << 16) | ((uint)tint.G << 8) | tint.R;
            var accent = new NativeMethods.AccentPolicy
            {
                AccentState = NativeMethods.ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = abgr
            };

            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new NativeMethods.WindowCompositionAttributeData
                {
                    Attribute = NativeMethods.WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr
                };
                NativeMethods.SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static void DisableWin10Accent(IntPtr hwnd)
        {
            var accent = new NativeMethods.AccentPolicy { AccentState = NativeMethods.ACCENT_DISABLED };
            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new NativeMethods.WindowCompositionAttributeData
                {
                    Attribute = NativeMethods.WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr
                };
                NativeMethods.SetWindowCompositionAttribute(hwnd, ref data);
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        /// <summary>
        /// Thu hồi bộ nhớ không sử dụng và thu gọn Working Set để giữ RAM ổn định dưới mức tối đa.
        /// </summary>
        public static void TrimProcessMemory(bool compactLoh = false)
        {
            try
            {
                if (compactLoh)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                else
                {
                    GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
                }

                using Process proc = Process.GetCurrentProcess();
                NativeMethods.SetProcessWorkingSetSize(proc.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }
    }
}
