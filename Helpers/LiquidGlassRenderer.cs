using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace TopBar.Helpers
{
    public sealed class LiquidGlassRenderResult
    {
        public WpfBrush BackgroundBrush { get; init; } = Brushes.Transparent;
        public bool UseDarkText { get; init; }
    }

    /// <summary>
    /// Bộ dựng hiệu ứng Kính Lỏng (Liquid Glass) kiểu giọt nước 3D thật cho WPF:
    /// Chụp trực tiếp vùng màn hình phía sau (BitBlt) ngay trước khi mở Popup,
    /// làm mờ sương nhẹ -> bẻ cong thấu kính lồi ở tâm &amp; khúc xạ mạnh quanh mép bo góc ->
    /// tán xạ sắc màu RGB dọc viền sáng -> phủ vệt phản chiếu Fresnel &amp; tự cân bằng độ tương phản chữ.
    /// </summary>
    public static class LiquidGlassRenderer
    {
        public static LiquidGlassRenderResult RenderForPopup(
            Popup popup,
            FrameworkElement? fallbackAnchor,
            double cornerRadiusDip,
            double dpiScale,
            WpfColor tintColor)
        {
            try
            {
                if (popup.Child is not FrameworkElement child)
                {
                    return FallbackGlass(tintColor);
                }

                // Đo kích thước thực của Popup trước khi mở để chụp đúng vùng nền phía sau
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double wDip = !double.IsNaN(child.Width) && child.Width > 0 ? child.Width : Math.Max(child.DesiredSize.Width, 180);
                double hDip = !double.IsNaN(child.Height) && child.Height > 0 ? child.Height : Math.Max(child.DesiredSize.Height, 60);

                int widthPx = Math.Clamp((int)Math.Round(wDip * dpiScale), 64, 960);
                int heightPx = Math.Clamp((int)Math.Round(hDip * dpiScale), 40, 820);

                FrameworkElement? target = popup.PlacementTarget as FrameworkElement ?? fallbackAnchor;
                NativeMethods.RECT monitor = AppBarHelper.GetPrimaryMonitorRect(out double actualDpi);
                if (dpiScale <= 0) dpiScale = actualDpi;

                int leftPx = monitor.Left + (monitor.Width - widthPx) / 2;
                int topPx = monitor.Top + (int)Math.Round(36 * dpiScale);

                if (target != null && target.IsLoaded)
                {
                    Point screenPt = target.PointToScreen(new Point(0, target.ActualHeight));
                    leftPx = (int)Math.Round(screenPt.X + popup.HorizontalOffset * dpiScale);
                    topPx = (int)Math.Round(screenPt.Y + popup.VerticalOffset * dpiScale);
                }

                // Kẹp tọa độ trong màn hình chính giống hành vi WPF Popup
                if (leftPx + widthPx > monitor.Right - 4) leftPx = monitor.Right - widthPx - 4;
                if (leftPx < monitor.Left + 4) leftPx = monitor.Left + 4;
                if (topPx + heightPx > monitor.Bottom - 4) topPx = monitor.Bottom - heightPx - 4;
                if (topPx < monitor.Top) topPx = monitor.Top;

                return RenderWaterDropFromScreen(leftPx, topPx, widthPx, heightPx, cornerRadiusDip, dpiScale, tintColor);
            }
            catch
            {
                return FallbackGlass(tintColor);
            }
        }

        public static LiquidGlassRenderResult RenderWaterDropFromScreen(
            int leftPx,
            int topPx,
            int widthPx,
            int heightPx,
            double cornerRadiusDip,
            double dpiScale,
            WpfColor tintColor)
        {
            byte[]? raw = CaptureScreenBgra(leftPx, topPx, widthPx, heightPx);
            if (raw == null || raw.Length < widthPx * heightPx * 4)
            {
                return FallbackGlass(tintColor);
            }

            // 1. Làm mờ sương mịn (2-pass separable box blur radius=3) để nền lỏng mượt như nước, không nhiễu chữ phía sau
            byte[] blurred = BoxBlurSeparable(raw, widthPx, heightPx, radius: 3);

            // Tính độ sáng trung bình để chọn màu chữ & độ trong mờ tối ưu
            long lumSum = 0;
            int stepSample = Math.Max(1, (widthPx * heightPx) / 600);
            int sampleCount = 0;
            for (int idx = 0; idx < widthPx * heightPx; idx += stepSample)
            {
                int o = idx * 4;
                lumSum += (blurred[o + 2] * 299 + blurred[o + 1] * 587 + blurred[o] * 114) / 1000;
                sampleCount++;
            }
            float avgLum = sampleCount > 0 ? (lumSum / (float)sampleCount) / 255f : 0.35f;
            bool useDarkText = avgLum > 0.56f;

            // 2. Tạo hiệu ứng thấu kính giọt nước 3D + tán xạ sắc màu RGB dọc mép kính
            byte[] dst = new byte[widthPx * heightPx * 4];
            float halfW = widthPx * 0.5f;
            float halfH = heightPx * 0.5f;
            float radiusPx = Math.Clamp((float)(cornerRadiusDip * dpiScale), 4f, Math.Min(halfW, halfH));
            float rimWidthPx = 24f * (float)Math.Max(1.0, dpiScale);
            float maxBendPx = 15f * (float)Math.Max(1.0, dpiScale);
            float dispPx = 2.6f * (float)Math.Max(1.0, dpiScale);
            float invHalfW = 1f / Math.Max(1f, halfW);
            float invHalfH = 1f / Math.Max(1f, halfH);

            // Pha nhẹ lớp sương pha lê trong suốt (KHÔNG đen đục!)
            float veilR = useDarkText ? 250f : Math.Min(255f, 215f + tintColor.R * 0.15f);
            float veilG = useDarkText ? 252f : Math.Min(255f, 226f + tintColor.G * 0.15f);
            float veilB = useDarkText ? 255f : Math.Min(255f, 245f + tintColor.B * 0.10f);
            float veilAlpha = useDarkText ? 0.28f : 0.13f;

            for (int y = 0; y < heightPx; y++)
            {
                float py = y + 0.5f - halfH;
                float qy = Math.Abs(py) - (halfH - radiusPx);

                for (int x = 0; x < widthPx; x++)
                {
                    float px = x + 0.5f - halfW;
                    float qx = Math.Abs(px) - (halfW - radiusPx);

                    // Signed distance từ tâm ra mép rounded-rect (< 0 là bên trong)
                    float mx = Math.Max(qx, 0f);
                    float my = Math.Max(qy, 0f);
                    float outsideLen = MathF.Sqrt(mx * mx + my * my);
                    float insideDistEdge = Math.Min(Math.Max(qx, qy), 0f) + outsideLen - radiusPx;

                    float distIn = -insideDistEdge;
                    int dstIdx = (y * widthPx + x) * 4;

                    if (distIn <= -0.5f)
                    {
                        dst[dstIdx] = 0;
                        dst[dstIdx + 1] = 0;
                        dst[dstIdx + 2] = 0;
                        dst[dstIdx + 3] = 0;
                        continue;
                    }

                    // Normal hướng từ mép vào tâm giọt nước
                    float nx, ny;
                    if (mx > 0f || my > 0f)
                    {
                        float invLen = outsideLen > 0.001f ? 1f / outsideLen : 0f;
                        nx = -MathF.Sign(px) * mx * invLen;
                        ny = -MathF.Sign(py) * my * invLen;
                    }
                    else if (qx > qy)
                    {
                        nx = -MathF.Sign(px);
                        ny = 0f;
                    }
                    else
                    {
                        nx = 0f;
                        ny = -MathF.Sign(py);
                    }

                    // 2a. Bẻ cong thấu kính lồi ở tâm + khúc xạ cong mạnh ở vành giọt nước
                    float u = Math.Clamp(distIn / rimWidthPx, 0f, 1f);
                    float rimSlope = (1f - u) * (1f - u);

                    // Tâm phóng đại nhẹ (~4%), rìa uốn cong mạnh dọc theo mép kính
                    float cx = x - px * 0.045f + nx * (maxBendPx * rimSlope);
                    float cy = y - py * 0.045f + ny * (maxBendPx * rimSlope);

                    // 2b. Tán xạ ánh sáng cầu vồng (chromatic aberration) ở rìa giọt nước
                    float chroma = dispPx * rimSlope;
                    float rx = cx + nx * chroma;
                    float ry = cy + ny * chroma;
                    float bx = cx - nx * chroma;
                    float by = cy - ny * chroma;

                    byte r = SampleChannel(blurred, widthPx, heightPx, rx, ry, 2);
                    byte g = SampleChannel(blurred, widthPx, heightPx, cx, cy, 1);
                    byte b = SampleChannel(blurred, widthPx, heightPx, bx, by, 0);

                    // 2c. Phủ phản chiếu sáng Fresnel (góc trên-trái sáng bóng, góc dưới-phải phản quang)
                    float normX = px * invHalfW;
                    float normY = py * invHalfH;
                    float specSpot = MathF.Exp(-((normX + 0.42f) * (normX + 0.42f) * 2.8f + (normY + 0.55f) * (normY + 0.55f) * 5.2f)) * 0.22f;
                    float fresnelEdge = rimSlope * (0.14f + Math.Max(0f, -(normX * 0.5f + normY * 0.8f)) * 0.22f);
                    float totalVeil = Math.Clamp(veilAlpha + specSpot + fresnelEdge, 0f, 0.72f);

                    float fr = r * (1f - totalVeil) + veilR * totalVeil;
                    float fg = g * (1f - totalVeil) + veilG * totalVeil;
                    float fb = b * (1f - totalVeil) + veilB * totalVeil;

                    // Anti-aliased outer edge alpha (2px feather)
                    float edgeAlpha = Math.Clamp((distIn + 0.5f) * 0.85f, 0f, 1f);
                    byte a = (byte)(edgeAlpha * 255f);

                    dst[dstIdx] = (byte)Math.Clamp(fb * edgeAlpha, 0f, 255f);
                    dst[dstIdx + 1] = (byte)Math.Clamp(fg * edgeAlpha, 0f, 255f);
                    dst[dstIdx + 2] = (byte)Math.Clamp(fr * edgeAlpha, 0f, 255f);
                    dst[dstIdx + 3] = a;
                }
            }

            BitmapSource bmp = BitmapSource.Create(
                widthPx,
                heightPx,
                96.0 * dpiScale,
                96.0 * dpiScale,
                PixelFormats.Pbgra32,
                null,
                dst,
                widthPx * 4);
            bmp.Freeze();

            var brush = new ImageBrush(bmp)
            {
                Stretch = Stretch.Fill
            };
            brush.Freeze();

            return new LiquidGlassRenderResult
            {
                BackgroundBrush = brush,
                UseDarkText = useDarkText
            };
        }

        private static byte SampleChannel(byte[] buf, int w, int h, float fx, float fy, int ch)
        {
            int x0 = Math.Clamp((int)fx, 0, w - 1);
            int y0 = Math.Clamp((int)fy, 0, h - 1);
            int x1 = Math.Clamp(x0 + 1, 0, w - 1);
            int y1 = Math.Clamp(y0 + 1, 0, h - 1);
            float tx = fx - MathF.Floor(fx);
            float ty = fy - MathF.Floor(fy);

            byte c00 = buf[(y0 * w + x0) * 4 + ch];
            byte c10 = buf[(y0 * w + x1) * 4 + ch];
            byte c01 = buf[(y1 * w + x0) * 4 + ch];
            byte c11 = buf[(y1 * w + x1) * 4 + ch];

            float top = c00 + (c10 - c00) * tx;
            float bot = c01 + (c11 - c01) * tx;
            return (byte)Math.Clamp(top + (bot - top) * ty, 0f, 255f);
        }

        private static byte[] BoxBlurSeparable(byte[] src, int w, int h, int radius)
        {
            byte[] tmp = new byte[src.Length];
            byte[] dst = new byte[src.Length];
            int window = radius * 2 + 1;

            // Horizontal pass
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w * 4;
                int sumB = 0, sumG = 0, sumR = 0;

                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(k, 0, w - 1);
                    int o = rowOff + sx * 4;
                    sumB += src[o];
                    sumG += src[o + 1];
                    sumR += src[o + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int outOff = rowOff + x * 4;
                    tmp[outOff] = (byte)(sumB / window);
                    tmp[outOff + 1] = (byte)(sumG / window);
                    tmp[outOff + 2] = (byte)(sumR / window);
                    tmp[outOff + 3] = 255;

                    int remX = Math.Clamp(x - radius, 0, w - 1);
                    int addX = Math.Clamp(x + radius + 1, 0, w - 1);
                    int remOff = rowOff + remX * 4;
                    int addOff = rowOff + addX * 4;

                    sumB += src[addOff] - src[remOff];
                    sumG += src[addOff + 1] - src[remOff + 1];
                    sumR += src[addOff + 2] - src[remOff + 2];
                }
            }

            // Vertical pass
            for (int x = 0; x < w; x++)
            {
                int colOff = x * 4;
                int sumB = 0, sumG = 0, sumR = 0;

                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(k, 0, h - 1);
                    int o = sy * w * 4 + colOff;
                    sumB += tmp[o];
                    sumG += tmp[o + 1];
                    sumR += tmp[o + 2];
                }

                for (int y = 0; y < h; y++)
                {
                    int outOff = y * w * 4 + colOff;
                    dst[outOff] = (byte)(sumB / window);
                    dst[outOff + 1] = (byte)(sumG / window);
                    dst[outOff + 2] = (byte)(sumR / window);
                    dst[outOff + 3] = 255;

                    int remY = Math.Clamp(y - radius, 0, h - 1);
                    int addY = Math.Clamp(y + radius + 1, 0, h - 1);
                    int remOff = remY * w * 4 + colOff;
                    int addOff = addY * w * 4 + colOff;

                    sumB += tmp[addOff] - tmp[remOff];
                    sumG += tmp[addOff + 1] - tmp[remOff + 1];
                    sumR += tmp[addOff + 2] - tmp[remOff + 2];
                }
            }

            return dst;
        }

        private static byte[]? CaptureScreenBgra(int leftPx, int topPx, int widthPx, int heightPx)
        {
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;

            try
            {
                memDc = NativeMethods.CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, widthPx, heightPx);
                if (hBitmap == IntPtr.Zero) return null;

                hOld = NativeMethods.SelectObject(memDc, hBitmap);
                if (!NativeMethods.BitBlt(memDc, 0, 0, widthPx, heightPx, screenDc, leftPx, topPx, NativeMethods.SRCCOPY))
                {
                    return null;
                }

                var bmi = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = widthPx,
                    biHeight = -heightPx, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                };

                byte[] pixels = new byte[widthPx * heightPx * 4];
                int lines = NativeMethods.GetDIBits(memDc, hBitmap, 0, (uint)heightPx, pixels, ref bmi, 0);
                return lines > 0 ? pixels : null;
            }
            finally
            {
                if (hOld != IntPtr.Zero && memDc != IntPtr.Zero) NativeMethods.SelectObject(memDc, hOld);
                if (hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static LiquidGlassRenderResult FallbackGlass(WpfColor tintColor)
        {
            var brush = new SolidColorBrush(WpfColor.FromArgb(0x4A, 0xFF, 0xFF, 0xFF));
            brush.Freeze();
            return new LiquidGlassRenderResult
            {
                BackgroundBrush = brush,
                UseDarkText = false
            };
        }
    }
}
