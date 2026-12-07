using System;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TopBar.Helpers;
using TopBar.Views;
using WpfClipboard = System.Windows.Clipboard;
using WpfDataObject = System.Windows.DataObject;
using WpfIDataObject = System.Windows.IDataObject;

namespace TopBar.Services
{
    /// <summary>
    /// Thực thi tính năng Dịch chữ đang chọn (Ctrl+Alt+T):
    /// Nhả phím bổ trợ -> sao lưu Clipboard -> SuppressNext -> Ctrl+C -> đọc chữ -> khôi phục Clipboard -> dịch.
    /// </summary>
    public sealed class SelectionTranslateService : IDisposable
    {
        private const int MaxSourceCharacters = 3000;

        private readonly TranslationService _translationService;
        private readonly INotifier _notifier;
        private readonly Dispatcher _dispatcher;
        private readonly Func<ClipboardMonitorService?> _clipboardMonitorAccessor;

        private CancellationTokenSource? _activeCts;
        private TranslateCardWindow? _activeCard;
        private bool _disposed;

        private sealed class ClipboardBackup
        {
            public bool WasEmpty { get; init; }
            public bool HadUnsupportedFormat { get; init; }
            public string? Text { get; init; }
            public string? Html { get; init; }
            public byte[]? ImagePngBytes { get; init; }
            public StringCollection? FileDropList { get; init; }
        }

        public SelectionTranslateService(
            TranslationService translationService,
            INotifier notifier,
            Dispatcher dispatcher,
            Func<ClipboardMonitorService?> clipboardMonitorAccessor)
        {
            _translationService = translationService ?? throw new ArgumentNullException(nameof(translationService));
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _clipboardMonitorAccessor = clipboardMonitorAccessor;
        }

        public async Task TriggerAsync()
        {
            if (_disposed) return;

            // Hủy lượt dịch trước nếu đang chạy
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            CancellationToken ct = _activeCts.Token;

            _activeCard?.CloseSafely();
            _activeCard = null;

            ClipboardBackup backup = CaptureClipboardBackupWithRetry();

            string selectedText = string.Empty;
            bool sequenceChanged = false;

            try
            {
                // Nhả Alt/Shift/Ctrl/Win đang giữ để không biến Ctrl+C thành Ctrl+Alt+C
                InputHelper.ReleaseModifierKeys();
                await Task.Delay(30, ct);

                uint seqBefore = NativeMethods.GetClipboardSequenceNumber();
                _clipboardMonitorAccessor()?.SuppressNext(1200);

                InputHelper.SendCtrlC();

                // Chờ GetClipboardSequenceNumber đổi tối đa 300ms
                for (int i = 0; i < 30; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(10, ct);
                    if (NativeMethods.GetClipboardSequenceNumber() != seqBefore)
                    {
                        sequenceChanged = true;
                        break;
                    }
                }

                if (sequenceChanged)
                {
                    selectedText = await ReadTextFromClipboardWithRetryAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi khi lấy chữ đang chọn: {ex.Message}");
            }
            finally
            {
                // Luôn khôi phục Clipboard cũ và chặn thông báo Island giả
                _clipboardMonitorAccessor()?.SuppressNext(1200);
                RestoreClipboardBackup(backup);
            }

            if (!sequenceChanged || string.IsNullOrWhiteSpace(selectedText))
            {
                _notifier.Notify("Chưa chọn chữ nào", NotificationKind.Info);
                return;
            }

            if (backup.HadUnsupportedFormat)
            {
                _notifier.Notify("Clipboard cũ có định dạng đặc biệt không sao lưu được", NotificationKind.Warning);
            }

            bool truncated = false;
            if (selectedText.Length > MaxSourceCharacters)
            {
                selectedText = selectedText[..MaxSourceCharacters];
                truncated = true;
                _notifier.Notify("Chữ quá dài, đã cắt còn 3000 ký tự", NotificationKind.Warning);
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                _activeCard = new TranslateCardWindow(selectedText);
                if (truncated)
                {
                    _activeCard.SetFooterNote("Đã cắt còn 3000 ký tự • Esc để đóng");
                }
                _activeCard.Show();
                _activeCard.Activate();
            });

            try
            {
                string translated = await _translationService.TranslateAsync(selectedText, ct).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _activeCard?.SetResult(translated);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Đã bị hủy bởi phím tắt lần mới
            }
            catch (Exception)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    _activeCard?.SetError("Không dịch được, kiểm tra mạng");
                });
            }
        }

        private static ClipboardBackup CaptureClipboardBackupWithRetry()
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    WpfIDataObject? data = WpfClipboard.GetDataObject();
                    if (data == null)
                    {
                        return new ClipboardBackup { WasEmpty = true };
                    }

                    string[] formats = data.GetFormats();
                    if (formats.Length == 0)
                    {
                        return new ClipboardBackup { WasEmpty = true };
                    }

                    string? text = WpfClipboard.ContainsText() ? WpfClipboard.GetText() : null;
                    string? html = data.GetDataPresent(DataFormats.Html) ? data.GetData(DataFormats.Html) as string : null;
                    StringCollection? files = WpfClipboard.ContainsFileDropList() ? WpfClipboard.GetFileDropList() : null;
                    byte[]? imgBytes = null;

                    if (WpfClipboard.ContainsImage())
                    {
                        BitmapSource? img = WpfClipboard.GetImage();
                        if (img != null)
                        {
                            using var ms = new MemoryStream();
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(img));
                            encoder.Save(ms);
                            imgBytes = ms.ToArray();
                        }
                    }

                    bool savedAny = text != null || html != null || files != null || imgBytes != null;
                    return new ClipboardBackup
                    {
                        WasEmpty = false,
                        HadUnsupportedFormat = !savedAny,
                        Text = text,
                        Html = html,
                        ImagePngBytes = imgBytes,
                        FileDropList = files
                    };
                }
                catch (COMException)
                {
                    Thread.Sleep(40);
                }
                catch
                {
                    return new ClipboardBackup { WasEmpty = false, HadUnsupportedFormat = true };
                }
            }

            return new ClipboardBackup { WasEmpty = false, HadUnsupportedFormat = true };
        }

        private static async Task<string> ReadTextFromClipboardWithRetryAsync(CancellationToken ct)
        {
            for (int i = 0; i < 3; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (WpfClipboard.ContainsText())
                    {
                        return WpfClipboard.GetText();
                    }
                    return string.Empty;
                }
                catch (COMException)
                {
                    await Task.Delay(50, ct);
                }
            }

            return string.Empty;
        }

        private static void RestoreClipboardBackup(ClipboardBackup backup)
        {
            if (backup.WasEmpty || backup.HadUnsupportedFormat)
            {
                return;
            }

            for (int i = 0; i < 3; i++)
            {
                try
                {
                    var obj = new WpfDataObject();
                    if (backup.Text != null) obj.SetData(DataFormats.UnicodeText, backup.Text);
                    if (backup.Html != null) obj.SetData(DataFormats.Html, backup.Html);
                    if (backup.FileDropList != null) obj.SetFileDropList(backup.FileDropList);
                    if (backup.ImagePngBytes != null)
                    {
                        using var ms = new MemoryStream(backup.ImagePngBytes);
                        var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        BitmapSource bmp = dec.Frames[0];
                        bmp.Freeze();
                        obj.SetImage(bmp);
                    }

                    WpfClipboard.SetDataObject(obj, copy: true);
                    return;
                }
                catch (COMException)
                {
                    Thread.Sleep(40);
                }
                catch
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCard?.CloseSafely();
        }
    }
}
