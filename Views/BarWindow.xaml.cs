using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TopBar.Helpers;
using TopBar.Models;
using TopBar.Services;
using MediaState = TopBar.Services.MediaState;
using WpfApplication = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfImage = System.Windows.Controls.Image;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace TopBar.Views
{
    public sealed class BarMenuItemModel
    {
        public bool IsSeparator { get; init; }
        public string Title { get; init; } = string.Empty;
        public string ShortcutText { get; init; } = string.Empty;
        public Geometry? IconGeometry { get; init; }
        public WpfBrush IconBrush { get; init; } = WpfBrushes.White;
        public bool IsEnabled { get; init; } = true;
        public Action? Action { get; init; }

        public Visibility SeparatorVisibility => IsSeparator ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ItemVisibility => IsSeparator ? Visibility.Collapsed : Visibility.Visible;
    }

    public partial class BarWindow : Window, IDisposable
    {
        private const int MaxTopBarRunningIcons = 6;

        private readonly SettingsService _settingsService;
        private readonly INotifier _notifier;
        private readonly AppBarHelper _appBarHelper;
        private readonly Dictionary<string, int> _runningCycleIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private WeatherService? _weatherService;
        private TimerService? _timerService;
        private WifiService? _wifiService;
        private BluetoothService? _bluetoothService;
        private AudioService? _audioService;
        private BatteryService? _batteryService;
        private KeyboardLayoutService? _keyboardLayoutService;
        private WindowTrackerService? _runningAppsTracker;
        private readonly WindowTrackerService? _sharedWindowTracker;
        private bool _subscribedRunningApps;
        private QuickSearchService? _quickSearchService;
        private ClockService? _clockService;

        private Func<Task>? _screenTranslateAsync;
        private Action? _hideAllOverlaysAction;
        private Action? _showAllOverlaysAction;
        private Action? _openSettingsAction;
        private Action? _openDockSettingsAction;
        private Func<MediaState>? _getMediaState;
        private Action? _mediaPrevAction;
        private Action? _mediaPlayPauseAction;
        private Action? _mediaNextAction;
        private bool _isUpdatingCcSliders;

        private IntPtr _hwnd;
        private double _dpiScale = 1.0;
        private WpfColor _currentPopupTint = WpfColor.FromRgb(0x18, 0x18, 0x1B);
        private DateTime _calendarDisplayMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
        private bool _isTemporarilyHidden;
        private bool _isFullscreenHidden;
        private bool _isUpdatingVolumeSlider;
        private bool _isUpdatingBrightnessSlider;
        private WpfButton? _activeMenuAnchor;
        private WpfButton? _lastClosedMenuAnchor;
        private Popup? _currentOpenPopup;
        private Popup? _lastClosedPopup;
        private DateTime _lastPopupOpenedUtc = DateTime.MinValue;
        private DateTime _lastPopupClosedUtc = DateTime.MinValue;
        private IntPtr _popupMouseHook;
        private NativeMethods.LowLevelMouseProc? _popupMouseDelegate;
        private bool _disposed;

        // Theo dõi ứng dụng đang hoạt động bên trái (kiểu Finder) & ghim cửa sổ Always-On-Top
        private IntPtr _foregroundHook;
        private IntPtr _minimizeHook;
        private NativeMethods.WinEventDelegate? _foregroundDelegate;
        private System.Windows.Threading.DispatcherTimer? _islandTopRetryTimer;
        private System.Windows.Threading.DispatcherTimer? _thawAutoCollapseTimer;
        private HwndSource? _barHwndSource;
        private IntPtr _lastActiveUserHwnd;
        private string _lastActiveAppTitle = "Finder";
        private string? _lastActiveExePath;
        private uint _lastActiveProcessId;
        private readonly HashSet<IntPtr> _pinnedTopMostHwnds = new HashSet<IntPtr>();
        private bool _isThawExpanded;

        public IntPtr HwndHandle => _hwnd;

        /// <summary>
        /// Kích hoạt khi vị trí/DPI thanh trên thay đổi để Dynamic Island căn giữa lại.
        /// </summary>
        public event Action? LayoutUpdatedForMonitor;

        /// <summary>
        /// Kích hoạt mỗi khi Z-order thay đổi (minimize app, đóng popup, đổi foreground) để giữ Dynamic Island &amp; Hố đen luôn nổi trên BarWindow.
        /// </summary>
        public event Action? EnsureIslandOnTop;

        public BarWindow(SettingsService settingsService, INotifier notifier, WindowTrackerService? sharedWindowTracker = null)
        {
            InitializeComponent();
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
            _sharedWindowTracker = sharedWindowTracker;
            _appBarHelper = new AppBarHelper();

            SourceInitialized += OnSourceInitialized;
            MouseLeftButtonDown += (_, _) => CloseAllPopups();
            Closed += OnWindowClosed;
        }

        public void ConfigureExternalActions(
            Func<Task>? screenTranslateAsync,
            Action? hideAllOverlays,
            Action? showAllOverlays,
            Action? openSettings,
            Action? openDockSettings = null)
        {
            _screenTranslateAsync = screenTranslateAsync;
            _hideAllOverlaysAction = hideAllOverlays;
            _showAllOverlaysAction = showAllOverlays;
            _openSettingsAction = openSettings;
            _openDockSettingsAction = openDockSettings;
        }

        public void ConfigureMediaActions(
            Func<MediaState>? getMediaState,
            Action? prev,
            Action? playPause,
            Action? next)
        {
            _getMediaState = getMediaState;
            _mediaPrevAction = prev;
            _mediaPlayPauseAction = playPause;
            _mediaNextAction = next;
        }

        public void NotifyMediaStateUpdated(MediaState state)
        {
            if (_disposed || !ControlCenterPopup.IsOpen) return;
            UpdateControlCenterMedia(state);
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _hwnd = WindowHelper.ConfigureToolWindow(this, noActivate: true);
            _barHwndSource = HwndSource.FromHwnd(_hwnd);
            _barHwndSource?.AddHook(BarWndProc);

            int barHeight = GetConfiguredBarHeight();

            AppBarHelper.GetPrimaryMonitorRect(out _dpiScale);
            _appBarHelper.Register(this, AppBarEdge.Top, barHeight, autoPositionWindow: true);
            _appBarHelper.PositionUpdated += _ => LayoutUpdatedForMonitor?.Invoke();

            _foregroundDelegate = OnForegroundWindowEvent;
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
            _minimizeHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
                NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero,
                _foregroundDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT);
            RefreshActiveAppState(NativeMethods.GetForegroundWindow());

            ApplyThemeAndEffects();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            ApplyModuleSettings();
        }

        private IntPtr BarWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_MOUSEACTIVATE = 0x0021;
            const int MA_NOACTIVATE = 3;
            const int WM_WINDOWPOSCHANGED = 0x0047;

            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }

            if (msg == WM_WINDOWPOSCHANGED && !_disposed)
            {
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, () => EnsureIslandOnTop?.Invoke());
            }

            return IntPtr.Zero;
        }

        private void ScheduleEnsureIslandOnTop()
        {
            if (_disposed) return;
            EnsureIslandOnTop?.Invoke();

            if (_islandTopRetryTimer == null)
            {
                _islandTopRetryTimer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(150)
                };
                _islandTopRetryTimer.Tick += (_, _) =>
                {
                    _islandTopRetryTimer.Stop();
                    if (!_disposed) EnsureIslandOnTop?.Invoke();
                };
            }
            _islandTopRetryTimer.Stop();
            _islandTopRetryTimer.Start();
        }

        private int GetConfiguredBarHeight() => Math.Clamp(_settingsService.Current.BarHeight, 26, 38);

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                AppBarHelper.GetPrimaryMonitorRect(out _dpiScale);
                if (!_isTemporarilyHidden && !_isFullscreenHidden)
                {
                    _appBarHelper.UpdatePosition(GetConfiguredBarHeight());
                }
                LayoutUpdatedForMonitor?.Invoke();
            });
        }

        /// <summary>
        /// Đồng bộ tách biệt: Màu thanh Bar, Màu Bảng mở rộng (Popup), Hiệu ứng (Đơn giản / Mờ / Kính lỏng 3D giọt nước),
        /// Kiểu thanh (Gắn liền / Nổi bo góc), Chiều cao & Chế độ Eco.
        /// </summary>
        public void ApplyThemeAndEffects()
        {
            if (_disposed) return;
            AppSettings s = _settingsService.Current;

            int barHeight = GetConfiguredBarHeight();
            if (Math.Abs(Height - barHeight) > 0.5)
            {
                Height = barHeight;
                if (_hwnd != IntPtr.Zero && _appBarHelper.IsRegistered && !_isTemporarilyHidden && !_isFullscreenHidden)
                {
                    _appBarHelper.UpdatePosition(barHeight);
                }
            }

            WpfColor baseAccent = ParseColor(s.CustomAccentColorHex, WpfColor.FromRgb(0x3B, 0x82, 0xF6));

            // 1. Bảng màu cho thanh TopBar
            ResolveBarPalette(s, baseAccent, out WpfColor barColor, out WpfColor barTextColor, out WpfColor accentColor, out bool barIsLight);

            // 2. Bảng màu riêng cho Các bảng mở rộng (Popup)
            ResolvePanelPalette(s, barColor, barTextColor, accentColor, barIsLight, out WpfColor popupBaseColor, out WpfColor panelTextColor, out bool panelIsLight);

            _currentPopupTint = popupBaseColor;

            WpfColor barMutedColor = barIsLight ? WpfColor.FromRgb(0x52, 0x52, 0x5B) : WpfColor.FromRgb(0xB4, 0xB4, 0xBE);
            WpfColor panelMutedColor = panelIsLight ? WpfColor.FromRgb(0x52, 0x52, 0x5B) : WpfColor.FromRgb(0xB4, 0xB4, 0xBE);

            WpfColor hoverColor = panelIsLight ? WpfColor.FromArgb(0x1E, 0x00, 0x00, 0x00) : WpfColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
            WpfColor ctrlBg = panelIsLight ? WpfColor.FromArgb(0x16, 0x00, 0x00, 0x00) : WpfColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
            WpfColor ctrlHover = panelIsLight ? WpfColor.FromArgb(0x28, 0x00, 0x00, 0x00) : WpfColor.FromArgb(0x36, 0xFF, 0xFF, 0xFF);
            WpfColor sepColor = panelIsLight ? WpfColor.FromArgb(0x22, 0x00, 0x00, 0x00) : WpfColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF);

            // Tạo hiệu ứng nền Kính lỏng (3D giọt nước lồi nhẹ) hoặc Mờ hoặc Đơn giản cho Popup
            WpfBrush popupBgBrush = CreatePopupSurfaceBrush(s.GlassEffect, popupBaseColor, panelIsLight);
            WpfBrush popupBorderBrush = WindowHelper.CreatePopupBorderBrush(s.GlassEffect, panelIsLight);

            SetFrozenResource("BarTextBrush", barTextColor);
            SetFrozenResource("BarMutedTextBrush", barMutedColor);
            SetFrozenResource("PanelTextBrush", panelTextColor);
            SetFrozenResource("PanelMutedTextBrush", panelMutedColor);
            SetFrozenBrush("PopupBgBrush", popupBgBrush);
            SetFrozenBrush("PopupBorderBrush", popupBorderBrush);
            SetFrozenResource("HoverBgBrush", hoverColor);
            SetFrozenResource("ControlBgBrush", ctrlBg);
            SetFrozenResource("ControlHoverBgBrush", ctrlHover);
            SetFrozenResource("SeparatorBrush", sepColor);
            SetFrozenResource("AccentBlueBrush", accentColor);

            if (_hwnd != IntPtr.Zero)
            {
                WindowHelper.ApplyBarBackdrop(this, s.GlassEffect, s.BarTheme, s.BarGeometry, barColor, barIsLight);
            }

            WpfColor customBorderColor = ParseColor(s.CustomBarBorderColorHex, WpfColor.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            WpfBrush barBorderBrush = WindowHelper.CreateBarBorderBrush(s.BarBorder, s.GlassEffect, customBorderColor, accentColor, barIsLight);

            // Kiểu thanh Docked vs Floating pill bo góc + Viền thanh TopBar
            if (s.BarGeometry == BarGeometryMode.Floating)
            {
                byte floatAlpha = s.GlassEffect == GlassEffectMode.LiquidGlass ? (byte)0x38
                                : s.GlassEffect == GlassEffectMode.Blur ? (byte)0x92
                                : (byte)0xE8;
                var floatBg = new WpfSolidColorBrush(WpfColor.FromArgb(floatAlpha, barColor.R, barColor.G, barColor.B));
                floatBg.Freeze();

                FloatingBarBorder.Background = floatBg;
                FloatingBarBorder.BorderBrush = barBorderBrush;
                FloatingBarBorder.BorderThickness = s.BarBorder == BarBorderMode.None ? new Thickness(0) : new Thickness(1.2);
                FloatingBarBorder.Visibility = Visibility.Visible;
                BarBottomHairline.Visibility = Visibility.Collapsed;
                MainDockPanel.Margin = new Thickness(16, 2, 18, 1);
            }
            else
            {
                FloatingBarBorder.Visibility = Visibility.Collapsed;
                MainDockPanel.Margin = new Thickness(8, 0, 10, 0);
                if (s.BarBorder == BarBorderMode.None)
                {
                    BarBottomHairline.Visibility = Visibility.Collapsed;
                }
                else
                {
                    BarBottomHairline.BorderBrush = barBorderBrush;
                    BarBottomHairline.BorderThickness = s.BarBorder == BarBorderMode.Hairline
                        ? new Thickness(0, 0, 0, 1)
                        : new Thickness(0, 0, 0, 1.5);
                    BarBottomHairline.Visibility = Visibility.Visible;
                }
            }

            ActiveAppBtn.Visibility = s.EnableActiveAppMenu ? Visibility.Visible : Visibility.Collapsed;
            ControlCenterButton.Visibility = s.EnableControlCenter ? Visibility.Visible : Visibility.Collapsed;

            Thickness itemMargin = s.BarSpacing switch
            {
                BarSpacingMode.Compact => new Thickness(0, 2, 0, 2),
                BarSpacingMode.Relaxed => new Thickness(4, 2, 4, 2),
                _ => new Thickness(1.5, 2, 1.5, 2)
            };

            ClickEffectMode effectiveClick = s.EcoMode ? ClickEffectMode.Standard : s.ClickEffect;
            WpfButton[] barButtons =
            {
                MenuWindowsBtn, ActiveAppBtn, MenuDocsBtn, MenuUtilsBtn, MenuWindowsMgrBtn,
                BgAppsButton, SearchButton, ThawToggleBtn, WeatherButton, TimerButton,
                WifiButton, BluetoothButton, DisplayButton, VolumeButton,
                BatteryButton, KeyboardButton, ControlCenterButton, NotificationButton, ClockButton
            };
            foreach (WpfButton b in barButtons)
            {
                b.Margin = itemMargin;
                ClickEffectBehavior.SetMode(b, effectiveClick);
            }

            ApplyThawAndZenState();
        }

        private static void ResolveBarPalette(
            AppSettings s,
            WpfColor customAccent,
            out WpfColor barColor,
            out WpfColor textColor,
            out WpfColor accentColor,
            out bool isLight)
        {
            accentColor = customAccent;
            isLight = s.BarTheme == BarThemeMode.Light;

            switch (s.BarTheme)
            {
                case BarThemeMode.Transparent:
                    barColor = WpfColor.FromArgb(0x01, 0x10, 0x10, 0x12);
                    textColor = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
                case BarThemeMode.Light:
                    barColor = WpfColor.FromArgb(0xD8, 0xF4, 0xF4, 0xF6);
                    textColor = WpfColor.FromRgb(0x18, 0x18, 0x1B);
                    break;
                case BarThemeMode.Red:
                    barColor = WpfColor.FromArgb(0xD2, 0x88, 0x13, 0x22);
                    textColor = WpfColor.FromRgb(0xFF, 0xF1, 0xF2);
                    accentColor = WpfColor.FromRgb(0xF4, 0x3F, 0x5E);
                    break;
                case BarThemeMode.Blue:
                    barColor = WpfColor.FromArgb(0xD2, 0x10, 0x32, 0x6E);
                    textColor = WpfColor.FromRgb(0xEF, 0xF6, 0xFF);
                    accentColor = WpfColor.FromRgb(0x3B, 0x82, 0xF6);
                    break;
                case BarThemeMode.Midnight:
                    barColor = WpfColor.FromArgb(0xD2, 0x0B, 0x13, 0x24);
                    textColor = WpfColor.FromRgb(0xE2, 0xE8, 0xF0);
                    break;
                case BarThemeMode.Purple:
                    barColor = WpfColor.FromArgb(0xD2, 0x3B, 0x12, 0x5E);
                    textColor = WpfColor.FromRgb(0xFA, 0xF5, 0xFF);
                    accentColor = WpfColor.FromRgb(0xA8, 0x55, 0xF7);
                    break;
                case BarThemeMode.Custom:
                    barColor = ParseColor(s.CustomBarColorHex, WpfColor.FromArgb(0xC8, 0x12, 0x10, 0x14));
                    textColor = ParseColor(s.CustomTextColorHex, WpfColor.FromRgb(0xF5, 0xF5, 0xF7));
                    double lum = (0.299 * textColor.R + 0.587 * textColor.G + 0.114 * textColor.B) / 255.0;
                    isLight = lum < 0.45;
                    break;
                default:
                    barColor = WpfColor.FromArgb(0xD8, 0x10, 0x10, 0x14);
                    textColor = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
            }
        }

        private static void ResolvePanelPalette(
            AppSettings s,
            WpfColor barColor,
            WpfColor barTextColor,
            WpfColor accentColor,
            bool barIsLight,
            out WpfColor popupBaseColor,
            out WpfColor panelTextColor,
            out bool isLight)
        {
            if (s.PanelTheme == PanelThemeMode.FollowBar)
            {
                if (s.BarTheme == BarThemeMode.Transparent)
                {
                    popupBaseColor = WpfColor.FromRgb(0x18, 0x18, 0x1C);
                    panelTextColor = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    isLight = false;
                }
                else
                {
                    popupBaseColor = WpfColor.FromRgb(barColor.R, barColor.G, barColor.B);
                    panelTextColor = barTextColor;
                    isLight = barIsLight;
                }
                return;
            }

            isLight = s.PanelTheme == PanelThemeMode.Light;
            switch (s.PanelTheme)
            {
                case PanelThemeMode.Light:
                    popupBaseColor = WpfColor.FromRgb(0xF4, 0xF4, 0xF7);
                    panelTextColor = WpfColor.FromRgb(0x18, 0x18, 0x1B);
                    break;
                case PanelThemeMode.Red:
                    popupBaseColor = WpfColor.FromRgb(0x5B, 0x10, 0x1A);
                    panelTextColor = WpfColor.FromRgb(0xFF, 0xF1, 0xF2);
                    break;
                case PanelThemeMode.Blue:
                    popupBaseColor = WpfColor.FromRgb(0x10, 0x28, 0x52);
                    panelTextColor = WpfColor.FromRgb(0xEF, 0xF6, 0xFF);
                    break;
                case PanelThemeMode.Midnight:
                    popupBaseColor = WpfColor.FromRgb(0x0F, 0x17, 0x2A);
                    panelTextColor = WpfColor.FromRgb(0xE2, 0xE8, 0xF0);
                    break;
                case PanelThemeMode.Purple:
                    popupBaseColor = WpfColor.FromRgb(0x2B, 0x10, 0x45);
                    panelTextColor = WpfColor.FromRgb(0xFA, 0xF5, 0xFF);
                    break;
                case PanelThemeMode.Custom:
                    WpfColor custom = ParseColor(s.CustomPanelColorHex, WpfColor.FromRgb(0x18, 0x18, 0x1C));
                    popupBaseColor = WpfColor.FromRgb(custom.R, custom.G, custom.B);
                    double lum = (0.299 * custom.R + 0.587 * custom.G + 0.114 * custom.B) / 255.0;
                    isLight = lum > 0.58;
                    panelTextColor = isLight ? WpfColor.FromRgb(0x18, 0x18, 0x1B) : WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
                default: // Dark
                    popupBaseColor = WpfColor.FromRgb(0x18, 0x18, 0x1C);
                    panelTextColor = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
            }
        }

        private static WpfBrush CreatePopupSurfaceBrush(GlassEffectMode glassMode, WpfColor baseColor, bool isLight)
        {
            if (glassMode == GlassEffectMode.LiquidGlass)
            {
                // Nền pha lê trong suốt sáng (không tối đen) dùng làm fallback trước khi LiquidGlassRenderer chụp nền thực tế
                var lgb = new LinearGradientBrush
                {
                    StartPoint = new System.Windows.Point(0, 0),
                    EndPoint = new System.Windows.Point(0.25, 1)
                };
                lgb.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x52, 0xFF, 0xFF, 0xFF), 0.0));
                lgb.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x28, 0xE2, 0xE8, 0xF0), 0.50));
                lgb.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x40, 0xFF, 0xFF, 0xFF), 1.0));
                lgb.Freeze();
                return lgb;
            }

            byte alpha = glassMode == GlassEffectMode.Blur ? (byte)0xAA : (byte)0xF0;
            var solid = new WpfSolidColorBrush(WpfColor.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
            solid.Freeze();
            return solid;
        }

        private void OpenGlassPopup(Popup popup, FrameworkElement? anchor = null)
        {
            if (_settingsService.Current.GlassEffect == GlassEffectMode.LiquidGlass)
            {
                double corner = popup == ControlCenterPopup ? 18.0 : 14.0;
                LiquidGlassRenderResult res = LiquidGlassRenderer.RenderForPopup(
                    popup,
                    anchor ?? popup.PlacementTarget as FrameworkElement,
                    corner,
                    _dpiScale,
                    _currentPopupTint);

                SetFrozenBrush("PopupBgBrush", res.BackgroundBrush);

                if (res.UseDarkText)
                {
                    SetFrozenResource("PanelTextBrush", WpfColor.FromRgb(0x11, 0x18, 0x27));
                    SetFrozenResource("PanelMutedTextBrush", WpfColor.FromRgb(0x4B, 0x55, 0x63));
                    SetFrozenResource("HoverBgBrush", WpfColor.FromArgb(0x22, 0x00, 0x00, 0x00));
                    SetFrozenResource("ControlBgBrush", WpfColor.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
                    SetFrozenResource("ControlHoverBgBrush", WpfColor.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
                    SetFrozenResource("SeparatorBrush", WpfColor.FromArgb(0x28, 0x00, 0x00, 0x00));
                }
                else
                {
                    SetFrozenResource("PanelTextBrush", WpfColor.FromRgb(0xFF, 0xFF, 0xFF));
                    SetFrozenResource("PanelMutedTextBrush", WpfColor.FromRgb(0xD4, 0xD4, 0xDC));
                    SetFrozenResource("HoverBgBrush", WpfColor.FromArgb(0x2C, 0xFF, 0xFF, 0xFF));
                    SetFrozenResource("ControlBgBrush", WpfColor.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
                    SetFrozenResource("ControlHoverBgBrush", WpfColor.FromArgb(0x3E, 0xFF, 0xFF, 0xFF));
                    SetFrozenResource("SeparatorBrush", WpfColor.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
                }
            }

            _currentOpenPopup = popup;
            _lastPopupOpenedUtc = DateTime.UtcNow;
            popup.IsOpen = true;
        }

        private bool ShouldSkipReopen(Popup targetPopup, bool wasOpen)
        {
            if (wasOpen) return true;
            return ReferenceEquals(_lastClosedPopup, targetPopup)
                && (DateTime.UtcNow - _lastPopupClosedUtc).TotalMilliseconds < 280;
        }

        private static void SetFrozenBrush(string key, WpfBrush brush)
        {
            if (brush.CanFreeze && !brush.IsFrozen)
            {
                brush.Freeze();
            }
            WpfApplication.Current.Resources[key] = brush;
        }

        private static void SetFrozenResource(string key, WpfColor color)
        {
            var brush = new WpfSolidColorBrush(color);
            brush.Freeze();
            WpfApplication.Current.Resources[key] = brush;
        }

        private static WpfColor ParseColor(string? hex, WpfColor fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex))
                {
                    return (WpfColor)WpfColorConverter.ConvertFromString(hex);
                }
            }
            catch { }
            return fallback;
        }

        public void ApplyModuleSettings()
        {
            AppSettings s = _settingsService.Current;

            BgAppsButton.Visibility = s.EnableBackgroundApps ? Visibility.Visible : Visibility.Collapsed;
            SearchButton.Visibility = s.EnableSearch ? Visibility.Visible : Visibility.Collapsed;
            if (!s.EnableSearch)
            {
                SearchPopup.IsOpen = false;
                _quickSearchService?.ReleaseIndex();
                _quickSearchService = null;
            }

            DisplayButton.Visibility = s.EnableBrightnessNightLight ? Visibility.Visible : Visibility.Collapsed;
            if (!s.EnableBrightnessNightLight) DisplayPopup.IsOpen = false;

            ControlCenterButton.Visibility = s.EnableControlCenter ? Visibility.Visible : Visibility.Collapsed;
            if (!s.EnableControlCenter) ControlCenterPopup.IsOpen = false;

            if (s.EnableWeather)
            {
                WeatherButton.Visibility = Visibility.Visible;
                if (_weatherService == null)
                {
                    _weatherService = new WeatherService(_settingsService, Dispatcher);
                    _weatherService.WeatherUpdated += OnWeatherUpdated;
                    OnWeatherUpdated(_weatherService.CurrentState);
                }
            }
            else
            {
                WeatherButton.Visibility = Visibility.Collapsed;
                if (_weatherService != null)
                {
                    _weatherService.WeatherUpdated -= OnWeatherUpdated;
                    _weatherService.Dispose();
                    _weatherService = null;
                }
            }

            if (s.EnableTimer)
            {
                TimerButton.Visibility = Visibility.Visible;
                if (_timerService == null)
                {
                    _timerService = new TimerService(Dispatcher, _notifier);
                    _timerService.TimerUpdated += OnTimerUpdated;
                    OnTimerUpdated(_timerService.CurrentState);
                }
            }
            else
            {
                TimerButton.Visibility = Visibility.Collapsed;
                TimerPopup.IsOpen = false;
                if (_timerService != null)
                {
                    _timerService.TimerUpdated -= OnTimerUpdated;
                    _timerService.Dispose();
                    _timerService = null;
                }
            }

            if (s.EnableWifi)
            {
                if (_wifiService == null)
                {
                    _wifiService = new WifiService(Dispatcher);
                    _wifiService.WifiChanged += OnWifiChanged;
                    OnWifiChanged(_wifiService.CurrentState);
                }
            }
            else
            {
                WifiButton.Visibility = Visibility.Collapsed;
                WifiPopup.IsOpen = false;
                if (_wifiService != null)
                {
                    _wifiService.WifiChanged -= OnWifiChanged;
                    _wifiService.Dispose();
                    _wifiService = null;
                }
            }

            if (s.EnableBluetooth)
            {
                if (_bluetoothService == null)
                {
                    _bluetoothService = new BluetoothService(Dispatcher);
                    _bluetoothService.BluetoothChanged += OnBluetoothChanged;
                    OnBluetoothChanged(_bluetoothService.CurrentState);
                }
            }
            else
            {
                BluetoothButton.Visibility = Visibility.Collapsed;
                BluetoothPopup.IsOpen = false;
                if (_bluetoothService != null)
                {
                    _bluetoothService.BluetoothChanged -= OnBluetoothChanged;
                    _bluetoothService.Dispose();
                    _bluetoothService = null;
                }
            }

            if (s.EnableVolume)
            {
                if (_audioService == null)
                {
                    _audioService = new AudioService(Dispatcher);
                    _audioService.AudioChanged += OnAudioChanged;
                    OnAudioChanged(_audioService.CurrentState);
                }
            }
            else
            {
                VolumeButton.Visibility = Visibility.Collapsed;
                VolumePopup.IsOpen = false;
                if (_audioService != null)
                {
                    _audioService.AudioChanged -= OnAudioChanged;
                    _audioService.Dispose();
                    _audioService = null;
                }
            }

            if (s.EnableBattery)
            {
                if (_batteryService == null)
                {
                    _batteryService = new BatteryService(Dispatcher);
                    _batteryService.BatteryChanged += OnBatteryChanged;
                    OnBatteryChanged(_batteryService.CurrentState);
                }
            }
            else
            {
                BatteryButton.Visibility = Visibility.Collapsed;
                BatteryPopup.IsOpen = false;
                if (_batteryService != null)
                {
                    _batteryService.BatteryChanged -= OnBatteryChanged;
                    _batteryService.Dispose();
                    _batteryService = null;
                }
            }

            if (s.EnableKeyboardLayout)
            {
                KeyboardButton.Visibility = Visibility.Visible;
                if (_keyboardLayoutService == null)
                {
                    _keyboardLayoutService = new KeyboardLayoutService(Dispatcher);
                    _keyboardLayoutService.LayoutChanged += OnKeyboardLayoutChanged;
                    OnKeyboardLayoutChanged(_keyboardLayoutService.CurrentShortCode);
                }
            }
            else
            {
                KeyboardButton.Visibility = Visibility.Collapsed;
                KeyboardPopup.IsOpen = false;
                if (_keyboardLayoutService != null)
                {
                    _keyboardLayoutService.LayoutChanged -= OnKeyboardLayoutChanged;
                    _keyboardLayoutService.Dispose();
                    _keyboardLayoutService = null;
                }
            }

            if (s.EnableRunningApps)
            {
                RunningAppsSeparator.Visibility = Visibility.Visible;
                RunningAppsPanel.Visibility = Visibility.Visible;
                if (_runningAppsTracker == null)
                {
                    _runningAppsTracker = _sharedWindowTracker ?? new WindowTrackerService(Dispatcher);
                }
                if (!_subscribedRunningApps)
                {
                    _runningAppsTracker.WindowsChanged += OnRunningWindowsChanged;
                    _subscribedRunningApps = true;
                    OnRunningWindowsChanged(_runningAppsTracker.CurrentGroups);
                }
            }
            else
            {
                RunningAppsSeparator.Visibility = Visibility.Collapsed;
                RunningAppsPanel.Visibility = Visibility.Collapsed;
                RunningAppsPanel.Children.Clear();
                if (_runningAppsTracker != null && _subscribedRunningApps)
                {
                    _runningAppsTracker.WindowsChanged -= OnRunningWindowsChanged;
                    _subscribedRunningApps = false;
                }
                if (_runningAppsTracker != null && _sharedWindowTracker == null)
                {
                    _runningAppsTracker.Dispose();
                    _runningAppsTracker = null;
                }
            }

            if (s.EnableClock)
            {
                ClockButton.Visibility = Visibility.Visible;
                if (_clockService == null)
                {
                    _clockService = new ClockService(Dispatcher);
                    _clockService.TimeUpdated += OnTimeUpdated;
                    OnTimeUpdated(_clockService.CurrentText);
                }
            }
            else
            {
                ClockButton.Visibility = Visibility.Collapsed;
                CalendarPopup.IsOpen = false;
                if (_clockService != null)
                {
                    _clockService.TimeUpdated -= OnTimeUpdated;
                    _clockService.Dispose();
                    _clockService = null;
                }
            }

            ApplyThawAndZenState();
        }

        // =====================================================================
        // QUẢN LÝ THU GỌN ICON & ZEN MODE (LẤY CẢM HỨNG TỪ THAW)
        // =====================================================================

        private void ApplyThawAndZenState()
        {
            if (_disposed) return;
            AppSettings s = _settingsService.Current;

            if (s.ZenMode)
            {
                RunningAppsSeparator.Visibility = Visibility.Collapsed;
                RunningAppsPanel.Visibility = Visibility.Collapsed;
                ThawToggleBtn.Visibility = Visibility.Collapsed;
                ThawSecondaryPanel.Visibility = Visibility.Collapsed;
                _thawAutoCollapseTimer?.Stop();
                return;
            }

            RunningAppsSeparator.Visibility = s.EnableRunningApps ? Visibility.Visible : Visibility.Collapsed;
            RunningAppsPanel.Visibility = s.EnableRunningApps ? Visibility.Visible : Visibility.Collapsed;

            if (!s.EnableThawCollapse)
            {
                ThawToggleBtn.Visibility = Visibility.Collapsed;
                ThawSecondaryPanel.Visibility = Visibility.Visible;
                ThawSecondaryPanel.Opacity = 1.0;
                _thawAutoCollapseTimer?.Stop();
                return;
            }

            ThawToggleBtn.Visibility = Visibility.Visible;
            ThawChevronText.Text = _isThawExpanded ? "›" : "‹";
            ThawSecondaryPanel.Visibility = _isThawExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (_isThawExpanded && !s.EcoMode)
            {
                ThawSecondaryPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1.0, TimeSpan.FromMilliseconds(160)));
            }
            else
            {
                ThawSecondaryPanel.Opacity = 1.0;
            }
        }

        private void SetThawExpanded(bool expanded)
        {
            if (_disposed || !_settingsService.Current.EnableThawCollapse || _settingsService.Current.ZenMode) return;
            _isThawExpanded = expanded;
            ApplyThawAndZenState();

            if (expanded)
            {
                if (_thawAutoCollapseTimer == null)
                {
                    _thawAutoCollapseTimer = new System.Windows.Threading.DispatcherTimer(
                        System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
                    {
                        Interval = TimeSpan.FromSeconds(7)
                    };
                    _thawAutoCollapseTimer.Tick += (_, _) =>
                    {
                        if (AnyPopupOpen() || ThawSecondaryPanel.IsMouseOver || ThawToggleBtn.IsMouseOver) return;
                        _thawAutoCollapseTimer.Stop();
                        if (_settingsService.Current.EnableThawCollapse && _isThawExpanded)
                        {
                            _isThawExpanded = false;
                            ApplyThawAndZenState();
                        }
                    };
                }
                _thawAutoCollapseTimer.Stop();
                _thawAutoCollapseTimer.Start();
            }
            else
            {
                _thawAutoCollapseTimer?.Stop();
            }
        }

        private bool AnyPopupOpen() =>
            ControlCenterPopup.IsOpen || MenuPopup.IsOpen || BgAppsPopup.IsOpen || SearchPopup.IsOpen ||
            TimerPopup.IsOpen || WifiPopup.IsOpen || BluetoothPopup.IsOpen || DisplayPopup.IsOpen ||
            VolumePopup.IsOpen || BatteryPopup.IsOpen || KeyboardPopup.IsOpen || CalendarPopup.IsOpen;

        private void ToggleZenMode()
        {
            bool nextZen = !_settingsService.Current.ZenMode;
            _settingsService.Update(s => s.ZenMode = nextZen);
            ApplyThawAndZenState();
            _notifier.Notify(nextZen ? "Đã bật Zen Mode" : "Đã tắt Zen Mode", NotificationKind.Info);
        }

        private void ThawToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            SetThawExpanded(!_isThawExpanded);
        }

        private void ThawToggleBtn_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            AppSettings s = _settingsService.Current;
            if (s.EnableThawCollapse && s.ThawRevealOnHoverOrScroll && !s.ZenMode && !_isThawExpanded)
            {
                SetThawExpanded(true);
            }
        }

        private void MainDockPanel_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            AppSettings s = _settingsService.Current;
            if (!s.EnableThawCollapse || !s.ThawRevealOnHoverOrScroll || s.ZenMode) return;
            if (VolumeButton.IsMouseOver) return;

            bool shouldExpand = e.Delta > 0;
            if (shouldExpand != _isThawExpanded)
            {
                SetThawExpanded(shouldExpand);
            }
        }

        private void OnWeatherUpdated(WeatherState state)
        {
            WeatherTextBlock.Text = state.DisplayText;
            WeatherButton.ToolTip = state.Tooltip;
            if (TryFindResource(state.IconKey) is Geometry geo)
            {
                WeatherIconPath.Data = geo;
            }
            if (state.IconKey == "IconSun")
            {
                WeatherIconPath.Fill = new WpfSolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
            }
            else
            {
                WeatherIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarTextBrush");
            }
        }

        private void OnTimerUpdated(TimerState state)
        {
            if (state.HasTimer)
            {
                TimerTextBlock.Text = state.DisplayText;
                TimerTextBlock.Visibility = Visibility.Visible;
                TimerIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "AccentBlueBrush");
            }
            else
            {
                TimerTextBlock.Visibility = Visibility.Collapsed;
                TimerIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarTextBrush");
            }

            if (TimerPopup.IsOpen)
            {
                TimerPopupDisplayText.Text = state.HasTimer ? state.DisplayText : "00:00";
                TimerPauseResumeBtn.Content = state.IsRunning ? "Tạm dừng" : "Tiếp tục";
                TimerPauseResumeBtn.IsEnabled = state.HasTimer;
            }
        }

        private void OnWifiChanged(WifiState state)
        {
            if (!state.HasWifiAdapter || !_settingsService.Current.EnableWifi)
            {
                WifiButton.Visibility = Visibility.Collapsed;
                if (ControlCenterPopup.IsOpen) SyncCcWifi(state);
                return;
            }

            WifiButton.Visibility = Visibility.Visible;
            WifiButton.ToolTip = state.IsConnected ? $"Wi-Fi: {state.Ssid} ({state.SignalQuality}%)" : "Wi-Fi: Chưa kết nối";
            if (state.IsConnected)
            {
                WifiIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarTextBrush");
            }
            else
            {
                WifiIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarMutedTextBrush");
            }

            if (WifiPopup.IsOpen)
            {
                WifiPopupSsidText.Text = state.Ssid;
                WifiPopupSignalText.Text = state.IsConnected ? $"Tín hiệu: {state.SignalQuality}%" : "Không có kết nối Wi-Fi";
            }

            if (ControlCenterPopup.IsOpen)
            {
                SyncCcWifi(state);
            }
        }

        private void OnBluetoothChanged(BluetoothState state)
        {
            if (!state.HasBluetooth || !_settingsService.Current.EnableBluetooth)
            {
                BluetoothButton.Visibility = Visibility.Collapsed;
                return;
            }

            BluetoothButton.Visibility = Visibility.Visible;
            BluetoothButton.ToolTip = $"Bluetooth: {state.StatusText}";
            if (state.IsEnabled)
            {
                BluetoothIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "AccentBlueBrush");
            }
            else
            {
                BluetoothIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarMutedTextBrush");
            }

            if (BluetoothPopup.IsOpen)
            {
                BluetoothPopupStatusText.Text = state.StatusText;
                BluetoothToggleBtn.Content = state.IsEnabled ? "Tắt Bluetooth" : "Bật Bluetooth";
            }

            if (ControlCenterPopup.IsOpen)
            {
                SyncCcBluetooth(state);
            }
        }

        private void OnAudioChanged(AudioState state)
        {
            if (!state.IsAvailable || !_settingsService.Current.EnableVolume)
            {
                VolumeButton.Visibility = Visibility.Collapsed;
                VolumePopup.IsOpen = false;
                if (ControlCenterPopup.IsOpen) SyncCcVolume(state);
                return;
            }

            VolumeButton.Visibility = Visibility.Visible;
            VolumeTextBlock.Text = state.IsMuted ? "Tắt" : $"{state.VolumePercent}%";

            string iconKey = state.IsMuted || state.VolumePercent == 0 ? "IconVolumeMute" : "IconVolume";
            if (TryFindResource(iconKey) is Geometry geo)
            {
                VolumeIconPath.Data = geo;
            }

            if (state.IsMuted)
            {
                VolumeIconPath.Fill = new WpfSolidColorBrush(WpfColor.FromRgb(0xF8, 0x71, 0x71));
            }
            else
            {
                VolumeIconPath.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "BarTextBrush");
            }

            if (VolumePopup.IsOpen)
            {
                SyncVolumePopup(state);
            }

            if (ControlCenterPopup.IsOpen)
            {
                SyncCcVolume(state);
            }
        }

        private void OnBatteryChanged(BatteryState state)
        {
            if (!state.HasBattery || !_settingsService.Current.EnableBattery)
            {
                BatteryButton.Visibility = Visibility.Collapsed;
                BatteryPopup.IsOpen = false;
                return;
            }

            BatteryButton.Visibility = Visibility.Visible;
            BatteryButton.ToolTip = state.Tooltip;
            BatteryTextBlock.Text = $"{state.Percent}%";

            if (state.IsCharging || state.Percent < 20)
            {
                var brush = new WpfSolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(state.ColorHex));
                brush.Freeze();
                BatteryTextBlock.Foreground = brush;
                BatteryOutline.BorderBrush = brush;
                BatteryFillBar.Background = brush;
                BatteryCap.Background = brush;
            }
            else
            {
                BatteryTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "BarTextBrush");
                BatteryOutline.SetResourceReference(Border.BorderBrushProperty, "BarTextBrush");
                BatteryFillBar.SetResourceReference(Border.BackgroundProperty, "BarTextBrush");
                BatteryCap.SetResourceReference(Border.BackgroundProperty, "BarTextBrush");
            }

            BatteryFillBar.Width = Math.Max(1.5, Math.Round(13.0 * state.Percent / 100.0));

            if (BatteryPopup.IsOpen)
            {
                UpdateBatteryPopupContent();
            }
        }

        private void OnKeyboardLayoutChanged(string shortCode) => KeyboardTextBlock.Text = shortCode;

        private void OnRunningWindowsChanged(IReadOnlyList<RunningAppGroup> groups)
        {
            if (_disposed || !_settingsService.Current.EnableRunningApps) return;

            RunningAppsPanel.Children.Clear();
            ClickEffectMode clickMode = _settingsService.Current.ClickEffect;

            foreach (RunningAppGroup grp in groups.Take(MaxTopBarRunningIcons))
            {
                IntPtr firstHwnd = grp.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                BitmapSource? iconSrc = ShellIconHelper.GetAppIcon(grp.AppUserModelId, grp.ExePath, _dpiScale, firstHwnd, desiredPixelSize: 24);

                var btn = new WpfButton
                {
                    Style = TryFindResource("TopBarMenuButtonStyle") as Style,
                    Padding = new Thickness(4, 2, 4, 2),
                    Margin = new Thickness(1, 2, 1, 2),
                    ToolTip = grp.DisplayName,
                    Tag = grp
                };
                if (grp.IsForeground)
                {
                    btn.SetResourceReference(BackgroundProperty, "HoverBgBrush");
                }
                ClickEffectBehavior.SetMode(btn, clickMode);

                if (iconSrc != null)
                {
                    var img = new WpfImage
                    {
                        Source = iconSrc,
                        Width = 17,
                        Height = 17,
                        Stretch = Stretch.Uniform
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    btn.Content = img;
                }
                else
                {
                    btn.Content = new TextBlock
                    {
                        Text = grp.DisplayName.Length > 2 ? grp.DisplayName[..2] : grp.DisplayName,
                        FontSize = 11
                    };
                }

                btn.Click += RunningAppButton_Click;
                btn.MouseRightButtonUp += RunningAppButton_RightClick;
                RunningAppsPanel.Children.Add(btn);
            }
        }

        private void RunningAppButton_Click(object sender, RoutedEventArgs e)
        {
            CloseAllPopups();
            if (sender is not WpfButton btn || btn.Tag is not RunningAppGroup grp || grp.Windows.Count == 0) return;

            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (grp.Windows.Count == 1)
            {
                IntPtr hwnd = grp.Windows[0].Hwnd;
                if (hwnd == fg && !NativeMethods.IsIconic(hwnd))
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE);
                }
                else
                {
                    FocusWindow(hwnd);
                }
                return;
            }

            _runningCycleIndex.TryGetValue(grp.GroupKey, out int idx);
            idx = (idx + 1) % grp.Windows.Count;
            _runningCycleIndex[grp.GroupKey] = idx;
            FocusWindow(grp.Windows[idx].Hwnd);
        }

        private void RunningAppButton_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not WpfButton btn || btn.Tag is not RunningAppGroup grp || grp.Windows.Count == 0) return;

            var menu = new WpfContextMenu
            {
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(28, 28, 32)),
                Foreground = WpfBrushes.White
            };

            foreach (TrackedWindowInfo win in grp.Windows)
            {
                var item = new WpfMenuItem { Header = win.Title.Length > 42 ? win.Title[..41] + "…" : win.Title };
                IntPtr h = win.Hwnd;
                item.Click += (_, _) => FocusWindow(h);
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
            if (grp.Windows.Count > 0)
            {
                IntPtr primaryHwnd = grp.Windows[0].Hwnd;
                var newWinItem = new WpfMenuItem { Header = $"Mở cửa sổ mới ({grp.DisplayName})" };
                string? grpExe = grp.ExePath;
                newWinItem.Click += (_, _) => SystemActionsHelper.OpenNewWindow(primaryHwnd, grpExe);
                menu.Items.Add(newWinItem);

                bool isPinned = SystemActionsHelper.IsWindowTopMost(primaryHwnd);
                var pinItem = new WpfMenuItem
                {
                    Header = isPinned ? $"Bỏ ghim {grp.DisplayName} khỏi trên cùng" : $"Ghim {grp.DisplayName} lên trên cùng"
                };
                pinItem.Click += (_, _) => ToggleWindowTopMost(primaryHwnd, grp.DisplayName);
                menu.Items.Add(pinItem);
            }

            var closeAll = new WpfMenuItem { Header = $"Đóng {grp.DisplayName}" };
            List<IntPtr> hwnds = grp.Windows.Select(w => w.Hwnd).ToList();
            closeAll.Click += (_, _) =>
            {
                foreach (IntPtr h in hwnds)
                {
                    NativeMethods.PostMessage(h, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
            };
            menu.Items.Add(closeAll);

            btn.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private static void FocusWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
            if (NativeMethods.IsIconic(hwnd))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            }
            NativeMethods.AllowSetForegroundWindow(-1);
            NativeMethods.SetForegroundWindow(hwnd);
        }

        private void OnTimeUpdated(string text) => ClockTextBlock.Text = text;

        private void CloseAllPopups()
        {
            ControlCenterPopup.IsOpen = false;
            MenuPopup.IsOpen = false;
            BgAppsPopup.IsOpen = false;
            SearchPopup.IsOpen = false;
            TimerPopup.IsOpen = false;
            WifiPopup.IsOpen = false;
            BluetoothPopup.IsOpen = false;
            DisplayPopup.IsOpen = false;
            VolumePopup.IsOpen = false;
            BatteryPopup.IsOpen = false;
            KeyboardPopup.IsOpen = false;
            CalendarPopup.IsOpen = false;
        }

        public void SetTemporaryHidden(bool hidden)
        {
            _isTemporarilyHidden = hidden;
            CloseAllPopups();

            if (hidden)
            {
                _appBarHelper.Unregister();
                Visibility = Visibility.Collapsed;
            }
            else if (!_isFullscreenHidden)
            {
                Visibility = Visibility.Visible;
                BarSlideTransform.Y = 0;
                _appBarHelper.Register(this, AppBarEdge.Top, GetConfiguredBarHeight(), autoPositionWindow: true);
                ScheduleEnsureIslandOnTop();
            }
        }

        public void SetFullscreenHidden(bool hidden)
        {
            if (_isTemporarilyHidden || _isFullscreenHidden == hidden) return;
            _isFullscreenHidden = hidden;

            CloseAllPopups();
            _runningAppsTracker?.SetPaused(hidden);

            int barHeight = GetConfiguredBarHeight();
            if (_settingsService.Current.EcoMode)
            {
                BarSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                BarSlideTransform.Y = 0;
                Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
                if (!hidden)
                {
                    _appBarHelper.UpdatePosition(barHeight);
                    ScheduleEnsureIslandOnTop();
                }
                return;
            }

            var ease = new QuadraticEase { EasingMode = hidden ? EasingMode.EaseIn : EasingMode.EaseOut };

            if (hidden)
            {
                var anim = new DoubleAnimation(0, -(barHeight + 2), TimeSpan.FromMilliseconds(250)) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    if (_isFullscreenHidden) Visibility = Visibility.Collapsed;
                };
                BarSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
            }
            else
            {
                Visibility = Visibility.Visible;
                _appBarHelper.UpdatePosition(barHeight);
                var anim = new DoubleAnimation(-(barHeight + 2), 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease };
                anim.Completed += (_, _) => ScheduleEnsureIslandOnTop();
                BarSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
                ScheduleEnsureIslandOnTop();
            }
        }

        public void HideForScreenCapture()
        {
            CloseAllPopups();
            if (Visibility == Visibility.Visible) Opacity = 0;
        }

        public void RestoreAfterScreenCapture()
        {
            if (!_isTemporarilyHidden && !_isFullscreenHidden) Opacity = 1;
        }

        public void BringToTopMost()
        {
            if (_disposed || _hwnd == IntPtr.Zero || _isTemporarilyHidden || _isFullscreenHidden) return;
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            EnsureIslandOnTop?.Invoke();
        }

        // =====================================================================
        // 4 MENU BÊN TRÁI
        // =====================================================================

        private void MenuWindowsBtn_Click(object sender, RoutedEventArgs e) => ToggleMenu(MenuWindowsBtn, BuildWindowsMenu());
        private void ActiveAppBtn_Click(object sender, RoutedEventArgs e) => ToggleMenu(ActiveAppBtn, BuildActiveAppMenu());
        private void MenuDocsBtn_Click(object sender, RoutedEventArgs e) => ToggleMenu(MenuDocsBtn, BuildDocsMenu());
        private void MenuUtilsBtn_Click(object sender, RoutedEventArgs e) => ToggleMenu(MenuUtilsBtn, BuildUtilsMenu());
        private void MenuWindowsMgrBtn_Click(object sender, RoutedEventArgs e) => ToggleMenu(MenuWindowsMgrBtn, BuildWindowMgrMenu());

        private void ToggleMenu(WpfButton anchor, List<BarMenuItemModel> items)
        {
            bool wasOpenOnSame = MenuPopup.IsOpen && ReferenceEquals(_activeMenuAnchor, anchor);
            CloseAllPopups();
            if (wasOpenOnSame) return;

            if (ReferenceEquals(_lastClosedPopup, MenuPopup)
                && ReferenceEquals(_lastClosedMenuAnchor, anchor)
                && (DateTime.UtcNow - _lastPopupClosedUtc).TotalMilliseconds < 280)
            {
                return;
            }

            _activeMenuAnchor = anchor;
            MenuItemsControl.ItemsSource = items;
            MenuPopup.PlacementTarget = anchor;
            OpenGlassPopup(MenuPopup, anchor);
        }

        private List<BarMenuItemModel> BuildWindowsMenu() => new List<BarMenuItemModel>
        {
            MakeItem("Cài đặt Facos…", "IconSettings", () => _openSettingsAction?.Invoke(), "#60A5FA"),
            MakeItem("Tùy chỉnh Dock (macOS)…", "IconDock", () => (_openDockSettingsAction ?? _openSettingsAction)?.Invoke(), "#A855F7"),
            MakeSeparator(),
            MakeItem("Tắt máy", "IconPower", () => SystemActionsHelper.ShutdownWithConfirm(), "#F87171"),
            MakeItem("Khởi động lại", "IconRestart", () => SystemActionsHelper.RestartWithConfirm(), "#FBBF24"),
            MakeItem("Đăng xuất (Sign Out)", "IconSignOut", () => SystemActionsHelper.SignOutWithConfirm(), "#FB923C"),
            MakeSeparator(),
            MakeItem("Ngủ (Sleep)", "IconSleep", () => SystemActionsHelper.Sleep()),
            MakeItem("Ngủ đông (Hibernate)", "IconSleep", () => SystemActionsHelper.Hibernate()),
            MakeItem("Khóa màn hình", "IconLock", () => SystemActionsHelper.LockScreen()),
            MakeSeparator(),
            MakeItem("Cài đặt Windows", "IconSettings", () => SystemActionsHelper.LaunchUriOrExe("ms-settings:")),
            MakeItem("Task Manager", "IconTaskMgr", () => SystemActionsHelper.LaunchUriOrExe("taskmgr.exe")),
            MakeItem("Thông tin hệ thống", "IconInfo", () => SystemActionsHelper.LaunchUriOrExe("ms-settings:about"))
        };

        private List<BarMenuItemModel> BuildActiveAppMenu()
        {
            bool hasValidWindow = _lastActiveUserHwnd != IntPtr.Zero && NativeMethods.IsWindow(_lastActiveUserHwnd);
            string appName = _lastActiveAppTitle;
            bool isExplorerOrFinder = appName.Equals("Finder", StringComparison.OrdinalIgnoreCase);

            if (!hasValidWindow || isExplorerOrFinder)
            {
                return new List<BarMenuItemModel>
                {
                    MakeItem("Mở cửa sổ Finder mới", "IconNewWindow", () => SystemActionsHelper.OpenNewWindow(IntPtr.Zero, "explorer.exe"), "#60A5FA"),
                    MakeItem("Mở File Explorer", "IconFolder", () => SystemActionsHelper.OpenThisPc()),
                    MakeItem("Hiện màn hình nền (Desktop)", "IconMinimizeAll", () => SystemActionsHelper.SetAllWindowsMinimized(true)),
                    MakeSeparator(),
                    MakeItem("Tìm kiếm nhanh…", "IconSearch", () => { CloseAllPopups(); OpenGlassPopup(SearchPopup, SearchButton); })
                };
            }

            bool isPinned = SystemActionsHelper.IsWindowTopMost(_lastActiveUserHwnd);
            IntPtr targetHwnd = _lastActiveUserHwnd;
            string? exePath = _lastActiveExePath;
            uint pid = _lastActiveProcessId;

            var items = new List<BarMenuItemModel>
            {
                MakeItem($"Mở cửa sổ {appName} mới", "IconNewWindow", () => SystemActionsHelper.OpenNewWindow(targetHwnd, exePath), "#60A5FA"),
                MakeItem(
                    isPinned ? $"Bỏ ghim {appName} khỏi trên cùng" : $"Ghim {appName} lên trên cùng (Không bị che)",
                    "IconPin",
                    () => ToggleWindowTopMost(targetHwnd, appName),
                    isPinned ? "#34D399" : "#60A5FA"),
                MakeSeparator(),
                MakeItem($"Ẩn {appName}", "IconMinimizeAll", () => NativeMethods.ShowWindow(targetHwnd, NativeMethods.SW_MINIMIZE)),
                MakeItem("Ẩn các ứng dụng khác", "IconRestoreAll", () => MinimizeOtherWindows(targetHwnd))
            };

            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                items.Add(MakeItem("Mở vị trí file", "IconFolder", () => SystemActionsHelper.LaunchUriOrExe("explorer.exe", $"/select,\"{exePath}\"")));
            }

            items.Add(MakeSeparator());
            items.Add(MakeItem($"Đóng cửa sổ {appName}", "IconPower", () => NativeMethods.PostMessage(targetHwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero), "#FBBF24"));
            items.Add(MakeItem($"Buộc thoát {appName}", "IconPower", () => ForceQuitProcess(pid, appName), "#F87171", isEnabled: pid != 0));
            return items;
        }

        private List<BarMenuItemModel> BuildDocsMenu() => new List<BarMenuItemModel>
        {
            MakeItem("Desktop", "IconFolder", () => SystemActionsHelper.OpenKnownFolder(Environment.SpecialFolder.DesktopDirectory)),
            MakeItem("Documents", "IconFolder", () => SystemActionsHelper.OpenKnownFolder(Environment.SpecialFolder.MyDocuments)),
            MakeItem("Downloads", "IconDownload", () => SystemActionsHelper.OpenDownloadsFolder()),
            MakeItem("Pictures", "IconImage", () => SystemActionsHelper.OpenKnownFolder(Environment.SpecialFolder.MyPictures)),
            MakeItem("Videos", "IconVideo", () => SystemActionsHelper.OpenKnownFolder(Environment.SpecialFolder.MyVideos)),
            MakeSeparator(),
            MakeItem("This PC", "IconPc", () => SystemActionsHelper.OpenThisPc())
        };

        private List<BarMenuItemModel> BuildUtilsMenu()
        {
            string selHotkey = _settingsService.Current.SelectionTranslateHotkey;
            string screenHotkey = _settingsService.Current.ScreenTranslateHotkey;
            bool translateEnabled = _settingsService.Current.EnableTranslate && _screenTranslateAsync != null;

            return new List<BarMenuItemModel>
            {
                MakeItem("Chụp vùng chọn", "IconScissors", () => SystemActionsHelper.LaunchUriOrExe("ms-screenclip:")),
                MakeItem("Dịch màn hình", "IconTranslate", () => { if (_screenTranslateAsync != null) _ = _screenTranslateAsync(); }, "#60A5FA", screenHotkey, translateEnabled),
                new BarMenuItemModel
                {
                    Title = $"Dịch chữ đang chọn: {selHotkey}",
                    IconGeometry = TryFindResource("IconTranslate") as Geometry,
                    IconBrush = new WpfSolidColorBrush(WpfColor.FromRgb(0x71, 0x71, 0x7A)),
                    IsEnabled = false
                },
                MakeSeparator(),
                MakeItem("Ghi chú nhanh", "IconNote", () => SystemActionsHelper.LaunchUriOrExe("notepad.exe")),
                MakeItem("Máy tính Windows", "IconCalc", () => SystemActionsHelper.LaunchUriOrExe("calc.exe")),
                MakeItem("Terminal", "IconTerminal", () => SystemActionsHelper.OpenTerminal()),
                MakeSeparator(),
                MakeItem("Cài đặt Facos…", "IconSettings", () => _openSettingsAction?.Invoke()),
                MakeItem("Dọn Thùng rác", "IconTrash", () => _ = SystemActionsHelper.EmptyRecycleBinAsync(_notifier), "#F87171")
            };
        }

        private List<BarMenuItemModel> BuildWindowMgrMenu()
        {
            PruneClosedPinnedWindows();
            var items = new List<BarMenuItemModel>();

            bool canPinActive = _lastActiveUserHwnd != IntPtr.Zero
                && NativeMethods.IsWindow(_lastActiveUserHwnd)
                && !_lastActiveAppTitle.Equals("Finder", StringComparison.OrdinalIgnoreCase);

            if (canPinActive)
            {
                bool isPinned = SystemActionsHelper.IsWindowTopMost(_lastActiveUserHwnd);
                IntPtr targetHwnd = _lastActiveUserHwnd;
                string appName = _lastActiveAppTitle;
                string? targetExe = _lastActiveExePath;
                items.Add(MakeItem($"Mở cửa sổ {appName} mới", "IconNewWindow", () => SystemActionsHelper.OpenNewWindow(targetHwnd, targetExe), "#60A5FA"));
                items.Add(MakeItem(
                    isPinned ? $"Bỏ ghim \"{appName}\" khỏi trên cùng" : $"Ghim \"{appName}\" lên trên cùng (Always on Top)",
                    "IconPin",
                    () => ToggleWindowTopMost(targetHwnd, appName),
                    isPinned ? "#34D399" : "#60A5FA"));
                items.Add(MakeSeparator());
            }
            else
            {
                items.Add(MakeItem("Mở cửa sổ File Explorer mới", "IconNewWindow", () => SystemActionsHelper.OpenNewWindow(IntPtr.Zero, "explorer.exe"), "#60A5FA"));
                items.Add(MakeSeparator());
            }

            items.Add(MakeItem("Thu nhỏ tất cả", "IconMinimizeAll", () => SystemActionsHelper.SetAllWindowsMinimized(true)));
            items.Add(MakeItem("Khôi phục tất cả", "IconRestoreAll", () => SystemActionsHelper.SetAllWindowsMinimized(false)));

            if (_pinnedTopMostHwnds.Count > 0)
            {
                items.Add(MakeItem($"Bỏ ghim tất cả ({_pinnedTopMostHwnds.Count} cửa sổ)", "IconPin", UnpinAllWindows, "#FBBF24"));
            }

            items.Add(MakeSeparator());
            items.Add(MakeItem("Chụp toàn màn hình & lưu ngay", "IconCamera", () => _ = CaptureFullScreenAndNotifyAsync()));
            return items;
        }

        private void OnForegroundWindowEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_disposed || hwnd == IntPtr.Zero || idObject != NativeMethods.OBJID_WINDOW) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
                {
                    RefreshActiveAppState(hwnd);
                    if (AnyPopupOpen()
                        && hwnd != _hwnd
                        && !WindowHelper.IsInternalWindow(hwnd)
                        && (DateTime.UtcNow - _lastPopupOpenedUtc).TotalMilliseconds > 280)
                    {
                        CloseAllPopups();
                    }
                }
                ScheduleEnsureIslandOnTop();
            });
        }

        private void RefreshActiveAppState(IntPtr fgHwnd)
        {
            if (_disposed || fgHwnd == IntPtr.Zero || !NativeMethods.IsWindow(fgHwnd)) return;
            if (fgHwnd == _hwnd || WindowHelper.IsInternalWindow(fgHwnd)) return;

            NativeMethods.GetWindowThreadProcessId(fgHwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return;

            string cls = NativeMethods.GetWindowClassName(fgHwnd);
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelOverflowForXamlIsland")
            {
                return;
            }

            if (cls is "Progman" or "WorkerW")
            {
                _lastActiveUserHwnd = IntPtr.Zero;
                _lastActiveAppTitle = "Finder";
                _lastActiveExePath = null;
                _lastActiveProcessId = 0;
                UpdateActiveAppButtonLabel();
                return;
            }

            string friendly = "Ứng dụng";
            string? exePath = null;

            RunningAppGroup? matchedGroup = _runningAppsTracker?.CurrentGroups
                .FirstOrDefault(g => g.Windows.Any(w => w.Hwnd == fgHwnd));

            if (matchedGroup != null)
            {
                friendly = matchedGroup.DisplayName;
                exePath = matchedGroup.ExePath;
            }
            else if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    string rawName = proc.ProcessName;
                    friendly = FormatFriendlyProcessName(rawName);
                    try { exePath = proc.MainModule?.FileName; } catch { }
                }
                catch { }
            }

            if (friendly.Length > 20) friendly = friendly[..19] + "…";
            _lastActiveUserHwnd = fgHwnd;
            _lastActiveAppTitle = friendly;
            _lastActiveExePath = exePath;
            _lastActiveProcessId = pid;
            UpdateActiveAppButtonLabel();
        }

        private static string FormatFriendlyProcessName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "Finder";
            return rawName.ToLowerInvariant() switch
            {
                "explorer" => "Finder",
                "msedge" => "Edge",
                "chrome" => "Chrome",
                "firefox" => "Firefox",
                "code" => "VS Code",
                "windowsterminal" or "wt" => "Terminal",
                "applicationframehost" => "Ứng dụng Windows",
                _ => char.ToUpperInvariant(rawName[0]) + rawName[1..]
            };
        }

        private void UpdateActiveAppButtonLabel()
        {
            if (_disposed) return;
            bool isPinned = _lastActiveUserHwnd != IntPtr.Zero
                && !_lastActiveAppTitle.Equals("Finder", StringComparison.OrdinalIgnoreCase)
                && SystemActionsHelper.IsWindowTopMost(_lastActiveUserHwnd);

            ActiveAppBtn.Content = isPinned ? $"📌 {_lastActiveAppTitle}" : _lastActiveAppTitle;
        }

        private void ToggleWindowTopMost(IntPtr hwnd, string appName)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
            bool currentlyPinned = SystemActionsHelper.IsWindowTopMost(hwnd);
            bool nextPinned = !currentlyPinned;

            if (SystemActionsHelper.SetWindowTopMost(hwnd, nextPinned))
            {
                if (nextPinned) _pinnedTopMostHwnds.Add(hwnd);
                else _pinnedTopMostHwnds.Remove(hwnd);

                UpdateActiveAppButtonLabel();
                BringToTopMost();
                _notifier.Notify(
                    nextPinned ? $"Đã ghim {appName} lên trên cùng" : $"Đã bỏ ghim {appName}",
                    NotificationKind.Info);
            }
        }

        private void PruneClosedPinnedWindows()
        {
            _pinnedTopMostHwnds.RemoveWhere(h => h == IntPtr.Zero || !NativeMethods.IsWindow(h) || !SystemActionsHelper.IsWindowTopMost(h));
        }

        private void UnpinAllWindows()
        {
            foreach (IntPtr hwnd in _pinnedTopMostHwnds.ToList())
            {
                SystemActionsHelper.SetWindowTopMost(hwnd, false);
            }
            _pinnedTopMostHwnds.Clear();
            UpdateActiveAppButtonLabel();
            _notifier.Notify("Đã bỏ ghim tất cả cửa sổ", NotificationKind.Info);
        }

        private void MinimizeOtherWindows(IntPtr keepHwnd)
        {
            if (_runningAppsTracker == null) return;
            foreach (RunningAppGroup grp in _runningAppsTracker.CurrentGroups)
            {
                foreach (TrackedWindowInfo win in grp.Windows)
                {
                    if (win.Hwnd != IntPtr.Zero && win.Hwnd != keepHwnd && !NativeMethods.IsIconic(win.Hwnd))
                    {
                        NativeMethods.ShowWindow(win.Hwnd, NativeMethods.SW_MINIMIZE);
                    }
                }
            }
        }

        private void ForceQuitProcess(uint pid, string appName)
        {
            if (pid == 0 || pid == (uint)Environment.ProcessId) return;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return;
                proc.Kill(entireProcessTree: true);
                _notifier.Notify($"Đã thoát {appName}", NotificationKind.Info);
            }
            catch (Exception ex)
            {
                Logger.Error($"Không thể buộc thoát {appName}.", ex);
                _notifier.Notify($"Không thể thoát {appName}", NotificationKind.Error);
            }
        }

        private async Task CaptureFullScreenAndNotifyAsync()
        {
            try
            {
                await ScreenCaptureHelper.CaptureVirtualScreenAndSaveAsync(
                    _hideAllOverlaysAction ?? HideForScreenCapture,
                    _showAllOverlaysAction ?? RestoreAfterScreenCapture);
                _notifier.Notify("Đã lưu ảnh chụp màn hình", NotificationKind.Success);
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi chụp toàn màn hình.", ex);
                _notifier.Notify("Không chụp được màn hình", NotificationKind.Error);
            }
        }

        private BarMenuItemModel MakeItem(
            string title,
            string iconKey,
            Action action,
            string colorHex = "",
            string shortcut = "",
            bool isEnabled = true)
        {
            WpfBrush brush = string.IsNullOrWhiteSpace(colorHex)
                ? (TryFindResource("PanelTextBrush") as WpfBrush ?? WpfBrushes.White)
                : new WpfSolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(colorHex));

            return new BarMenuItemModel
            {
                Title = title,
                ShortcutText = shortcut,
                IconGeometry = TryFindResource(iconKey) as Geometry,
                IconBrush = brush,
                IsEnabled = isEnabled,
                Action = action
            };
        }

        private static BarMenuItemModel MakeSeparator() => new BarMenuItemModel { IsSeparator = true };

        private void DropdownItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfButton btn && btn.Tag is BarMenuItemModel item && item.IsEnabled)
            {
                MenuPopup.IsOpen = false;
                item.Action?.Invoke();
            }
        }

        // =====================================================================
        // ỨNG DỤNG CHẠY NGẦM (^ KIỂU KHAY ICON) & TÌM KIẾM NHANH
        // =====================================================================

        private void BgAppsButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = BgAppsPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(BgAppsPopup, wasOpen)) return;

            RefreshBackgroundAppsGrid();
            OpenGlassPopup(BgAppsPopup, BgAppsButton);
        }

        private void RefreshBackgroundAppsGrid()
        {
            List<BackgroundAppItem> list = BackgroundAppsService.ScanBackgroundApps(_runningAppsTracker?.CurrentGroups, _dpiScale);
            BgAppsItemsControl.ItemsSource = list;
            BgAppsCountText.Text = $"{list.Count} app";
            BgAppsEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BgAppsPopup_Closed(object? sender, EventArgs e)
        {
            Popup_Closed(sender, e);
            BgAppsItemsControl.ItemsSource = null;
            WindowHelper.TrimProcessMemory(compactLoh: false);
        }

        private void BgAppTile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfButton btn && btn.Tag is BackgroundAppItem item)
            {
                BgAppsPopup.IsOpen = false;
                BackgroundAppsService.LaunchOrActivateApp(item);
            }
        }

        private void BgAppTile_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not WpfButton btn || btn.Tag is not BackgroundAppItem item) return;

            var menu = new WpfContextMenu
            {
                Background = new WpfSolidColorBrush(WpfColor.FromRgb(28, 28, 32)),
                Foreground = WpfBrushes.White
            };

            var openItem = new WpfMenuItem { Header = $"Mở {item.DisplayName}" };
            openItem.Click += (_, _) =>
            {
                BgAppsPopup.IsOpen = false;
                BackgroundAppsService.LaunchOrActivateApp(item);
            };

            var killItem = new WpfMenuItem { Header = $"Tắt {item.ProcessName} ({item.MemoryMb:0.#} MB)" };
            killItem.Click += (_, _) =>
            {
                BackgroundAppsService.TerminateApp(item.ProcessName);
                RefreshBackgroundAppsGrid();
            };

            menu.Items.Add(openItem);
            menu.Items.Add(killItem);
            btn.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void OpenSystemTrayOverflow_Click(object sender, RoutedEventArgs e)
        {
            BgAppsPopup.IsOpen = false;
            InputHelper.PressWinPlusBEnter();
        }

        private void OpenStartupApps_Click(object sender, RoutedEventArgs e)
        {
            BgAppsPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:startupapps");
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = SearchPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(SearchPopup, wasOpen)) return;

            _quickSearchService ??= new QuickSearchService();
            SearchQueryBox.Text = string.Empty;
            SearchResultsControl.ItemsSource = _quickSearchService.Search(
                string.Empty,
                _runningAppsTracker?.CurrentGroups,
                BuildQuickSearchCommands());
            OpenGlassPopup(SearchPopup, SearchButton);
        }

        private void SearchPopup_Opened(object? sender, EventArgs e)
        {
            Popup_Opened(sender, e);
            if (SearchPopup.Child != null && PresentationSource.FromVisual(SearchPopup.Child) is HwndSource src)
            {
                NativeMethods.AllowSetForegroundWindow(-1);
                NativeMethods.SetForegroundWindow(src.Handle);
            }
            SearchQueryBox.Focus();
            Keyboard.Focus(SearchQueryBox);
        }

        private void SearchPopup_Closed(object? sender, EventArgs e)
        {
            Popup_Closed(sender, e);
            SearchResultsControl.ItemsSource = null;
            WindowHelper.TrimProcessMemory(compactLoh: false);
        }

        private void SearchQueryBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_quickSearchService == null || !SearchPopup.IsOpen) return;
            SearchResultsControl.ItemsSource = _quickSearchService.Search(
                SearchQueryBox.Text,
                _runningAppsTracker?.CurrentGroups,
                BuildQuickSearchCommands());
        }

        /// <summary>
        /// Danh sách lệnh thanh TopBar phục vụ tìm kiếm nhanh kiểu Thaw (mở được cả icon đang ẩn/thu gọn).
        /// </summary>
        private List<SearchResultItem> BuildQuickSearchCommands() => new List<SearchResultItem>
        {
            new SearchResultItem
            {
                Title = "Control Center",
                Subtitle = "Lệnh TopBar — Mở bảng điều khiển nhanh",
                Action = () => ControlCenterButton_Click(ControlCenterButton, new RoutedEventArgs())
            },
            new SearchResultItem
            {
                Title = _settingsService.Current.ZenMode ? "Tắt Zen Mode" : "Bật Zen Mode",
                Subtitle = "Lệnh Thaw — Tập trung tối đa",
                Action = ToggleZenMode
            },
            new SearchResultItem
            {
                Title = _isThawExpanded ? "Thu gọn icon phụ thanh Bar" : "Hiện các icon ẩn thanh Bar",
                Subtitle = "Lệnh Thaw — Ẩn/hiện tiện ích phụ",
                Action = () => SetThawExpanded(!_isThawExpanded)
            },
            new SearchResultItem
            {
                Title = "Bật / Tắt Ánh sáng đêm (Night Light)",
                Subtitle = "Lệnh TopBar — Hiển thị",
                Action = () => DisplayControlService.ToggleNightLight()
            },
            new SearchResultItem
            {
                Title = "Đổi nền Tối / Sáng Windows",
                Subtitle = "Lệnh TopBar — Giao diện",
                Action = () => SystemActionsHelper.ToggleWindowsDarkMode()
            },
            new SearchResultItem
            {
                Title = "Bật / Tắt Bluetooth",
                Subtitle = "Lệnh TopBar — Kết nối",
                Action = () =>
                {
                    EnsureControlCenterServices();
                    if (_bluetoothService != null) _ = _bluetoothService.SetEnabledAsync(!_bluetoothService.CurrentState.IsEnabled);
                }
            },
            new SearchResultItem
            {
                Title = "Chọn mạng Wi-Fi",
                Subtitle = "Lệnh TopBar — Mạng",
                Action = () => SystemActionsHelper.LaunchUriOrExe("ms-availablenetworks:")
            },
            new SearchResultItem
            {
                Title = "Hẹn giờ nhanh / Pomodoro",
                Subtitle = "Lệnh TopBar — Tiện ích",
                Action = () => TimerButton_Click(TimerButton, new RoutedEventArgs())
            },
            new SearchResultItem
            {
                Title = "Ghim / Bỏ ghim cửa sổ hiện tại lên trên cùng",
                Subtitle = "Lệnh TopBar — Cửa sổ",
                Action = () =>
                {
                    if (_lastActiveUserHwnd != IntPtr.Zero) ToggleWindowTopMost(_lastActiveUserHwnd, _lastActiveAppTitle);
                }
            },
            new SearchResultItem
            {
                Title = "Chụp vùng chọn màn hình",
                Subtitle = "Lệnh TopBar — Tiện ích",
                Action = () => SystemActionsHelper.LaunchUriOrExe("ms-screenclip:")
            },
            new SearchResultItem
            {
                Title = "Dọn Thùng rác",
                Subtitle = "Lệnh Facos — Hệ thống",
                Action = () => _ = SystemActionsHelper.EmptyRecycleBinAsync(_notifier)
            },
            new SearchResultItem
            {
                Title = "Cài đặt Facos",
                Subtitle = "Lệnh Facos — Tùy chỉnh giao diện, Dock & module",
                Action = () => _openSettingsAction?.Invoke()
            },
            new SearchResultItem
            {
                Title = "Khóa màn hình (Lock)",
                Subtitle = "Lệnh Hệ thống",
                Action = () => SystemActionsHelper.LockScreen()
            }
        };

        private void SearchQueryBox_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SearchPopup.IsOpen = false;
                return;
            }

            if (e.Key == Key.Enter && SearchResultsControl.ItemsSource is IEnumerable<SearchResultItem> items)
            {
                SearchResultItem? first = items.FirstOrDefault();
                if (first != null)
                {
                    SearchPopup.IsOpen = false;
                    first.Action?.Invoke();
                }
            }
        }

        private void SearchResultItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfButton btn && btn.Tag is SearchResultItem item)
            {
                SearchPopup.IsOpen = false;
                item.Action?.Invoke();
            }
        }

        // =====================================================================
        // BÊN PHẢI: THỜI TIẾT / HẸN GIỜ / WI-FI / BLUETOOTH / ĐỘ SÁNG / ÂM THANH / PIN / BÀN PHÍM / THÔNG BÁO / LỊCH
        // =====================================================================

        private void WeatherButton_Click(object sender, RoutedEventArgs e)
        {
            CloseAllPopups();
            if (_weatherService != null) _ = _weatherService.RefreshAsync();
        }

        private void WeatherButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_weatherService == null) return;
            var dlg = new CityInputWindow(_settingsService.Current.WeatherCity);
            if (dlg.ShowDialog() == true && dlg.SelectedCity != null)
            {
                _ = _weatherService.SetCityAsync(dlg.SelectedCity);
            }
        }

        private void TimerButton_Click(object sender, RoutedEventArgs e)
        {
            if (_timerService == null) return;
            bool wasOpen = TimerPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(TimerPopup, wasOpen)) return;

            TimerState st = _timerService.CurrentState;
            TimerPopupDisplayText.Text = st.HasTimer ? st.DisplayText : "00:00";
            TimerPauseResumeBtn.Content = st.IsRunning ? "Tạm dừng" : "Tiếp tục";
            TimerPauseResumeBtn.IsEnabled = st.HasTimer;
            OpenGlassPopup(TimerPopup, TimerButton);
        }

        private void PresetTimer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfButton btn && int.TryParse(btn.Tag?.ToString(), out int mins) && mins > 0)
            {
                _timerService?.Start(TimeSpan.FromMinutes(mins), $"{mins} phút");
                TimerPopup.IsOpen = false;
            }
        }

        private void StartCustomTimer_Click(object sender, RoutedEventArgs e)
        {
            if (double.TryParse(TimerMinutesBox.Text.Trim(), out double mins) && mins > 0 && mins <= 360)
            {
                _timerService?.Start(TimeSpan.FromMinutes(mins), $"{mins:0.#} phút");
                TimerPopup.IsOpen = false;
            }
        }

        private void TimerPauseResume_Click(object sender, RoutedEventArgs e) => _timerService?.TogglePause();
        private void TimerReset_Click(object sender, RoutedEventArgs e) => _timerService?.Reset();

        private void WifiButton_Click(object sender, RoutedEventArgs e)
        {
            if (_wifiService == null) return;
            bool wasOpen = WifiPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(WifiPopup, wasOpen)) return;

            _wifiService.RefreshNow();
            WifiState st = _wifiService.CurrentState;
            WifiPopupSsidText.Text = st.Ssid;
            WifiPopupSignalText.Text = st.IsConnected ? $"Tín hiệu: {st.SignalQuality}%" : "Không có kết nối Wi-Fi";
            OpenGlassPopup(WifiPopup, WifiButton);
        }

        private void OpenWifiFlyout_Click(object sender, RoutedEventArgs e)
        {
            WifiPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-availablenetworks:");
        }

        private void OpenWifiSettings_Click(object sender, RoutedEventArgs e)
        {
            WifiPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:network-wifi");
        }

        private void BluetoothButton_Click(object sender, RoutedEventArgs e)
        {
            if (_bluetoothService == null) return;
            bool wasOpen = BluetoothPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(BluetoothPopup, wasOpen)) return;

            BluetoothState st = _bluetoothService.CurrentState;
            BluetoothPopupStatusText.Text = st.StatusText;
            BluetoothToggleBtn.Content = st.IsEnabled ? "Tắt Bluetooth" : "Bật Bluetooth";
            BluetoothToggleBtn.IsEnabled = st.HasBluetooth;
            OpenGlassPopup(BluetoothPopup, BluetoothButton);
        }

        private async void BluetoothToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_bluetoothService == null) return;
            bool next = !_bluetoothService.CurrentState.IsEnabled;
            await _bluetoothService.SetEnabledAsync(next);
            BluetoothPopupStatusText.Text = _bluetoothService.CurrentState.StatusText;
            BluetoothToggleBtn.Content = _bluetoothService.CurrentState.IsEnabled ? "Tắt Bluetooth" : "Bật Bluetooth";
        }

        private void BluetoothSettings_Click(object sender, RoutedEventArgs e)
        {
            BluetoothPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:bluetooth");
        }

        private void DisplayButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = DisplayPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(DisplayPopup, wasOpen)) return;

            _isUpdatingBrightnessSlider = true;
            try
            {
                int b = DisplayControlService.GetBrightnessPercent();
                BrightnessSlider.Value = b;
                BrightnessPercentText.Text = $"{b}%";
            }
            finally
            {
                _isUpdatingBrightnessSlider = false;
            }

            bool nl = DisplayControlService.IsNightLightEnabled();
            NightLightToggleBtn.Content = nl ? "Tắt Ánh sáng đêm (Night Light)" : "Bật Ánh sáng đêm (Night Light)";
            OpenGlassPopup(DisplayPopup, DisplayButton);
        }

        private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingBrightnessSlider) return;
            int val = (int)Math.Round(e.NewValue);
            BrightnessPercentText.Text = $"{val}%";
            DisplayControlService.SetBrightnessPercent(val);
        }

        private void NightLightToggle_Click(object sender, RoutedEventArgs e)
        {
            bool nowOn = DisplayControlService.ToggleNightLight();
            NightLightToggleBtn.Content = nowOn ? "Tắt Ánh sáng đêm (Night Light)" : "Bật Ánh sáng đêm (Night Light)";
        }

        private void NightLightSettings_Click(object sender, RoutedEventArgs e)
        {
            DisplayPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:nightlight");
        }

        private void VolumeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_audioService == null) return;
            bool wasOpen = VolumePopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(VolumePopup, wasOpen)) return;

            SyncVolumePopup(_audioService.CurrentState);
            OpenGlassPopup(VolumePopup, VolumeButton);
        }

        private void VolumeButton_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_audioService == null) return;
            int step = e.Delta > 0 ? 4 : -4;
            _audioService.SetVolumePercent(_audioService.CurrentState.VolumePercent + step);
        }

        private void SyncVolumePopup(AudioState state)
        {
            _isUpdatingVolumeSlider = true;
            try
            {
                VolumeSlider.Value = state.VolumePercent;
                VolumePopupPercentText.Text = state.IsMuted ? "Đã tắt tiếng" : $"{state.VolumePercent}%";
                VolumeMuteToggleBtn.Content = state.IsMuted ? "Bật lại tiếng" : "Tắt tiếng";
            }
            finally
            {
                _isUpdatingVolumeSlider = false;
            }
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingVolumeSlider || _audioService == null) return;
            _audioService.SetVolumePercent((int)Math.Round(e.NewValue));
        }

        private void VolumeMuteToggleBtn_Click(object sender, RoutedEventArgs e) => _audioService?.ToggleMute();

        private void SoundSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            VolumePopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:sound");
        }

        private void BatteryButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = BatteryPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(BatteryPopup, wasOpen)) return;

            UpdateBatteryPopupContent();
            OpenGlassPopup(BatteryPopup, BatteryButton);
        }

        private void UpdateBatteryPopupContent()
        {
            if (_batteryService == null) return;
            BatteryState state = _batteryService.CurrentState;

            BatteryPopupStatusText.Text = $"{state.StatusText} ({state.Percent}%)";
            BatteryPopupTimeText.Text = state.TimeRemainingText;
            BatteryPopupCapacityText.Text =
                state.RemainingCapacityMWh is { } remain && state.FullChargeCapacityMWh is { } full
                    ? $"Dung lượng: {remain:N0} / {full:N0} mWh" +
                      (state.DesignCapacityMWh is { } design ? $" (thiết kế {design:N0} mWh)" : string.Empty)
                    : "Không đọc được dung lượng pin chi tiết.";
            BatteryPopupPowerModeText.Text = state.PowerModeName;
        }

        private void BatterySaverButton_Click(object sender, RoutedEventArgs e)
        {
            BatteryPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:batterysaver");
        }

        private void PowerOptionsButton_Click(object sender, RoutedEventArgs e)
        {
            BatteryPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("powercfg.cpl");
        }

        private void LockScreenButton_Click(object sender, RoutedEventArgs e)
        {
            BatteryPopup.IsOpen = false;
            SystemActionsHelper.LockScreen();
        }

        private void SleepButton_Click(object sender, RoutedEventArgs e)
        {
            BatteryPopup.IsOpen = false;
            SystemActionsHelper.Sleep();
        }

        private void KeyboardButton_Click(object sender, RoutedEventArgs e)
        {
            if (_keyboardLayoutService == null) return;
            bool wasOpen = KeyboardPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(KeyboardPopup, wasOpen)) return;

            KeyboardLayoutsListPanel.Children.Clear();
            foreach (KeyboardLayoutItem layout in _keyboardLayoutService.GetInstalledLayouts())
            {
                var btn = new WpfButton
                {
                    Style = TryFindResource("DropdownItemButtonStyle") as Style,
                    Content = layout.IsActive ? $"✓  {layout.DisplayName}" : $"    {layout.DisplayName}",
                    FontWeight = layout.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                    Tag = layout.Hkl
                };
                btn.Click += (s, _) =>
                {
                    if (s is WpfButton b && b.Tag is IntPtr hkl)
                    {
                        KeyboardPopup.IsOpen = false;
                        _keyboardLayoutService?.SwitchToLayout(hkl);
                    }
                };
                KeyboardLayoutsListPanel.Children.Add(btn);
            }

            OpenGlassPopup(KeyboardPopup, KeyboardButton);
        }

        private void KeyboardButton_RightClick(object sender, MouseButtonEventArgs e)
        {
            KeyboardPopup.IsOpen = false;
            _keyboardLayoutService?.CycleLayout();
        }

        private void LanguageSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            KeyboardPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:regionlanguage");
        }

        private void NotificationButton_Click(object sender, RoutedEventArgs e)
        {
            CloseAllPopups();
            InputHelper.PressWinPlusN();
        }

        // =====================================================================
        // LỊCH THÁNG TÙY CHỈNH KIỂU MACOS
        // =====================================================================

        private void ClockButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = CalendarPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(CalendarPopup, wasOpen)) return;

            DateTime now = DateTime.Now;
            CalendarTodayLabel.Text = $"Hôm nay: {ClockService.FormatVietnameseDateTime(now)}";
            _calendarDisplayMonth = new DateTime(now.Year, now.Month, 1);
            RenderCalendarGrid();
            OpenGlassPopup(CalendarPopup, ClockButton);
        }

        private void CalendarPrevMonth_Click(object sender, RoutedEventArgs e)
        {
            _calendarDisplayMonth = _calendarDisplayMonth.AddMonths(-1);
            RenderCalendarGrid();
        }

        private void CalendarToday_Click(object sender, RoutedEventArgs e)
        {
            DateTime now = DateTime.Now;
            _calendarDisplayMonth = new DateTime(now.Year, now.Month, 1);
            RenderCalendarGrid();
        }

        private void CalendarNextMonth_Click(object sender, RoutedEventArgs e)
        {
            _calendarDisplayMonth = _calendarDisplayMonth.AddMonths(1);
            RenderCalendarGrid();
        }

        private void RenderCalendarGrid()
        {
            CalendarMonthYearText.Text = $"Tháng {_calendarDisplayMonth.Month}, {_calendarDisplayMonth.Year}";
            CalendarDaysGrid.Children.Clear();

            // Tuần bắt đầu từ Thứ 2 (Monday = 0 .. Sunday = 6)
            int firstDayOffset = ((int)_calendarDisplayMonth.DayOfWeek + 6) % 7;
            DateTime startDate = _calendarDisplayMonth.AddDays(-firstDayOffset);
            DateTime today = DateTime.Today;

            for (int i = 0; i < 42; i++)
            {
                DateTime day = startDate.AddDays(i);
                bool isCurrentMonth = day.Month == _calendarDisplayMonth.Month;
                bool isToday = day.Date == today;

                var cell = new Border
                {
                    Width = 30,
                    Height = 28,
                    Margin = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Background = isToday
                        ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                        : WpfBrushes.Transparent
                };

                var tb = new TextBlock
                {
                    Text = day.Day.ToString(),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                    FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                    Opacity = isCurrentMonth || isToday ? 1.0 : 0.35
                };

                if (isToday)
                {
                    tb.Foreground = WpfBrushes.White;
                }
                else if (day.DayOfWeek == DayOfWeek.Sunday && isCurrentMonth)
                {
                    tb.Foreground = new WpfSolidColorBrush(WpfColor.FromRgb(0xF8, 0x71, 0x71));
                }
                else
                {
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "PanelTextBrush");
                }

                cell.Child = tb;
                CalendarDaysGrid.Children.Add(cell);
            }
        }

        private void Popup_Opened(object? sender, EventArgs e)
        {
            if (sender is Popup popup)
            {
                _currentOpenPopup = popup;
                _lastPopupOpenedUtc = DateTime.UtcNow;
                WindowHelper.ApplyPopupGlass(popup, _settingsService.Current.GlassEffect, _currentPopupTint);
                InstallPopupOutsideClickHook();
            }
        }

        // =====================================================================
        // CONTROL CENTER (MACOS LIQUID GLASS)
        // =====================================================================

        private void ControlCenterButton_Click(object sender, RoutedEventArgs e)
        {
            bool wasOpen = ControlCenterPopup.IsOpen;
            CloseAllPopups();
            if (ShouldSkipReopen(ControlCenterPopup, wasOpen)) return;

            EnsureControlCenterServices();
            RefreshControlCenterState();
            OpenGlassPopup(ControlCenterPopup, ControlCenterButton);
        }

        private void ControlCenterPopup_Opened(object? sender, EventArgs e)
        {
            Popup_Opened(sender, e);
            RefreshControlCenterState();
        }

        private void EnsureControlCenterServices()
        {
            if (_wifiService == null)
            {
                _wifiService = new WifiService(Dispatcher);
                _wifiService.WifiChanged += OnWifiChanged;
            }
            if (_bluetoothService == null)
            {
                _bluetoothService = new BluetoothService(Dispatcher);
                _bluetoothService.BluetoothChanged += OnBluetoothChanged;
            }
            if (_audioService == null)
            {
                _audioService = new AudioService(Dispatcher);
                _audioService.AudioChanged += OnAudioChanged;
            }
        }

        private void RefreshControlCenterState()
        {
            if (_wifiService != null) SyncCcWifi(_wifiService.CurrentState);
            if (_bluetoothService != null) SyncCcBluetooth(_bluetoothService.CurrentState);
            if (_audioService != null) SyncCcVolume(_audioService.CurrentState);

            bool nl = DisplayControlService.IsNightLightEnabled();
            CcNightSubText.Text = nl ? "Đang bật" : "Đang tắt";
            CcNightCircle.Background = nl
                ? new WpfSolidColorBrush(WpfColor.FromRgb(0xF5, 0x9E, 0x0B))
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));

            bool isDark = SystemActionsHelper.IsWindowsDarkMode();
            CcDarkModeText.Text = isDark ? "Nền tối" : "Nền sáng";
            CcDarkCircle.Background = isDark
                ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));

            bool isPinned = _lastActiveUserHwnd != IntPtr.Zero
                && NativeMethods.IsWindow(_lastActiveUserHwnd)
                && SystemActionsHelper.IsWindowTopMost(_lastActiveUserHwnd);
            CcPinText.Text = isPinned ? "Đang ghim" : "Ghim app";
            CcPinCircle.Background = isPinned
                ? new WpfSolidColorBrush(WpfColor.FromRgb(0x10, 0xB9, 0x81))
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));

            bool zen = _settingsService.Current.ZenMode;
            CcZenBtn.Content = zen ? "Zen: Bật" : "Zen";
            CcZenBtn.Background = zen
                ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                : (TryFindResource("ControlBgBrush") as WpfBrush ?? WpfBrushes.Transparent);

            _isUpdatingCcSliders = true;
            try
            {
                int bright = DisplayControlService.GetBrightnessPercent();
                CcBrightnessSlider.Value = bright;
                CcBrightnessPercentText.Text = $"{bright}%";
            }
            finally
            {
                _isUpdatingCcSliders = false;
            }

            if (_getMediaState != null)
            {
                UpdateControlCenterMedia(_getMediaState());
            }
        }

        private void SyncCcWifi(WifiState state)
        {
            CcWifiSubText.Text = state.IsConnected ? state.Ssid : "Chưa kết nối";
            CcWifiCircle.Background = state.IsConnected
                ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));
        }

        private void SyncCcBluetooth(BluetoothState state)
        {
            CcBtSubText.Text = state.StatusText;
            CcBtCircle.Background = state.IsEnabled
                ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));
        }

        private void SyncCcVolume(AudioState state)
        {
            _isUpdatingCcSliders = true;
            try
            {
                CcVolumeSlider.Value = state.VolumePercent;
                CcVolumePercentText.Text = state.IsMuted ? "Đã tắt" : $"{state.VolumePercent}%";
                string iconKey = state.IsMuted || state.VolumePercent == 0 ? "IconVolumeMute" : "IconVolume";
                if (TryFindResource(iconKey) is Geometry geo) CcVolumeIcon.Data = geo;
            }
            finally
            {
                _isUpdatingCcSliders = false;
            }
        }

        private void UpdateControlCenterMedia(MediaState state)
        {
            if (state.HasSession)
            {
                CcMediaTitleText.Text = string.IsNullOrWhiteSpace(state.Title) ? "Đang phát nhạc" : state.Title;
                CcMediaArtistText.Text = string.IsNullOrWhiteSpace(state.Artist) ? "Media" : state.Artist;
                CcMediaCoverImage.Source = state.Thumbnail;
                string iconKey = state.IsPlaying ? "IconPause" : "IconPlay";
                if (TryFindResource(iconKey) is Geometry geo) CcMediaPlayPauseIcon.Data = geo;
            }
            else
            {
                CcMediaTitleText.Text = "Chưa phát nhạc";
                CcMediaArtistText.Text = "Không có phiên media";
                CcMediaCoverImage.Source = null;
                if (TryFindResource("IconPlay") is Geometry geo) CcMediaPlayPauseIcon.Data = geo;
            }
        }

        private void CcOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            _openSettingsAction?.Invoke();
        }

        private void CcZenBtn_Click(object sender, RoutedEventArgs e)
        {
            ToggleZenMode();
            RefreshControlCenterState();
        }

        private void CcWifiCard_Click(object sender, RoutedEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-availablenetworks:");
        }

        private void CcWifiCard_RightClick(object sender, MouseButtonEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:network-wifi");
        }

        private void CcBluetoothCard_Click(object sender, RoutedEventArgs e)
        {
            if (_bluetoothService != null)
            {
                _ = _bluetoothService.SetEnabledAsync(!_bluetoothService.CurrentState.IsEnabled);
            }
        }

        private void CcBluetoothCard_RightClick(object sender, MouseButtonEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-settings:bluetooth");
        }

        private void CcNightLightCard_Click(object sender, RoutedEventArgs e)
        {
            bool nl = DisplayControlService.ToggleNightLight();
            CcNightSubText.Text = nl ? "Đang bật" : "Đang tắt";
            CcNightCircle.Background = nl
                ? new WpfSolidColorBrush(WpfColor.FromRgb(0xF5, 0x9E, 0x0B))
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));
        }

        private void CcMediaPrev_Click(object sender, RoutedEventArgs e) => _mediaPrevAction?.Invoke();
        private void CcMediaPlayPause_Click(object sender, RoutedEventArgs e) => _mediaPlayPauseAction?.Invoke();
        private void CcMediaNext_Click(object sender, RoutedEventArgs e) => _mediaNextAction?.Invoke();

        private void CcDarkMode_Click(object sender, RoutedEventArgs e)
        {
            bool isDark = SystemActionsHelper.ToggleWindowsDarkMode();
            CcDarkModeText.Text = isDark ? "Nền tối" : "Nền sáng";
            CcDarkCircle.Background = isDark
                ? (TryFindResource("AccentBlueBrush") as WpfBrush ?? WpfBrushes.DodgerBlue)
                : new WpfSolidColorBrush(WpfColor.FromRgb(0x3F, 0x3F, 0x46));
        }

        private void CcCapture_Click(object sender, RoutedEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            SystemActionsHelper.LaunchUriOrExe("ms-screenclip:");
        }

        private void CcPinActiveApp_Click(object sender, RoutedEventArgs e)
        {
            if (_lastActiveUserHwnd != IntPtr.Zero && NativeMethods.IsWindow(_lastActiveUserHwnd))
            {
                ToggleWindowTopMost(_lastActiveUserHwnd, _lastActiveAppTitle);
                RefreshControlCenterState();
            }
            else
            {
                _notifier.Notify("Chọn 1 cửa sổ ứng dụng để ghim", NotificationKind.Info);
            }
        }

        private void CcProject_Click(object sender, RoutedEventArgs e)
        {
            ControlCenterPopup.IsOpen = false;
            InputHelper.PressWinPlusP();
        }

        private void CcBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingCcSliders) return;
            int val = (int)Math.Round(e.NewValue);
            CcBrightnessPercentText.Text = $"{val}%";
            DisplayControlService.SetBrightnessPercent(val);
        }

        private void CcVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingCcSliders || _audioService == null) return;
            _audioService.SetVolumePercent((int)Math.Round(e.NewValue));
        }

        private void Popup_Closed(object? sender, EventArgs e)
        {
            _lastClosedPopup = sender as Popup;
            if (ReferenceEquals(sender, MenuPopup))
            {
                _lastClosedMenuAnchor = _activeMenuAnchor;
                _activeMenuAnchor = null;
            }
            if (ReferenceEquals(_currentOpenPopup, sender))
            {
                _currentOpenPopup = null;
            }
            _lastPopupClosedUtc = DateTime.UtcNow;
            if (!AnyPopupOpen())
            {
                UninstallPopupOutsideClickHook();
            }
            EnsureIslandOnTop?.Invoke();
        }

        private void InstallPopupOutsideClickHook()
        {
            if (_popupMouseHook != IntPtr.Zero || _disposed) return;
            _popupMouseDelegate ??= PopupMouseHookCallback;
            using Process proc = Process.GetCurrentProcess();
            using ProcessModule? mod = proc.MainModule;
            IntPtr hMod = NativeMethods.GetModuleHandle(mod?.ModuleName);
            _popupMouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _popupMouseDelegate, hMod, 0);
        }

        private void UninstallPopupOutsideClickHook()
        {
            if (_popupMouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_popupMouseHook);
                _popupMouseHook = IntPtr.Zero;
            }
        }

        private IntPtr PopupMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !_disposed)
            {
                int msg = wParam.ToInt32();
                if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN
                    or NativeMethods.WM_NCLBUTTONDOWN or NativeMethods.WM_NCRBUTTONDOWN)
                {
                    var hookStruct = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    NativeMethods.POINT pt = hookStruct.pt;

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || !AnyPopupOpen()) return;
                        if (IsPointInsideCurrentPopup(pt) || IsPointInsideBarWindow(pt)) return;
                        CloseAllPopups();
                    });
                }
            }
            return NativeMethods.CallNextHookEx(_popupMouseHook, nCode, wParam, lParam);
        }

        private bool IsPointInsideCurrentPopup(NativeMethods.POINT screenPt)
        {
            if (_currentOpenPopup?.Child is not FrameworkElement child || !child.IsVisible) return false;
            try
            {
                System.Windows.Point tl = child.PointToScreen(new System.Windows.Point(0, 0));
                double w = child.ActualWidth * _dpiScale;
                double h = child.ActualHeight * _dpiScale;
                return screenPt.X >= tl.X - 2 && screenPt.X <= tl.X + w + 2
                    && screenPt.Y >= tl.Y - 2 && screenPt.Y <= tl.Y + h + 2;
            }
            catch
            {
                return false;
            }
        }

        private bool IsPointInsideBarWindow(NativeMethods.POINT screenPt)
        {
            if (_hwnd == IntPtr.Zero || !IsVisible) return false;
            return NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT rc)
                && screenPt.X >= rc.Left && screenPt.X <= rc.Right
                && screenPt.Y >= rc.Top && screenPt.Y <= rc.Bottom;
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            UninstallPopupOutsideClickHook();
            _islandTopRetryTimer?.Stop();
            _islandTopRetryTimer = null;
            _thawAutoCollapseTimer?.Stop();
            _thawAutoCollapseTimer = null;

            if (_barHwndSource != null)
            {
                _barHwndSource.RemoveHook(BarWndProc);
                _barHwndSource = null;
            }

            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }
            if (_minimizeHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_minimizeHook);
                _minimizeHook = IntPtr.Zero;
            }
            _foregroundDelegate = null;

            _weatherService?.Dispose();
            _weatherService = null;

            _timerService?.Dispose();
            _timerService = null;

            _wifiService?.Dispose();
            _wifiService = null;

            _bluetoothService?.Dispose();
            _bluetoothService = null;

            _audioService?.Dispose();
            _audioService = null;

            _batteryService?.Dispose();
            _batteryService = null;

            _keyboardLayoutService?.Dispose();
            _keyboardLayoutService = null;

            if (_runningAppsTracker != null && _subscribedRunningApps)
            {
                _runningAppsTracker.WindowsChanged -= OnRunningWindowsChanged;
                _subscribedRunningApps = false;
            }
            if (_sharedWindowTracker == null)
            {
                _runningAppsTracker?.Dispose();
            }
            _runningAppsTracker = null;

            _quickSearchService?.ReleaseIndex();
            _quickSearchService = null;

            _clockService?.Dispose();
            _clockService = null;

            _appBarHelper.Dispose();
            WindowHelper.UnregisterInternalWindow(_hwnd);
        }
    }
}
