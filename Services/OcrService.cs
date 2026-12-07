using System;
using System.Collections.Generic;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingImageLockMode = System.Drawing.Imaging.ImageLockMode;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingRectangle = System.Drawing.Rectangle;
using WpfRect = System.Windows.Rect;

namespace TopBar.Services
{
    public sealed class OcrTextBlock
    {
        public string Text { get; init; } = string.Empty;
        public WpfRect BoundsPx { get; set; }
        public string TranslatedText { get; set; } = string.Empty;
    }

    public sealed class OcrMissingLanguageException : Exception
    {
        public OcrMissingLanguageException(string languageTag)
            : base($"Chưa cài gói OCR '{languageTag}'.\n" +
                   $"Cách cài:\n" +
                   $"1) Mở Cài đặt → Thời gian & ngôn ngữ → Ngôn ngữ & khu vực → thêm English (United States)\n" +
                   $"2) Hoặc chạy PowerShell (Admin):\n" +
                   $"Add-WindowsCapability -Online -Name \"Language.OCR~~~{languageTag}~~~0.0.1.0\"")
        {
        }
    }

    /// <summary>
    /// Nhận dạng chữ offline bằng Windows.Media.Ocr (tạo OcrEngine lười khi dùng và giải phóng ngay sau đó).
    /// Tự xử lý giới hạn kích thước ảnh MaxImageDimension và gom các dòng sát nhau thành đoạn văn.
    /// </summary>
    public sealed class OcrService
    {
        private readonly SettingsService _settingsService;

        public OcrService(SettingsService settingsService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        }

        public async Task<List<OcrTextBlock>> RecognizeBlocksAsync(DrawingBitmap sourceBitmap, CancellationToken ct)
        {
            string langTag = string.IsNullOrWhiteSpace(_settingsService.Current.OcrLanguage)
                ? "en-US"
                : _settingsService.Current.OcrLanguage;

            Language lang;
            try
            {
                lang = new Language(langTag);
            }
            catch
            {
                lang = new Language("en-US");
                langTag = "en-US";
            }

            if (!OcrEngine.IsLanguageSupported(lang))
            {
                throw new OcrMissingLanguageException(langTag);
            }

            OcrEngine? engine = OcrEngine.TryCreateFromLanguage(lang);
            if (engine == null)
            {
                throw new OcrMissingLanguageException(langTag);
            }

            // Xử lý giới hạn kích thước tối đa của OcrEngine (MaxImageDimension)
            int maxDim = (int)OcrEngine.MaxImageDimension;
            double scaleBack = 1.0;
            DrawingBitmap bitmapToOcr = sourceBitmap;
            bool ownsResizedBitmap = false;

            if (sourceBitmap.Width > maxDim || sourceBitmap.Height > maxDim)
            {
                double ratio = Math.Min((double)maxDim / sourceBitmap.Width, (double)maxDim / sourceBitmap.Height);
                int newW = Math.Max(1, (int)Math.Floor(sourceBitmap.Width * ratio));
                int newH = Math.Max(1, (int)Math.Floor(sourceBitmap.Height * ratio));
                scaleBack = (double)sourceBitmap.Width / newW;

                bitmapToOcr = new DrawingBitmap(newW, newH, DrawingPixelFormat.Format32bppPArgb);
                ownsResizedBitmap = true;
                using (DrawingGraphics g = DrawingGraphics.FromImage(bitmapToOcr))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(sourceBitmap, 0, 0, newW, newH);
                }
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                using SoftwareBitmap softBmp = ConvertToSoftwareBitmap(bitmapToOcr);
                OcrResult result = await engine.RecognizeAsync(softBmp).AsTask(ct).ConfigureAwait(false);
                return MergeLinesIntoParagraphBlocks(result, scaleBack);
            }
            finally
            {
                if (ownsResizedBitmap)
                {
                    bitmapToOcr.Dispose();
                }
                // Giải phóng tham chiếu OcrEngine để không giữ bộ nhớ nhận dạng khi không dùng
                engine = null;
            }
        }

        private static SoftwareBitmap ConvertToSoftwareBitmap(DrawingBitmap bmp)
        {
            var rect = new DrawingRectangle(0, 0, bmp.Width, bmp.Height);
            var bmpData = bmp.LockBits(rect, DrawingImageLockMode.ReadOnly, DrawingPixelFormat.Format32bppPArgb);
            try
            {
                int byteCount = Math.Abs(bmpData.Stride) * bmp.Height;
                byte[] pixels = new byte[byteCount];

                if (bmpData.Stride == bmp.Width * 4)
                {
                    Marshal.Copy(bmpData.Scan0, pixels, 0, byteCount);
                }
                else
                {
                    int rowBytes = bmp.Width * 4;
                    byte[] packed = new byte[rowBytes * bmp.Height];
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        IntPtr rowPtr = IntPtr.Add(bmpData.Scan0, y * bmpData.Stride);
                        Marshal.Copy(rowPtr, packed, y * rowBytes, rowBytes);
                    }
                    pixels = packed;
                }

                var buffer = CryptographicBuffer.CreateFromByteArray(pixels);
                return SoftwareBitmap.CreateCopyFromBuffer(
                    buffer,
                    BitmapPixelFormat.Bgra8,
                    bmp.Width,
                    bmp.Height,
                    BitmapAlphaMode.Premultiplied);
            }
            finally
            {
                bmp.UnlockBits(bmpData);
            }
        }

        private static List<OcrTextBlock> MergeLinesIntoParagraphBlocks(OcrResult ocrResult, double scaleBack)
        {
            var rawLines = new List<(string Text, WpfRect Bounds)>();
            foreach (OcrLine line in ocrResult.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0) continue;

                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;

                foreach (OcrWord word in line.Words)
                {
                    Windows.Foundation.Rect r = word.BoundingRect;
                    minX = Math.Min(minX, r.X);
                    minY = Math.Min(minY, r.Y);
                    maxX = Math.Max(maxX, r.X + r.Width);
                    maxY = Math.Max(maxY, r.Y + r.Height);
                }

                if (maxX > minX && maxY > minY)
                {
                    var scaled = new WpfRect(
                        minX * scaleBack,
                        minY * scaleBack,
                        (maxX - minX) * scaleBack,
                        (maxY - minY) * scaleBack);
                    rawLines.Add((line.Text.Trim(), scaled));
                }
            }

            // Sắp xếp từ trên xuống dưới, trái sang phải trước khi gom khối
            rawLines.Sort((a, b) =>
            {
                int cmpY = a.Bounds.Top.CompareTo(b.Bounds.Top);
                return Math.Abs(a.Bounds.Top - b.Bounds.Top) < 8 ? a.Bounds.Left.CompareTo(b.Bounds.Left) : cmpY;
            });

            var blocks = new List<OcrTextBlock>();
            if (rawLines.Count == 0) return blocks;

            string currentText = rawLines[0].Text;
            WpfRect currentRect = rawLines[0].Bounds;
            double lastLineBottom = currentRect.Bottom;
            double lastLineHeight = currentRect.Height;

            for (int i = 1; i < rawLines.Count; i++)
            {
                (string text, WpfRect r) = rawLines[i];
                double verticalGap = r.Top - lastLineBottom;
                double leftDiff = Math.Abs(r.Left - currentRect.Left);
                double avgHeight = Math.Max(10, (lastLineHeight + r.Height) / 2.0);

                // Dòng sát nhau theo chiều dọc và cùng lề trái (hoặc lệch ít) thì gộp thành 1 đoạn
                bool sameParagraph = verticalGap >= -avgHeight * 0.35
                    && verticalGap <= avgHeight * 0.95
                    && leftDiff <= avgHeight * 2.5;

                if (sameParagraph)
                {
                    currentText = $"{currentText} {text}";
                    currentRect.Union(r);
                    lastLineBottom = r.Bottom;
                    lastLineHeight = r.Height;
                }
                else
                {
                    blocks.Add(new OcrTextBlock { Text = currentText, BoundsPx = currentRect });
                    currentText = text;
                    currentRect = r;
                    lastLineBottom = r.Bottom;
                    lastLineHeight = r.Height;
                }
            }

            blocks.Add(new OcrTextBlock { Text = currentText, BoundsPx = currentRect });
            return blocks;
        }
    }
}
