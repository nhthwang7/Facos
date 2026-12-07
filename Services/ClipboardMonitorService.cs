using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Interop;
using TopBar.Helpers;
using WpfClipboard = System.Windows.Clipboard;
using WpfIDataObject = System.Windows.IDataObject;

namespace TopBar.Services
{
    /// <summary>
    /// Theo dõi Clipboard bằng AddClipboardFormatListener (WM_CLIPBOARDUPDATE) trên HwndSource ẩn.
    /// Chống bắn trùng (debounce 150ms), bỏ qua dữ liệu nhạy cảm của trình quản lý mật khẩu
    /// và hỗ trợ SuppressNext() cho tính năng dịch chữ đang chọn.
    /// </summary>
    public sealed class ClipboardMonitorService : IDisposable
    {
        private const string ExcludePasswordManagerFormat = "ExcludeClipboardContentFromMonitorProcessing";

        private HwndSource? _hwndSource;
        private DateTime _lastHandledUtc = DateTime.MinValue;
        private DateTime _suppressUntilUtc = DateTime.MinValue;
        private bool _suppressNextFlag;
        private bool _isReading;
        private bool _disposed;

        public event Action<string>? ClipboardCopied;

        public ClipboardMonitorService()
        {
            var parameters = new HwndSourceParameters("TopBar_ClipboardListener")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = new IntPtr(-3) // HWND_MESSAGE
            };

            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);
            NativeMethods.AddClipboardFormatListener(_hwndSource.Handle);
        }

        /// <summary>
        /// Tạm bỏ qua lần copy kế tiếp (dùng khi tính năng Dịch chữ gửi Ctrl+C giả và khôi phục clipboard).
        /// </summary>
        public void SuppressNext(int windowMs = 900)
        {
            _suppressNextFlag = true;
            _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(windowMs);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == (int)NativeMethods.WM_CLIPBOARDUPDATE && !_disposed)
            {
                if (_suppressNextFlag && DateTime.UtcNow <= _suppressUntilUtc)
                {
                    _suppressNextFlag = false;
                    return IntPtr.Zero;
                }
                _suppressNextFlag = false;

                DateTime now = DateTime.UtcNow;
                if ((now - _lastHandledUtc).TotalMilliseconds < 150)
                {
                    return IntPtr.Zero;
                }
                _lastHandledUtc = now;

                if (!_isReading)
                {
                    _ = ReadClipboardWithRetryAsync();
                }
            }

            return IntPtr.Zero;
        }

        private async Task ReadClipboardWithRetryAsync()
        {
            _isReading = true;
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (_disposed) return;

                    try
                    {
                        WpfIDataObject? data = WpfClipboard.GetDataObject();
                        if (data == null) return;

                        // Bỏ qua dữ liệu từ trình quản lý mật khẩu
                        if (data.GetDataPresent(ExcludePasswordManagerFormat, autoConvert: false))
                        {
                            return;
                        }

                        if (WpfClipboard.ContainsText())
                        {
                            // Chỉ thông báo ngắn gọn theo yêu cầu bảo mật/gọn gàng, không hiển thị toàn bộ nội dung
                            ClipboardCopied?.Invoke("Đã sao chép");
                            return;
                        }

                        if (WpfClipboard.ContainsImage())
                        {
                            ClipboardCopied?.Invoke("Đã sao chép hình ảnh");
                            return;
                        }

                        if (WpfClipboard.ContainsFileDropList())
                        {
                            ClipboardCopied?.Invoke("Đã sao chép tệp tin");
                            return;
                        }

                        return;
                    }
                    catch (COMException)
                    {
                        // Clipboard đang bị tiến trình khác khóa, thử lại tối đa 3 lần cách nhau 50ms
                        await Task.Delay(50);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi đọc Clipboard: {ex.Message}");
            }
            finally
            {
                _isReading = false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_hwndSource != null)
            {
                NativeMethods.RemoveClipboardFormatListener(_hwndSource.Handle);
                _hwndSource.RemoveHook(WndProc);
                _hwndSource.Dispose();
                _hwndSource = null;
            }
        }
    }
}
