using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using TopBar.Helpers;
using WpfClipboard = System.Windows.Clipboard;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace TopBar.Views
{
    public partial class TranslateCardWindow : Window
    {
        private IntPtr _hwnd;
        private bool _isClosing;

        public TranslateCardWindow(string sourceText)
        {
            InitializeComponent();
            SourcePreviewText.Text = sourceText.Replace("\r\n", " ").Replace('\n', ' ').Trim();

            SourceInitialized += (_, _) =>
            {
                _hwnd = WindowHelper.ConfigureToolWindow(this);
                PositionNearCursor();
            };

            Closed += (_, _) => WindowHelper.UnregisterInternalWindow(_hwnd);
        }

        private void PositionNearCursor()
        {
            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            IntPtr hMonitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            NativeMethods.GetMonitorInfoW(hMonitor, ref mi);
            double scale = AppBarHelper.GetMonitorDpiScale(hMonitor);

            UpdateLayout();
            double cardW = Math.Max(280, ActualWidth > 0 ? ActualWidth : 340);
            double cardH = Math.Max(130, ActualHeight > 0 ? ActualHeight : 160);

            double cursorXDip = cursor.X / scale;
            double cursorYDip = cursor.Y / scale;
            double monLeft = mi.rcWork.Left / scale;
            double monTop = mi.rcWork.Top / scale;
            double monRight = mi.rcWork.Right / scale;
            double monBottom = mi.rcWork.Bottom / scale;

            double x = cursorXDip + 12;
            double y = cursorYDip + 16;

            if (x + cardW > monRight) x = Math.Max(monLeft, monRight - cardW - 8);
            if (y + cardH > monBottom) y = Math.Max(monTop, cursorYDip - cardH - 12);

            Left = x;
            Top = y;
        }

        public void SetResult(string translatedText)
        {
            if (_isClosing) return;
            TranslatedTextBox.Text = translatedText;
            CopyButton.IsEnabled = !string.IsNullOrWhiteSpace(translatedText);
            Dispatcher.BeginInvoke(PositionNearCursor);
        }

        public void SetError(string errorMessage)
        {
            if (_isClosing) return;
            TranslatedTextBox.Text = errorMessage;
            CopyButton.IsEnabled = false;
        }

        public void SetFooterNote(string note)
        {
            if (_isClosing) return;
            HintText.Text = note;
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(TranslatedTextBox.Text))
                {
                    WpfClipboard.SetText(TranslatedTextBox.Text);
                    CopyButton.Content = "Đã chép";
                }
            }
            catch
            {
                // Bỏ qua nếu clipboard đang bận
            }
        }

        private void Window_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseSafely();
            }
        }

        private void Window_Deactivated(object? sender, EventArgs e)
        {
            CloseSafely();
        }

        public void CloseSafely()
        {
            if (_isClosing) return;
            _isClosing = true;
            Close();
        }
    }
}
