using System;
using System.IO;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32;
using TopBar.Helpers;

namespace TopBar.Services
{
    public sealed class MicStatus
    {
        public bool IsActive { get; init; }
        public string AppName { get; init; } = string.Empty;
        public TimeSpan Elapsed { get; init; }
    }

    /// <summary>
    /// Theo dõi trạng thái sử dụng Micro theo thời gian thực qua Registry CapabilityAccessManager
    /// bằng RegNotifyChangeKeyValue (không polling). Chỉ chạy Timer 1 giây khi Mic đang bật để đếm mm:ss.
    /// </summary>
    public sealed class MicrophoneMonitorService : IDisposable
    {
        private const string MicConsentSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _elapsedTimer;
        private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        private readonly AutoResetEvent _regEvent = new AutoResetEvent(false);
        private Thread? _watchThread;

        private bool _isActive;
        private string _activeAppName = string.Empty;
        private DateTime _activeStartUtc;
        private bool _disposed;

        public event Action<MicStatus>? MicStatusChanged;

        public MicStatus CurrentStatus => new MicStatus
        {
            IsActive = _isActive,
            AppName = _activeAppName,
            Elapsed = _isActive ? (DateTime.UtcNow - _activeStartUtc) : TimeSpan.Zero
        };

        public MicrophoneMonitorService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

            // Timer 1 giây CHỈ chạy khi có ứng dụng đang dùng Micro
            _elapsedTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _elapsedTimer.Tick += (_, _) =>
            {
                if (_disposed || !_isActive) return;
                MicStatusChanged?.Invoke(CurrentStatus);
            };

            StartWatchThread();
            CheckRegistryStateOnUi();
        }

        private void StartWatchThread()
        {
            _watchThread = new Thread(WatchLoop)
            {
                IsBackground = true,
                Name = "TopBar_MicRegistryWatcher"
            };
            _watchThread.Start();
        }

        private void WatchLoop()
        {
            IntPtr hKey = IntPtr.Zero;
            try
            {
                int openRes = NativeMethods.RegOpenKeyEx(
                    NativeMethods.HKEY_CURRENT_USER,
                    MicConsentSubKey,
                    0,
                    NativeMethods.KEY_READ | NativeMethods.KEY_NOTIFY,
                    out hKey);

                if (openRes != 0 || hKey == IntPtr.Zero)
                {
                    Logger.Warn($"Không mở được Registry theo dõi Micro (mã {openRes}).");
                    return;
                }

                WaitHandle[] handles = new WaitHandle[] { _stopEvent, _regEvent };
                IntPtr regEventHandle = _regEvent.SafeWaitHandle.DangerousGetHandle();

                while (!_stopEvent.WaitOne(0))
                {
                    int notifyRes = NativeMethods.RegNotifyChangeKeyValue(
                        hKey,
                        bWatchSubtree: true,
                        NativeMethods.REG_NOTIFY_CHANGE_NAME | NativeMethods.REG_NOTIFY_CHANGE_LAST_SET,
                        regEventHandle,
                        fAsynchronous: true);

                    if (notifyRes != 0)
                    {
                        break;
                    }

                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0) // _stopEvent
                    {
                        break;
                    }

                    _dispatcher.BeginInvoke(CheckRegistryStateOnUi);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi luồng theo dõi Registry Micro.", ex);
            }
            finally
            {
                if (hKey != IntPtr.Zero)
                {
                    NativeMethods.RegCloseKey(hKey);
                }
            }
        }

        private void CheckRegistryStateOnUi()
        {
            if (_disposed) return;

            (bool active, string appName) = ScanMicrophoneConsentStore();
            if (active == _isActive && appName == _activeAppName)
            {
                return;
            }

            _isActive = active;
            _activeAppName = appName;

            if (_isActive)
            {
                _activeStartUtc = DateTime.UtcNow;
                _elapsedTimer.Start();
            }
            else
            {
                _elapsedTimer.Stop();
            }

            MicStatusChanged?.Invoke(CurrentStatus);
        }

        private static (bool Active, string AppName) ScanMicrophoneConsentStore()
        {
            try
            {
                using RegistryKey? root = Registry.CurrentUser.OpenSubKey(MicConsentSubKey, writable: false);
                if (root == null) return (false, string.Empty);

                foreach (string subName in root.GetSubKeyNames())
                {
                    if (string.Equals(subName, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                    {
                        using RegistryKey? nonPackaged = root.OpenSubKey(subName, writable: false);
                        if (nonPackaged == null) continue;

                        foreach (string npName in nonPackaged.GetSubKeyNames())
                        {
                            using RegistryKey? appKey = nonPackaged.OpenSubKey(npName, writable: false);
                            if (IsKeyUsingMic(appKey))
                            {
                                return (true, CleanNonPackagedName(npName));
                            }
                        }
                    }
                    else
                    {
                        using RegistryKey? appKey = root.OpenSubKey(subName, writable: false);
                        if (IsKeyUsingMic(appKey))
                        {
                            return (true, CleanPackagedName(subName));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không đọc được trạng thái Micro từ Registry: {ex.Message}");
            }

            return (false, string.Empty);
        }

        private static bool IsKeyUsingMic(RegistryKey? key)
        {
            if (key == null) return false;
            object? startObj = key.GetValue("LastUsedTimeStart");
            object? stopObj = key.GetValue("LastUsedTimeStop");

            long start = startObj is long s ? s : 0;
            long stop = stopObj is long st ? st : -1;
            return start > 0 && stop == 0;
        }

        private static string CleanNonPackagedName(string raw)
        {
            string path = raw.Replace('#', '\\');
            string name = Path.GetFileNameWithoutExtension(path);
            return string.IsNullOrWhiteSpace(name) ? "Ứng dụng" : name;
        }

        private static string CleanPackagedName(string raw)
        {
            int underscore = raw.IndexOf('_');
            string baseName = underscore > 0 ? raw[..underscore] : raw;
            int lastDot = baseName.LastIndexOf('.');
            return lastDot >= 0 && lastDot < baseName.Length - 1
                ? baseName[(lastDot + 1)..]
                : baseName;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _elapsedTimer.Stop();
            _stopEvent.Set();

            if (_watchThread != null && _watchThread.IsAlive)
            {
                _watchThread.Join(500);
            }

            _stopEvent.Dispose();
            _regEvent.Dispose();
        }
    }
}
