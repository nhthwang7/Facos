using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using TopBar.Helpers;

namespace TopBar.Services
{
    public sealed class TrackedWindowInfo
    {
        public IntPtr Hwnd { get; init; }
        public string Title { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public string? AppUserModelId { get; init; }
        public string GroupKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public bool IsForeground { get; init; }
    }

    public sealed class RunningAppGroup
    {
        public string GroupKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public string? AppUserModelId { get; init; }
        public bool IsForeground { get; set; }
        public List<TrackedWindowInfo> Windows { get; init; } = new List<TrackedWindowInfo>();
    }

    /// <summary>
    /// Theo dõi các cửa sổ ứng dụng đang mở (giống Alt+Tab) bằng EnumWindows + SetWinEventHook (debounce ~150ms).
    /// Hỗ trợ tạm ngừng cập nhật khi Dock đang ẩn do Fullscreen và làm mới ngay khi hiện lại.
    /// </summary>
    public sealed class WindowTrackerService : IDisposable
    {
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _debounceTimer;
        private readonly NativeMethods.WinEventDelegate _winEventDelegate;
        private readonly List<IntPtr> _hooks = new List<IntPtr>();

        private bool _isPaused;
        private bool _pendingWhilePaused;
        private bool _disposed;

        public IReadOnlyList<RunningAppGroup> CurrentGroups { get; private set; } = Array.Empty<RunningAppGroup>();
        public event Action<IReadOnlyList<RunningAppGroup>>? WindowsChanged;

        public WindowTrackerService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _winEventDelegate = OnWinEvent;

            _debounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _debounceTimer.Tick += (_, _) =>
            {
                _debounceTimer.Stop();
                RefreshNow();
            };

            InstallHooks();
            RefreshNow();
        }

        public void SetPaused(bool paused)
        {
            if (_isPaused == paused) return;
            _isPaused = paused;

            if (paused)
            {
                _debounceTimer.Stop();
            }
            else if (_pendingWhilePaused || CurrentGroups.Count == 0)
            {
                _pendingWhilePaused = false;
                RefreshNow();
            }
        }

        private void InstallHooks()
        {
            uint[] events =
            {
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_HIDE,
                NativeMethods.EVENT_OBJECT_DESTROY,
                NativeMethods.EVENT_OBJECT_NAMECHANGE,
                NativeMethods.EVENT_OBJECT_CLOAKED,
                NativeMethods.EVENT_OBJECT_UNCLOAKED
            };

            foreach (uint ev in events)
            {
                IntPtr hook = NativeMethods.SetWinEventHook(
                    ev, ev, IntPtr.Zero, _winEventDelegate, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
                if (hook != IntPtr.Zero)
                {
                    _hooks.Add(hook);
                }
            }
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_disposed || idObject != 0 || hwnd == IntPtr.Zero) return;
            if (WindowHelper.IsInternalWindow(hwnd)) return;

            if (_isPaused)
            {
                _pendingWhilePaused = true;
                return;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || _isPaused) return;
                _debounceTimer.Stop();
                _debounceTimer.Start();
            });
        }

        public void RefreshNow()
        {
            if (_disposed) return;

            IntPtr fg = NativeMethods.GetForegroundWindow();
            var groupMap = new Dictionary<string, RunningAppGroup>(StringComparer.OrdinalIgnoreCase);
            var orderedGroups = new List<RunningAppGroup>();

            NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (!IsAltTabWindow(hwnd)) return true;

                string title = NativeMethods.GetWindowTitle(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                string? aumid = ShellIconHelper.GetWindowAppUserModelId(hwnd);
                string exePath = GetProcessExePath(hwnd);
                if (string.IsNullOrWhiteSpace(aumid) && string.IsNullOrWhiteSpace(exePath))
                {
                    return true;
                }

                // Gom cửa sổ theo AUMID trước, nếu không có thì theo đường dẫn exe
                string groupKey = !string.IsNullOrWhiteSpace(aumid)
                    ? aumid
                    : exePath;

                string displayName = !string.IsNullOrWhiteSpace(exePath)
                    ? Path.GetFileNameWithoutExtension(exePath)
                    : title;

                if (string.Equals(displayName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    displayName = title;
                }

                bool isFg = hwnd == fg;

                var winInfo = new TrackedWindowInfo
                {
                    Hwnd = hwnd,
                    Title = title,
                    ExePath = exePath,
                    AppUserModelId = aumid,
                    GroupKey = groupKey,
                    DisplayName = displayName,
                    IsForeground = isFg
                };

                if (!groupMap.TryGetValue(groupKey, out RunningAppGroup? group))
                {
                    group = new RunningAppGroup
                    {
                        GroupKey = groupKey,
                        DisplayName = displayName,
                        ExePath = exePath,
                        AppUserModelId = aumid,
                        IsForeground = isFg
                    };
                    groupMap[groupKey] = group;
                    orderedGroups.Add(group);
                }

                if (isFg)
                {
                    group.IsForeground = true;
                }
                group.Windows.Add(winInfo);
                return true;
            }, IntPtr.Zero);

            CurrentGroups = orderedGroups;
            WindowsChanged?.Invoke(CurrentGroups);
        }

        private static bool IsAltTabWindow(IntPtr hwnd)
        {
            if (WindowHelper.IsInternalWindow(hwnd)) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;

            string cls = NativeMethods.GetWindowClassName(hwnd);
            if (cls == "Progman" ||
                cls == "WorkerW" ||
                cls == "Shell_TrayWnd" ||
                cls == "Shell_SecondaryTrayWnd" ||
                cls == "Windows.UI.Core.CoreWindow")
            {
                return false;
            }

            // Bỏ qua cửa sổ đang bị Windows cloak (vd desktop ảo khác hoặc app UWP đang treo ngầm)
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
                cloaked != 0)
            {
                return false;
            }

            int exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt32();
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
            {
                return false;
            }

            IntPtr owner = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
            if (owner != IntPtr.Zero && (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0)
            {
                return false;
            }

            return true;
        }

        private static string GetProcessExePath(IntPtr hwnd)
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return string.Empty;

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;

            try
            {
                var sb = new StringBuilder(512);
                int size = sb.Capacity;
                return QueryFullProcessImageName(hProc, 0, sb, ref size) ? sb.ToString() : string.Empty;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _debounceTimer.Stop();
            foreach (IntPtr h in _hooks)
            {
                NativeMethods.UnhookWinEvent(h);
            }
            _hooks.Clear();
        }
    }
}
