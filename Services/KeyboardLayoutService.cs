using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using TopBar.Helpers;

namespace TopBar.Services
{
    public sealed class KeyboardLayoutItem
    {
        public IntPtr Hkl { get; init; }
        public string ShortCode { get; init; } = "ENG";
        public string DisplayName { get; init; } = "English";
        public bool IsActive { get; init; }
    }

    /// <summary>
    /// Theo dõi và chuyển đổi ngôn ngữ bàn phím (VIE / ENG...) của cửa sổ đang active.
    /// </summary>
    public sealed class KeyboardLayoutService : IDisposable
    {
        private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[]? lpList);

        private readonly Dispatcher _dispatcher;
        private readonly NativeMethods.WinEventDelegate _fgDelegate;
        private IntPtr _fgHook;
        private bool _disposed;

        public event Action<string>? LayoutChanged;
        public string CurrentShortCode { get; private set; } = "ENG";

        public KeyboardLayoutService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _fgDelegate = OnForegroundChanged;

            _fgHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _fgDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);

            RefreshNow();
        }

        private void OnForegroundChanged(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(RefreshNow);
        }

        public void RefreshNow()
        {
            if (_disposed) return;

            IntPtr hkl = GetForegroundKeyboardLayout();
            string code = FormatShortCode(hkl);
            CurrentShortCode = code;
            LayoutChanged?.Invoke(code);
        }

        public List<KeyboardLayoutItem> GetInstalledLayouts()
        {
            var result = new List<KeyboardLayoutItem>();
            IntPtr activeHkl = GetForegroundKeyboardLayout();

            int count = GetKeyboardLayoutList(0, null);
            if (count <= 0) return result;

            var list = new IntPtr[count];
            int actual = GetKeyboardLayoutList(count, list);

            var seenLangs = new HashSet<int>();
            for (int i = 0; i < actual; i++)
            {
                IntPtr hkl = list[i];
                int langId = hkl.ToInt32() & 0xFFFF;
                if (!seenLangs.Add(langId)) continue;

                string shortCode = FormatShortCode(hkl);
                string display = shortCode;
                try
                {
                    var culture = CultureInfo.GetCultureInfo(langId);
                    display = $"{shortCode} — {culture.NativeName}";
                }
                catch { }

                result.Add(new KeyboardLayoutItem
                {
                    Hkl = hkl,
                    ShortCode = shortCode,
                    DisplayName = display,
                    IsActive = (activeHkl.ToInt32() & 0xFFFF) == langId
                });
            }

            return result;
        }

        public void SwitchToLayout(IntPtr hkl)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg != IntPtr.Zero && !WindowHelper.IsInternalWindow(fg))
            {
                NativeMethods.PostMessage(fg, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
            }
            else
            {
                InputHelper.PressWinPlusSpace();
            }

            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshNow));
        }

        public void CycleLayout()
        {
            InputHelper.PressWinPlusSpace();
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshNow));
        }

        private static IntPtr GetForegroundKeyboardLayout()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            uint tid = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
            return GetKeyboardLayout(tid);
        }

        private static string FormatShortCode(IntPtr hkl)
        {
            int langId = hkl.ToInt32() & 0xFFFF;
            if (langId == 0x042A) return "VIE";
            if (langId == 0x0409 || langId == 0x0809) return "ENG";

            try
            {
                string iso = CultureInfo.GetCultureInfo(langId).ThreeLetterISOLanguageName.ToUpperInvariant();
                return string.IsNullOrWhiteSpace(iso) ? "KEY" : iso;
            }
            catch
            {
                return "KEY";
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_fgHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_fgHook);
                _fgHook = IntPtr.Zero;
            }
        }
    }
}
