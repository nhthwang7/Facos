using System;
using System.Collections.Generic;
using System.Windows.Input;
using System.Windows.Interop;
using TopBar.Helpers;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý phím tắt toàn cục bằng 1 HwndSource ẩn và RegisterHotKey (+ MOD_NOREPEAT), không polling.
    /// </summary>
    public sealed class HotkeyService : IDisposable
    {
        private readonly INotifier _notifier;
        private readonly Dictionary<int, Action> _callbacks = new Dictionary<int, Action>();
        private HwndSource? _hwndSource;
        private int _nextId = 100;
        private bool _disposed;

        public HotkeyService(INotifier notifier)
        {
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));

            var parameters = new HwndSourceParameters("TopBar_HotkeyHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = new IntPtr(-3) // HWND_MESSAGE
            };

            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);
        }

        /// <summary>
        /// Đăng ký phím tắt dạng chuỗi (vd "Ctrl+Alt+T"). Nếu trùng với app khác sẽ báo qua INotifier.
        /// </summary>
        public bool Register(string hotkeyText, Action callback)
        {
            if (_disposed || _hwndSource == null) return false;
            if (!TryParseHotkey(hotkeyText, out uint modifiers, out uint vk))
            {
                _notifier.Notify($"Phím tắt không hợp lệ: {hotkeyText}", NotificationKind.Warning);
                return false;
            }

            int id = _nextId++;
            bool ok = NativeMethods.RegisterHotKey(_hwndSource.Handle, id, modifiers | NativeMethods.MOD_NOREPEAT, vk);
            if (!ok)
            {
                Logger.Warn($"Đăng ký phím tắt '{hotkeyText}' thất bại (có thể đang trùng ứng dụng khác).");
                _notifier.Notify($"Trùng phím tắt {hotkeyText}", NotificationKind.Warning);
                return false;
            }

            _callbacks[id] = callback;
            return true;
        }

        public void UnregisterAll()
        {
            if (_hwndSource == null) return;
            foreach (int id in _callbacks.Keys)
            {
                NativeMethods.UnregisterHotKey(_hwndSource.Handle, id);
            }
            _callbacks.Clear();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == (int)NativeMethods.WM_HOTKEY && !_disposed)
            {
                int id = wParam.ToInt32();
                if (_callbacks.TryGetValue(id, out Action? cb))
                {
                    handled = true;
                    cb.Invoke();
                }
            }

            return IntPtr.Zero;
        }

        private static bool TryParseHotkey(string text, out uint modifiers, out uint vk)
        {
            modifiers = 0;
            vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string raw in parts)
            {
                string token = raw.ToUpperInvariant();
                switch (token)
                {
                    case "CTRL":
                    case "CONTROL":
                        modifiers |= NativeMethods.MOD_CONTROL;
                        break;
                    case "ALT":
                        modifiers |= NativeMethods.MOD_ALT;
                        break;
                    case "SHIFT":
                        modifiers |= NativeMethods.MOD_SHIFT;
                        break;
                    case "WIN":
                    case "WINDOWS":
                        modifiers |= NativeMethods.MOD_WIN;
                        break;
                    default:
                        if (Enum.TryParse<Key>(raw, ignoreCase: true, out Key key))
                        {
                            vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                        }
                        break;
                }
            }

            return vk != 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            UnregisterAll();
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource.Dispose();
                _hwndSource = null;
            }
        }
    }
}
