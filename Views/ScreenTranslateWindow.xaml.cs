using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TopBar.Helpers;
using TopBar.Services;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingRectangle = System.Drawing.Rectangle;
using WpfBrush = System.Windows.Media.Brush;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace TopBar.Views
{
    public partial class ScreenTranslateWindow : Window
    {
        private const int MaxBlocksToTranslate = 40;
        private const int MaxConcurrentTranslations = 4;

        private readonly ScreenCaptureResult _capture;
        private readonly OcrService _ocrService;
        private readonly TranslationService _translationService;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private IntPtr _hwnd;
        private bool _isSelecting;
        private bool _isProcessed;
        private WpfPoint _dragStartDip;
        private WpfRect _selectedDipRect;
        private string _allTranslatedText = string.Empty;
        private bool _isClosing;

        public ScreenTranslateWindow(
            ScreenCaptureResult capture,
            OcrService ocrService,
            TranslationService translationService)
        {
            InitializeComponent();
            _capture = capture ?? throw new ArgumentNullException(nameof(capture));
            _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
            _translationService = translationService ?? throw new ArgumentNullException(nameof(translationService));

            SourceInitialized += OnSourceInitialized;
            Loaded += (_, _) => Activate();
            Closed += OnWindowClosed;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _hwnd = WindowHelper.ConfigureToolWindow(this);

            // Đặt đúng vị trí và kích thước theo pixel vật lý của màn hình vừa chụp (khớp 1:1)
            NativeMethods.RECT r = _capture.MonitorPhysicalBounds;
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                r.Left,
                r.Top,
                r.Width,
                r.Height,
                NativeMethods.SWP_SHOWWINDOW);

            IntPtr hBitmap = _capture.Bitmap.GetHbitmap();
            try
            {
                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                ScreenshotImage.Source = src;
            }
            finally
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }

        private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isProcessed || _isClosing) return;

            _isSelecting = true;
            _dragStartDip = e.GetPosition(OverlayCanvas);
            SelectionBox.Visibility = Visibility.Visible;
            Canvas.SetLeft(SelectionBox, _dragStartDip.X);
            Canvas.SetTop(SelectionBox, _dragStartDip.Y);
            SelectionBox.Width = 0;
            SelectionBox.Height = 0;
            RootGrid.CaptureMouse();
        }

        private void RootGrid_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!_isSelecting || _isProcessed) return;

            WpfPoint pos = e.GetPosition(OverlayCanvas);
            double x = Math.Min(_dragStartDip.X, pos.X);
            double y = Math.Min(_dragStartDip.Y, pos.Y);
            double w = Math.Abs(pos.X - _dragStartDip.X);
            double h = Math.Abs(pos.Y - _dragStartDip.Y);

            Canvas.SetLeft(SelectionBox, x);
            Canvas.SetTop(SelectionBox, y);
            SelectionBox.Width = w;
            SelectionBox.Height = h;
        }

        private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isSelecting || _isProcessed) return;

            _isSelecting = false;
            RootGrid.ReleaseMouseCapture();

            WpfPoint pos = e.GetPosition(OverlayCanvas);
            double x = Math.Min(_dragStartDip.X, pos.X);
            double y = Math.Min(_dragStartDip.Y, pos.Y);
            double w = Math.Abs(pos.X - _dragStartDip.X);
            double h = Math.Abs(pos.Y - _dragStartDip.Y);

            if (w < 12 || h < 12)
            {
                SelectionBox.Visibility = Visibility.Collapsed;
                return;
            }

            _selectedDipRect = new WpfRect(x, y, w, h);
            _ = ProcessRegionAsync(_selectedDipRect);
        }

        private void Window_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                return;
            }

            if (e.Key == Key.Enter && !_isProcessed)
            {
                _selectedDipRect = new WpfRect(0, 0, ActualWidth, ActualHeight);
                _ = ProcessRegionAsync(_selectedDipRect);
                return;
            }

            if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (!string.IsNullOrWhiteSpace(_allTranslatedText))
                {
                    try
                    {
                        WpfClipboard.SetText(_allTranslatedText);
                        HintTextBlock.Text = "Đã sao chép toàn bộ bản dịch • Esc hoặc chuột phải để đóng";
                    }
                    catch
                    {
                        // Bỏ qua nếu clipboard bận
                    }
                }
            }
        }

        private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            Close();
        }

        private async Task ProcessRegionAsync(WpfRect regionDip)
        {
            if (_isProcessed || _isClosing) return;
            _isProcessed = true;

            Cursor = WpfCursors.Arrow;
            DimOverlay.Fill = new WpfSolidColorBrush(WpfColor.FromArgb(0x18, 0, 0, 0));
            HintTextBlock.Text = "Đang nhận dạng/dịch...";

            double scale = _capture.DpiScale;
            int pxX = Math.Clamp((int)Math.Floor(regionDip.X * scale), 0, _capture.Bitmap.Width - 1);
            int pxY = Math.Clamp((int)Math.Floor(regionDip.Y * scale), 0, _capture.Bitmap.Height - 1);
            int pxW = Math.Clamp((int)Math.Ceiling(regionDip.Width * scale), 1, _capture.Bitmap.Width - pxX);
            int pxH = Math.Clamp((int)Math.Ceiling(regionDip.Height * scale), 1, _capture.Bitmap.Height - pxY);

            var cropRect = new DrawingRectangle(pxX, pxY, pxW, pxH);
            using var croppedBmp = new DrawingBitmap(pxW, pxH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (DrawingGraphics g = DrawingGraphics.FromImage(croppedBmp))
            {
                g.DrawImage(_capture.Bitmap, new DrawingRectangle(0, 0, pxW, pxH), cropRect, System.Drawing.GraphicsUnit.Pixel);
            }

            try
            {
                List<OcrTextBlock> blocks = await _ocrService.RecognizeBlocksAsync(croppedBmp, _cts.Token);
                if (_isClosing) return;

                if (blocks.Count == 0)
                {
                    HintTextBlock.Text = "Không tìm thấy chữ trong vùng này • Esc hoặc chuột phải để đóng";
                    return;
                }

                List<OcrTextBlock> targetBlocks = blocks.Take(MaxBlocksToTranslate).ToList();
                using var semaphore = new SemaphoreSlim(MaxConcurrentTranslations);

                Task[] tasks = targetBlocks.Select(async block =>
                {
                    await semaphore.WaitAsync(_cts.Token);
                    try
                    {
                        block.TranslatedText = await _translationService.TranslateAsync(block.Text, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        block.TranslatedText = block.Text;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
                if (_isClosing) return;

                _allTranslatedText = string.Join(Environment.NewLine, targetBlocks.Select(b => b.TranslatedText));
                RenderTranslatedOverlays(croppedBmp, pxX, pxY, scale, targetBlocks);
                HintTextBlock.Text = "Ctrl+C sao chép tất cả • Esc hoặc chuột phải để đóng";
            }
            catch (OcrMissingLanguageException ex)
            {
                HintTextBlock.Text = "Thiếu gói OCR ngôn ngữ";
                ShowCenteredBanner(ex.Message);
            }
            catch (OperationCanceledException)
            {
                // Đã đóng cửa sổ
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi dịch màn hình: {ex.Message}");
                HintTextBlock.Text = "Không dịch được, kiểm tra mạng • Esc để đóng";
            }
        }

        private void RenderTranslatedOverlays(
            DrawingBitmap croppedBmp,
            int offsetPxX,
            int offsetPxY,
            double dpiScale,
            List<OcrTextBlock> blocks)
        {
            SelectionBox.Visibility = Visibility.Collapsed;

            foreach (OcrTextBlock block in blocks)
            {
                if (string.IsNullOrWhiteSpace(block.TranslatedText)) continue;

                DrawingColor bgColor = SampleEdgeColor(croppedBmp, block.BoundsPx);
                double luminance = (0.299 * bgColor.R + 0.587 * bgColor.G + 0.114 * bgColor.B) / 255.0;
                WpfBrush fgBrush = luminance > 0.55
                    ? new WpfSolidColorBrush(WpfColor.FromRgb(0x11, 0x18, 0x27))
                    : new WpfSolidColorBrush(WpfColor.FromRgb(0xF9, 0xFA, 0xFB));

                var bgBrush = new WpfSolidColorBrush(WpfColor.FromArgb(242, bgColor.R, bgColor.G, bgColor.B));

                double dipX = (offsetPxX + block.BoundsPx.X) / dpiScale;
                double dipY = (offsetPxY + block.BoundsPx.Y) / dpiScale;
                double dipW = Math.Max(40, block.BoundsPx.Width / dpiScale + 6);
                double dipH = Math.Max(18, block.BoundsPx.Height / dpiScale + 4);

                double fontSize = FitFontSize(block.TranslatedText, dipW - 6, dipH - 4);

                var border = new Border
                {
                    Background = bgBrush,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 1, 3, 1),
                    Width = dipW,
                    MinHeight = dipH,
                    Child = new TextBlock
                    {
                        Text = block.TranslatedText,
                        Foreground = fgBrush,
                        FontSize = fontSize,
                        TextWrapping = TextWrapping.Wrap,
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        LineHeight = fontSize * 1.18
                    }
                };

                Canvas.SetLeft(border, dipX);
                Canvas.SetTop(border, dipY);
                OverlayCanvas.Children.Add(border);
            }
        }

        private static DrawingColor SampleEdgeColor(DrawingBitmap bmp, WpfRect rectPx)
        {
            int x1 = Math.Clamp((int)rectPx.Left - 2, 0, bmp.Width - 1);
            int y1 = Math.Clamp((int)rectPx.Top - 2, 0, bmp.Height - 1);
            int x2 = Math.Clamp((int)rectPx.Right + 2, 0, bmp.Width - 1);
            int y2 = Math.Clamp((int)rectPx.Bottom + 2, 0, bmp.Height - 1);

            var points = new (int x, int y)[]
            {
                (x1, y1), (x2, y1), (x1, y2), (x2, y2),
                ((x1 + x2) / 2, y1), ((x1 + x2) / 2, y2)
            };

            int r = 0, g = 0, b = 0;
            foreach ((int px, int py) in points)
            {
                DrawingColor c = bmp.GetPixel(px, py);
                r += c.R;
                g += c.G;
                b += c.B;
            }

            return DrawingColor.FromArgb(r / points.Length, g / points.Length, b / points.Length);
        }

        private static double FitFontSize(string text, double maxW, double maxH)
        {
            double area = Math.Max(100, maxW * maxH);
            int len = Math.Max(1, text.Length);
            double approx = Math.Sqrt(area / (len * 0.72));
            return Math.Clamp(approx, 9.0, 18.0);
        }

        private void ShowCenteredBanner(string message)
        {
            var banner = new Border
            {
                Background = new WpfSolidColorBrush(WpfColor.FromArgb(240, 24, 24, 27)),
                BorderBrush = new WpfSolidColorBrush(WpfColor.FromArgb(80, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18),
                MaxWidth = 520,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = message,
                    Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(0xF5, 0xF5, 0xF7)),
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                }
            };

            RootGrid.Children.Add(banner);
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _isClosing = true;
            _cts.Cancel();
            _cts.Dispose();

            // Giải phóng ảnh chụp trong RAM ngay lập tức khi đóng
            ScreenshotImage.Source = null;
            OverlayCanvas.Children.Clear();
            _capture.Dispose();
            WindowHelper.UnregisterInternalWindow(_hwnd);
        }
    }
}
