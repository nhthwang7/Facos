using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using TopBar.Helpers;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý ẩn/hiện &amp; khôi phục an toàn Taskbar mặc định của Windows (lấy cảm hứng từ OpenTaskbar):
    /// - Ghi nhật ký khôi phục (%AppData%\Facos\taskbar_state.json) trước khi ẩn.
    /// - Chuyển trạng thái sang ABS_AUTOHIDE + SW_HIDE trên tất cả màn hình (Shell_TrayWnd &amp; Shell_SecondaryTrayWnd).
    /// - Theo dõi EVENT_OBJECT_SHOW qua SetWinEventHook để chặn Windows tự bật lại Taskbar đè lên Facos Dock.
    /// - Luôn khôi phục sạch sẽ khi thoát, tắt máy, hoặc chạy lệnh Facos.exe --restore.
    /// </summary>
    public sealed class TaskbarManagerService : IDisposable
    {
        private sealed class TaskbarJournalState
        {
            public bool IsHiddenByFacos { get; set; }
            public int OriginalAppBarState { get; set; }
        }

        private static readonly string JournalPath = Path.Combine(Logger.DataDirectory, "taskbar_state.json");

        private readonly Dispatcher _dispatcher;
        private readonly NativeMethods.WinEventDelegate _winEventProc;
        private IntPtr _showHook;
        private IntPtr _locationHook;
        private IntPtr _uncloakedHook;
        private DispatcherTimer? _guardTimer;
        private bool _isHidden;
        private int _originalState = NativeMethods.ABS_ALWAYSONTOP;
        private bool _hasSavedJournal;
        private bool _disposed;

        public bool IsTaskbarHidden => _isHidden;

        public TaskbarManagerService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _winEventProc = OnShellWindowEvent;
        }

        /// <summary>
        /// Khôi phục khẩn cấp Taskbar Windows từ dòng lệnh (--restore) hoặc sau sự cố.
        /// </summary>
        public static void ForceRestoreStatic()
        {
            try
            {
                int restoreState = NativeMethods.ABS_ALWAYSONTOP;
                if (File.Exists(JournalPath))
                {
                    try
                    {
                        string json = File.ReadAllText(JournalPath);
                        TaskbarJournalState? st = JsonSerializer.Deserialize<TaskbarJournalState>(json);
                        if (st != null)
                        {
                            restoreState = st.OriginalAppBarState;
                        }
                    }
                    catch { }
                }

                ApplyAppBarState(restoreState);
                foreach (IntPtr hwnd in EnumerateTaskbarWindows())
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
                    NativeMethods.SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                }

                ClearJournal();
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi ForceRestoreStatic cho Taskbar.", ex);
            }
        }

        public void SetTaskbarHidden(bool hide)
        {
            if (_disposed) return;

            if (hide)
            {
                if (_isHidden) return;

                SaveOriginalStateToJournal();
                _isHidden = true;
                ApplyAppBarState(NativeMethods.ABS_AUTOHIDE);
                HideAllNativeTaskbars();
                InstallHooks();
            }
            else
            {
                RestoreTaskbar();
            }
        }

        public void RestoreTaskbar()
        {
            RemoveHooks();

            if (!_isHidden && !HasPendingJournal())
            {
                return;
            }

            _isHidden = false;
            int targetState = _hasSavedJournal ? _originalState : NativeMethods.ABS_ALWAYSONTOP;

            try
            {
                ApplyAppBarState(targetState);
                foreach (IntPtr hwnd in EnumerateTaskbarWindows())
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
                    NativeMethods.SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                }
                ClearJournal();
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi khôi phục Taskbar Windows.", ex);
            }
        }

        private void InstallHooks()
        {
            if (_showHook == IntPtr.Zero)
            {
                _showHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_OBJECT_SHOW,
                    NativeMethods.EVENT_OBJECT_SHOW,
                    IntPtr.Zero,
                    _winEventProc,
                    0,
                    0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT);
            }

            if (_locationHook == IntPtr.Zero)
            {
                _locationHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                    NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                    IntPtr.Zero,
                    _winEventProc,
                    0,
                    0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT);
            }

            if (_uncloakedHook == IntPtr.Zero)
            {
                _uncloakedHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_OBJECT_UNCLOAKED,
                    NativeMethods.EVENT_OBJECT_UNCLOAKED,
                    IntPtr.Zero,
                    _winEventProc,
                    0,
                    0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT);
            }

            // Timer kiểm soát nhẹ 1.2s chỉ chạy khi đang ẩn Taskbar, chống mọi trường hợp Explorer tự hiện lại ngầm
            if (_guardTimer == null)
            {
                _guardTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(1200)
                };
                _guardTimer.Tick += (_, _) =>
                {
                    if (_isHidden && !_disposed)
                    {
                        EnsureNativeTaskbarsStayHidden();
                    }
                };
            }
            _guardTimer.Start();
        }

        private void RemoveHooks()
        {
            _guardTimer?.Stop();

            if (_showHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_showHook);
                _showHook = IntPtr.Zero;
            }
            if (_locationHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_locationHook);
                _locationHook = IntPtr.Zero;
            }

            if (_uncloakedHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_uncloakedHook);
                _uncloakedHook = IntPtr.Zero;
            }
        }

        private void OnShellWindowEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_disposed || !_isHidden || hwnd == IntPtr.Zero || idObject != NativeMethods.OBJID_WINDOW)
            {
                return;
            }

            string cls = NativeMethods.GetWindowClassName(hwnd);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                _ = _dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                {
                    if (_isHidden && !_disposed)
                    {
                        HideWindowImmediate(hwnd);
                    }
                });
            }
        }

        private static void HideAllNativeTaskbars()
        {
            foreach (IntPtr hwnd in EnumerateTaskbarWindows())
            {
                HideWindowImmediate(hwnd);
            }
        }

        private static void EnsureNativeTaskbarsStayHidden()
        {
            foreach (IntPtr hwnd in EnumerateTaskbarWindows())
            {
                if (NativeMethods.IsWindowVisible(hwnd))
                {
                    HideWindowImmediate(hwnd);
                }
            }
        }

        private static void HideWindowImmediate(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_HIDEWINDOW);
        }

        private static List<IntPtr> EnumerateTaskbarWindows()
        {
            var list = new List<IntPtr>();
            IntPtr primary = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (primary != IntPtr.Zero) list.Add(primary);

            NativeMethods.EnumWindows((hwnd, _) =>
            {
                string cls = NativeMethods.GetWindowClassName(hwnd);
                if (cls == "Shell_SecondaryTrayWnd" && !list.Contains(hwnd))
                {
                    list.Add(hwnd);
                }
                return true;
            }, IntPtr.Zero);

            return list;
        }

        private static void ApplyAppBarState(int state)
        {
            IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;

            var abd = new NativeMethods.APPBARDATA
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
                hWnd = tray,
                lParam = new IntPtr(state)
            };
            NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETSTATE, ref abd);
        }

        private void SaveOriginalStateToJournal()
        {
            try
            {
                if (File.Exists(JournalPath))
                {
                    string existing = File.ReadAllText(JournalPath);
                    TaskbarJournalState? st = JsonSerializer.Deserialize<TaskbarJournalState>(existing);
                    if (st != null)
                    {
                        _originalState = st.OriginalAppBarState;
                        _hasSavedJournal = true;
                        return;
                    }
                }

                IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
                int currentState = NativeMethods.ABS_ALWAYSONTOP;
                if (tray != IntPtr.Zero)
                {
                    var abd = new NativeMethods.APPBARDATA
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>(),
                        hWnd = tray
                    };
                    currentState = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref abd).ToInt32();
                }

                _originalState = currentState;
                _hasSavedJournal = true;

                Directory.CreateDirectory(Logger.DataDirectory);
                string json = JsonSerializer.Serialize(new TaskbarJournalState
                {
                    IsHiddenByFacos = true,
                    OriginalAppBarState = _originalState
                });
                File.WriteAllText(JournalPath, json);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không lưu được nhật ký taskbar_state.json: {ex.Message}");
            }
        }

        private static bool HasPendingJournal() => File.Exists(JournalPath);

        private static void ClearJournal()
        {
            try
            {
                if (File.Exists(JournalPath)) File.Delete(JournalPath);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            RestoreTaskbar();
            _disposed = true;
        }
    }
}
