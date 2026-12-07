using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingCopyPixelOperation = System.Drawing.CopyPixelOperation;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingSize = System.Drawing.Size;

namespace TopBar.Helpers
{
    /// <summary>
    /// Kết quả chụp một màn hình vào RAM (dùng cho tính năng Dịch màn hình).
    /// Người gọi chịu trách nhiệm Dispose() đối tượng Bitmap sau khi dùng xong.
    /// </summary>
    public sealed class ScreenCaptureResult : IDisposable
    {
        public DrawingBitmap Bitmap { get; }
        public NativeMethods.RECT MonitorPhysicalBounds { get; }
        public double DpiScale { get; }

        public ScreenCaptureResult(DrawingBitmap bitmap, NativeMethods.RECT monitorPhysicalBounds, double dpiScale)
        {
            Bitmap = bitmap;
            MonitorPhysicalBounds = monitorPhysicalBounds;
            DpiScale = dpiScale;
        }

        public void Dispose()
        {
            Bitmap.Dispose();
        }
    }

    /// <summary>
    /// Tiện ích chụp màn hình dùng chung cho Menu 4 (lưu file) và Dịch màn hình (giữ trong RAM).
    /// Sử dụng pixel vật lý thực tế theo PerMonitorV2 DPI.
    /// </summary>
    public static class ScreenCaptureHelper
    {
        /// <summary>
        /// Lấy vùng tọa độ pixel vật lý bao trùm toàn bộ các màn hình đang kết nối.
        /// </summary>
        public static NativeMethods.RECT GetVirtualScreenPhysicalBounds()
        {
            int left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            int top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
            int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

            return new NativeMethods.RECT
            {
                Left = left,
                Top = top,
                Right = left + width,
                Bottom = top + height
            };
        }

        /// <summary>
        /// Lấy thông tin vùng pixel vật lý và hệ số DPI của màn hình đang chứa con trỏ chuột.
        /// </summary>
        public static (NativeMethods.RECT Bounds, double DpiScale) GetMonitorAtCursor()
        {
            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            IntPtr hMonitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);

            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };

            if (!NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
            {
                NativeMethods.RECT primary = AppBarHelper.GetPrimaryMonitorRect(out double primaryScale);
                return (primary, primaryScale);
            }

            double scale = AppBarHelper.GetMonitorDpiScale(hMonitor);
            return (mi.rcMonitor, scale);
        }

        /// <summary>
        /// Chụp một vùng chữ nhật theo tọa độ pixel vật lý vào Bitmap trong RAM.
        /// Người gọi phải tự Dispose Bitmap trả về.
        /// </summary>
        public static DrawingBitmap CapturePhysicalRect(NativeMethods.RECT bounds)
        {
            int width = Math.Max(1, bounds.Width);
            int height = Math.Max(1, bounds.Height);

            var bitmap = new DrawingBitmap(width, height, DrawingPixelFormat.Format32bppArgb);
            try
            {
                using (DrawingGraphics g = DrawingGraphics.FromImage(bitmap))
                {
                    g.CopyFromScreen(
                        bounds.Left,
                        bounds.Top,
                        0,
                        0,
                        new DrawingSize(width, height),
                        DrawingCopyPixelOperation.SourceCopy);
                }

                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Ẩn các cửa sổ TopBar ~100ms, chụp màn hình đang chứa con trỏ chuột vào RAM (không ghi đĩa), rồi hiện lại.
        /// </summary>
        public static async Task<ScreenCaptureResult> CaptureMonitorAtCursorAsync(
            Action? hideOverlayUi,
            Action? showOverlayUi,
            int settleDelayMs = 110)
        {
            (NativeMethods.RECT bounds, double dpiScale) = GetMonitorAtCursor();

            hideOverlayUi?.Invoke();
            try
            {
                await Task.Delay(settleDelayMs);
                DrawingBitmap bitmap = CapturePhysicalRect(bounds);
                return new ScreenCaptureResult(bitmap, bounds, dpiScale);
            }
            finally
            {
                showOverlayUi?.Invoke();
            }
        }

        /// <summary>
        /// Ẩn các cửa sổ TopBar ~100ms, chụp toàn bộ màn hình ảo và lưu ngay vào Pictures\Screenshots\Screenshot_yyyyMMdd_HHmmss.png.
        /// </summary>
        public static async Task<string> CaptureVirtualScreenAndSaveAsync(
            Action? hideOverlayUi,
            Action? showOverlayUi,
            int settleDelayMs = 110)
        {
            NativeMethods.RECT virtualBounds = GetVirtualScreenPhysicalBounds();

            hideOverlayUi?.Invoke();
            DrawingBitmap? bitmap = null;
            try
            {
                await Task.Delay(settleDelayMs);
                bitmap = CapturePhysicalRect(virtualBounds);
            }
            finally
            {
                showOverlayUi?.Invoke();
            }

            using (bitmap)
            {
                string picturesDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                string screenshotsDir = Path.Combine(picturesDir, "Screenshots");
                Directory.CreateDirectory(screenshotsDir);

                string baseName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}";
                string filePath = Path.Combine(screenshotsDir, $"{baseName}.png");

                // Tránh ghi đè nếu người dùng chụp 2 lần trong cùng 1 giây
                int counter = 1;
                while (File.Exists(filePath))
                {
                    filePath = Path.Combine(screenshotsDir, $"{baseName}_{counter}.png");
                    counter++;
                }

                bitmap.Save(filePath, DrawingImageFormat.Png);
                return filePath;
            }
        }
    }
}
