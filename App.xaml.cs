using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TopBar.Helpers;
using TopBar.Services;
using TopBar.Views;
using WpfApplication = System.Windows.Application;

namespace TopBar
{
    /// <summary>
    /// Bộ điều phối vòng đời toàn ứng dụng Facos:
    /// Single Instance (Mutex), khởi tạo lười để tối ưu RAM, quản lý Dock + khôi phục Taskbar Windows an toàn khi thoát.
    /// </summary>
    public partial class App : WpfApplication
    {
        private Mutex? _singleInstanceMutex;
        private bool _ownsMutex;

        private SettingsService? _settingsService;
        private WindowTrackerService? _windowTrackerService;
        private TaskbarManagerService? _taskbarManagerService;
        private DockService? _dockService;
        private DockWindow? _dockWindow;
        private IslandWindow? _islandWindow;
        private BarWindow? _barWindow;
        private SettingsWindow? _settingsWindow;
        private INotifier? _notifier;

        private FullscreenDetectorService? _fullscreenDetector;
        private TrayIconService? _trayIconService;

        private TranslationService? _translationService;
        private OcrService? _ocrService;
        private SelectionTranslateService? _selectionTranslateService;
        private HotkeyService? _hotkeyService;
        private ScreenTranslateWindow? _activeScreenTranslateWindow;

        private bool _isTopBarTempHidden;
        private bool _isCleanedUp;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            if (e.Args.Any(a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase)))
            {
                TaskbarManagerService.ForceRestoreStatic();
                Shutdown();
                return;
            }

            AttachGlobalExceptionHandlers();

            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\Facos_SingleInstance_Mutex", out bool createdNew);
            _ownsMutex = createdNew;
            if (!createdNew)
            {
                Logger.Info("Facos đang chạy ở một phiên khác. Thoát bản mới.");
                Shutdown();
                return;
            }

            try
            {
                Logger.Info("Facos bắt đầu khởi chạy.");
                SystemEvents.SessionEnding += OnSessionEnding;
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

                _settingsService = new SettingsService();
                _windowTrackerService = new WindowTrackerService(Dispatcher);
                _taskbarManagerService = new TaskbarManagerService(Dispatcher);
                _dockService = new DockService(_settingsService);

                _islandWindow = new IslandWindow(_settingsService);
                _notifier = new IslandNotifier(_islandWindow);

                _barWindow = new BarWindow(_settingsService, _notifier, _windowTrackerService);
                _barWindow.LayoutUpdatedForMonitor += () =>
                {
                    _islandWindow?.RepositionOnPrimaryMonitor();
                    EnsureIslandAboveBar();
                };
                _barWindow.EnsureIslandOnTop += EnsureIslandAboveBar;
                _barWindow.ConfigureExternalActions(
                    TriggerScreenTranslateAsync,
                    HideAllOverlaysForCapture,
                    RestoreAllOverlaysAfterCapture,
                    () => OpenSettingsWindowTab(0),
                    () => OpenSettingsWindowTab(2));
                _barWindow.ConfigureMediaActions(
                    () => _islandWindow.CurrentMediaState,
                    () => _islandWindow.PreviousMedia(),
                    () => _islandWindow.ToggleMediaPlayPause(),
                    () => _islandWindow.NextMedia());
                _islandWindow.MediaStateUpdated += state => _barWindow?.NotifyMediaStateUpdated(state);

                _dockWindow = new DockWindow(
                    _settingsService,
                    _dockService,
                    _windowTrackerService,
                    _notifier,
                    () => OpenSettingsWindowTab(2),
                    RestoreTaskbarNow);

                _barWindow.Show();
                _islandWindow.Show();
                _islandWindow.BringToTopMost();
                if (_settingsService.Current.EnableMacDock)
                {
                    _dockWindow.Show();
                }

                ApplyDockSettings();
                ApplyFullscreenDetectorSetting();
                ApplyTranslationSettings();
                SetupTrayIcon();

                var startupTrim = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                startupTrim.Tick += (_, _) =>
                {
                    startupTrim.Stop();
                    WindowHelper.TrimProcessMemory(compactLoh: true);
                };
                startupTrim.Start();
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi nghiêm trọng khi khởi động Facos.", ex);
                CleanupAll();
                Shutdown(1);
            }
        }

        private void ApplyFullscreenDetectorSetting()
        {
            if (_settingsService == null) return;

            if (_settingsService.Current.EnableHideOnFullscreen)
            {
                if (_fullscreenDetector == null)
                {
                    _fullscreenDetector = new FullscreenDetectorService(Dispatcher);
                    _fullscreenDetector.FullscreenOnPrimaryChanged += OnFullscreenOnPrimaryChanged;
                }
            }
            else
            {
                if (_fullscreenDetector != null)
                {
                    _fullscreenDetector.FullscreenOnPrimaryChanged -= OnFullscreenOnPrimaryChanged;
                    _fullscreenDetector.Dispose();
                    _fullscreenDetector = null;
                }
                OnFullscreenOnPrimaryChanged(false);
            }
        }

        private void OpenSettingsWindow() => OpenSettingsWindowTab(0);

        private void OpenSettingsWindowTab(int tabIndex)
        {
            if (_settingsService == null) return;

            if (_settingsWindow != null)
            {
                _settingsWindow.SelectTab(tabIndex);
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = new SettingsWindow(
                _settingsService,
                onAppearanceOrGeneralChanged: () =>
                {
                    ApplyFullscreenDetectorSetting();
                    _barWindow?.ApplyThemeAndEffects();
                    _dockWindow?.ApplyDockSettings();
                    _islandWindow?.ApplyThemeSettings();
                    _islandWindow?.ApplyModuleSettings();
                    _trayIconService?.SyncMenuChecks();
                },
                onModulesChanged: () =>
                {
                    _barWindow?.ApplyModuleSettings();
                    _dockWindow?.ApplyDockSettings();
                    _islandWindow?.ApplyModuleSettings();
                    ApplyTranslationSettings();
                    _trayIconService?.SyncMenuChecks();
                },
                onTranslateChanged: () =>
                {
                    _hotkeyService?.Dispose();
                    _hotkeyService = null;
                    ApplyTranslationSettings();
                    _notifier?.Notify("Đã cập nhật cài đặt dịch", NotificationKind.Success);
                },
                onDockChanged: ApplyDockSettings,
                onRestoreTaskbarNow: RestoreTaskbarNow,
                initialTabIndex: tabIndex);

            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                WindowHelper.TrimProcessMemory(compactLoh: true);
            };
            _settingsWindow.Show();
            _settingsWindow.Activate();
        }

        private void SetupTrayIcon()
        {
            if (_settingsService == null) return;

            _trayIconService = new TrayIconService(_settingsService);
            _trayIconService.OpenSettingsRequested += OpenSettingsWindow;
            _trayIconService.FullscreenOptionChanged += ApplyFullscreenDetectorSetting;

            _trayIconService.ToggleTopBarRequested += () =>
            {
                _isTopBarTempHidden = !_isTopBarTempHidden;
                _barWindow?.SetTemporaryHidden(_isTopBarTempHidden);
                _islandWindow?.SetTemporaryHidden(_isTopBarTempHidden);
                _dockWindow?.SetTemporaryHidden(_isTopBarTempHidden);
                ApplyDockSettings();
                _trayIconService.SetTopBarHiddenState(_isTopBarTempHidden);
            };

            _trayIconService.DockOptionChanged += ApplyDockSettings;
            _trayIconService.RestoreTaskbarRequested += () =>
            {
                _settingsService.Update(s => s.ReplaceWindowsTaskbar = false);
                RestoreTaskbarNow();
                ApplyDockSettings();
            };

            _trayIconService.ModulesChanged += () =>
            {
                _barWindow?.ApplyThemeAndEffects();
                _barWindow?.ApplyModuleSettings();
                _dockWindow?.ApplyDockSettings();
                _islandWindow?.ApplyThemeSettings();
                _islandWindow?.ApplyModuleSettings();
                ApplyTranslationSettings();
            };

            _trayIconService.OpenDataFolderRequested += () =>
            {
                SystemActionsHelper.LaunchUriOrExe("explorer.exe", $"\"{Logger.DataDirectory}\"");
            };

            _trayIconService.ExitRequested += () => Shutdown();
        }

        private void OnFullscreenOnPrimaryChanged(bool isFullscreen)
        {
            _barWindow?.SetFullscreenHidden(isFullscreen);
            _islandWindow?.SetFullscreenHidden(isFullscreen);
            _dockWindow?.SetFullscreenHidden(isFullscreen);
        }

        private void ApplyDockSettings()
        {
            if (_settingsService == null) return;
            Models.AppSettings s = _settingsService.Current;

            _dockWindow?.ApplyDockSettings();

            bool hideWinTaskbar = s.EnableMacDock && s.ReplaceWindowsTaskbar && !_isTopBarTempHidden;
            _taskbarManagerService?.SetTaskbarHidden(hideWinTaskbar);
            _trayIconService?.SyncMenuChecks();
        }

        private void RestoreTaskbarNow()
        {
            _taskbarManagerService?.RestoreTaskbar();
            _trayIconService?.SyncMenuChecks();
            _notifier?.Notify("Đã khôi phục Taskbar Windows", NotificationKind.Success);
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            _taskbarManagerService?.RestoreTaskbar();
        }

        private void OnProcessExit(object? sender, EventArgs e)
        {
            TaskbarManagerService.ForceRestoreStatic();
        }

        /// <summary>
        /// Khóa cứng thứ tự Z-order: Dynamic Island luôn nằm ngay phía trên thanh TopBar, không bao giờ bị chìm khi minimize app.
        /// </summary>
        private void EnsureIslandAboveBar()
        {
            if (_islandWindow == null || _islandWindow.Visibility != Visibility.Visible) return;

            IntPtr islandHwnd = _islandWindow.HwndHandle;
            if (islandHwnd == IntPtr.Zero) return;

            _islandWindow.BringToTopMost();

            IntPtr barHwnd = _barWindow?.HwndHandle ?? IntPtr.Zero;
            if (barHwnd == IntPtr.Zero) return;

            // Kiểm tra xem BarWindow có đang nằm trên IslandWindow hay không; chỉ chèn lại phía dưới nếu có
            IntPtr probe = NativeMethods.GetWindow(islandHwnd, NativeMethods.GW_HWNDPREV);
            bool barIsAbove = false;
            for (int i = 0; i < 6 && probe != IntPtr.Zero; i++)
            {
                if (probe == barHwnd)
                {
                    barIsAbove = true;
                    break;
                }
                probe = NativeMethods.GetWindow(probe, NativeMethods.GW_HWNDPREV);
            }

            if (barIsAbove)
            {
                NativeMethods.SetWindowPos(
                    barHwnd,
                    islandHwnd,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        }

        private void ApplyTranslationSettings()
        {
            if (_settingsService == null || _notifier == null) return;

            if (_settingsService.Current.EnableTranslate)
            {
                _translationService ??= new TranslationService(_settingsService);
                _ocrService ??= new OcrService(_settingsService);
                _selectionTranslateService ??= new SelectionTranslateService(
                    _translationService,
                    _notifier,
                    Dispatcher,
                    () => _islandWindow?.ClipboardMonitor);

                if (_hotkeyService == null)
                {
                    _hotkeyService = new HotkeyService(_notifier);
                    _hotkeyService.Register(
                        _settingsService.Current.SelectionTranslateHotkey,
                        () => { if (_selectionTranslateService != null) _ = _selectionTranslateService.TriggerAsync(); });
                    _hotkeyService.Register(
                        _settingsService.Current.ScreenTranslateHotkey,
                        () => _ = TriggerScreenTranslateAsync());
                }
            }
            else
            {
                _hotkeyService?.Dispose();
                _hotkeyService = null;

                _selectionTranslateService?.Dispose();
                _selectionTranslateService = null;

                _ocrService = null;
                _translationService = null;
            }
        }

        private async Task TriggerScreenTranslateAsync()
        {
            if (_settingsService == null || !_settingsService.Current.EnableTranslate) return;

            _translationService ??= new TranslationService(_settingsService);
            _ocrService ??= new OcrService(_settingsService);

            if (_activeScreenTranslateWindow != null)
            {
                _activeScreenTranslateWindow.Close();
                _activeScreenTranslateWindow = null;
            }

            try
            {
                ScreenCaptureResult capture = await ScreenCaptureHelper.CaptureMonitorAtCursorAsync(
                    HideAllOverlaysForCapture,
                    RestoreAllOverlaysAfterCapture);

                var win = new ScreenTranslateWindow(capture, _ocrService, _translationService);
                _activeScreenTranslateWindow = win;
                win.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeScreenTranslateWindow, win))
                    {
                        _activeScreenTranslateWindow = null;
                    }
                };
                win.Show();
            }
            catch (Exception ex)
            {
                Logger.Error("Không thể mở cửa sổ Dịch màn hình.", ex);
                _notifier?.Notify("Lỗi chụp màn hình để dịch", NotificationKind.Error);
            }
        }

        private void HideAllOverlaysForCapture()
        {
            _barWindow?.HideForScreenCapture();
            _islandWindow?.HideForScreenCapture();
            _dockWindow?.HideForScreenCapture();
        }

        private void RestoreAllOverlaysAfterCapture()
        {
            _barWindow?.RestoreAfterScreenCapture();
            _islandWindow?.RestoreAfterScreenCapture();
            _dockWindow?.RestoreAfterScreenCapture();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            CleanupAll();
            base.OnExit(e);
        }

        private void CleanupAll()
        {
            if (_isCleanedUp) return;
            _isCleanedUp = true;

            try
            {
                SystemEvents.SessionEnding -= OnSessionEnding;
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

                _taskbarManagerService?.RestoreTaskbar();
                _taskbarManagerService?.Dispose();
                _taskbarManagerService = null;

                _settingsWindow?.Close();
                _settingsWindow = null;

                _activeScreenTranslateWindow?.Close();
                _activeScreenTranslateWindow = null;

                _hotkeyService?.Dispose();
                _hotkeyService = null;

                _selectionTranslateService?.Dispose();
                _selectionTranslateService = null;

                _fullscreenDetector?.Dispose();
                _fullscreenDetector = null;

                if (_dockWindow != null)
                {
                    _dockWindow.Close();
                    _dockWindow.Dispose();
                    _dockWindow = null;
                }

                if (_islandWindow != null)
                {
                    _islandWindow.Close();
                    _islandWindow.Dispose();
                    _islandWindow = null;
                }

                if (_barWindow != null)
                {
                    _barWindow.Close();
                    _barWindow.Dispose();
                    _barWindow = null;
                }

                _windowTrackerService?.Dispose();
                _windowTrackerService = null;

                _trayIconService?.Dispose();
                _trayIconService = null;

                _settingsService?.SaveImmediate();
                _settingsService?.Dispose();
                _settingsService = null;
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi trong quá trình dọn dẹp khi thoát Facos.", ex);
            }
            finally
            {
                if (_ownsMutex && _singleInstanceMutex != null)
                {
                    try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                    _singleInstanceMutex.Dispose();
                    _singleInstanceMutex = null;
                }
            }
        }

        private void AttachGlobalExceptionHandlers()
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Logger.Error("Lỗi UI chưa được xử lý (DispatcherUnhandledException).", e.Exception);
            e.Handled = true;
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Logger.Error("Lỗi AppDomain chưa được xử lý.", e.ExceptionObject as Exception);
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            Logger.Error("Lỗi Task chạy ngầm chưa được quan sát.", e.Exception);
            e.SetObserved();
        }
    }
}
