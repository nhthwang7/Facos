using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using TopBar.Helpers;
using TopBar.Models;
using TopBar.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfImage = System.Windows.Controls.Image;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace TopBar.Views
{
    /// <summary>
    /// Facos Dock kiểu macOS:
    /// - Hiệu ứng phóng to gợn sóng (Wave Magnification) dùng tọa độ tĩnh cố định -> không rung, không nhảy nhầm giữa các app.
    /// - Hỗ trợ chọn tần số quét 15/30/45/60/90/120 Hz hoặc Theo hệ thống.
    /// - Tự ẩn thông minh khi app phóng to/toàn màn hình như macOS và thu về 1 ô vuông nhỏ có thể bấm để mở lại Dock.
    /// </summary>
    public partial class DockWindow : Window, IDisposable
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        private sealed class DockSlotVisual
        {
            public DockItemModel Item { get; init; } = null!;
            public Grid SlotGrid { get; init; } = null!;
            public ScaleTransform ScaleTransform { get; init; } = null!;
            public TranslateTransform OffsetTransform { get; init; } = null!;
            public double RestCenterAxis { get; init; }
            public double CurrentScale { get; set; } = 1.0;
            public double TargetScale { get; set; } = 1.0;
            public double CurrentSpread { get; set; }
            public double TargetSpread { get; set; }
        }

        private readonly SettingsService _settingsService;
        private readonly DockService _dockService;
        private readonly WindowTrackerService _windowTracker;
        private readonly INotifier _notifier;
        private readonly Action? _openDockSettingsAction;
        private readonly Action? _restoreTaskbarAction;
        private readonly AppBarHelper _appBarHelper = new AppBarHelper();
        private readonly DispatcherTimer _dockStateTimer;
        private readonly DispatcherTimer _trashPollTimer;
        private readonly List<DockSlotVisual> _slots = new List<DockSlotVisual>();

        private IntPtr _hwnd;
        private HwndSource? _hwndSource;
        private List<DockItemModel> _currentItems = new List<DockItemModel>();
        private IReadOnlyList<RunningAppGroup> _latestGroups = Array.Empty<RunningAppGroup>();
        private DockSlotVisual? _hoveredSlot;

        private bool _isPointerInsideDock;
        private bool _isAnimatingWave;
        private long _lastRenderTimestamp;
        private long _lastAdvanceTimestamp;

        private bool _isFullscreenHidden;
        private bool _isTemporarilyHidden;
        private bool _isHandleMode;
        private bool _isContextMenuOpen;
        private DateTime _manualRevealUntilUtc = DateTime.MinValue;
        private DateTime _lastDockMouseTimeUtc = DateTime.UtcNow;
        private DateTime _lastDownloadsClosedUtc = DateTime.MinValue;
        private bool _lastTrashEmpty;
        private WpfColor _currentPopupTint = WpfColor.FromRgb(0x18, 0x18, 0x1C);
        private bool _disposed;

        public DockWindow(
            SettingsService settingsService,
            DockService dockService,
            WindowTrackerService windowTracker,
            INotifier notifier,
            Action? openDockSettingsAction = null,
            Action? restoreTaskbarAction = null)
        {
            InitializeComponent();
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _dockService = dockService ?? throw new ArgumentNullException(nameof(dockService));
            _windowTracker = windowTracker ?? throw new ArgumentNullException(nameof(windowTracker));
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
            _openDockSettingsAction = openDockSettingsAction;
            _restoreTaskbarAction = restoreTaskbarAction;

            _lastTrashEmpty = SystemActionsHelper.IsRecycleBinEmpty();

            _dockStateTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _dockStateTimer.Tick += DockStateTimer_Tick;

            _trashPollTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            _trashPollTimer.Tick += (_, _) =>
            {
                if (_disposed || !_settingsService.Current.EnableMacDock || !_settingsService.Current.DockShowTrash) return;
                bool nowEmpty = SystemActionsHelper.IsRecycleBinEmpty();
                if (nowEmpty != _lastTrashEmpty)
                {
                    _lastTrashEmpty = nowEmpty;
                    RebuildDockItems();
                }
            };

            _windowTracker.WindowsChanged += OnWindowsChanged;
            _appBarHelper.PositionUpdated += _ => Dispatcher.BeginInvoke(PositionDockWindow);

            DockShellBorder.MouseMove += DockItemsPanel_MouseMove;
            DockShellBorder.MouseLeave += DockItemsPanel_MouseLeave;
            DockShellBorder.MouseRightButtonUp += DockShellOrHandle_RightClick;
            DownloadsPopup.Closed += (_, _) => _lastDownloadsClosedUtc = DateTime.UtcNow;
            Loaded += DockWindow_Loaded;
            Closed += (_, _) => Dispose();
        }

        private void DockWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _hwnd = WindowHelper.ConfigureToolWindow(this, noActivate: true);
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);

            _latestGroups = _windowTracker.CurrentGroups;
            ApplyDockSettings();
            _dockStateTimer.Start();
            _trashPollTimer.Start();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return (IntPtr)MA_NOACTIVATE;
            }
            return IntPtr.Zero;
        }

        private void OnWindowsChanged(IReadOnlyList<RunningAppGroup> groups)
        {
            _latestGroups = groups ?? Array.Empty<RunningAppGroup>();
            if (!_settingsService.Current.EnableMacDock) return;
            RebuildDockItems();
        }

        public void ApplyDockSettings()
        {
            if (_disposed) return;

            AppSettings s = _settingsService.Current;
            ApplyThemeStyles(s);

            if (!s.EnableMacDock || _isTemporarilyHidden)
            {
                _appBarHelper.Unregister();
                StopWaveAnimation();
                HideAllCompletely();
                return;
            }

            // Chỉ giữ AppBar chiếm chỗ cố định khi cả AutoHide và SmartHide đều TẮT
            if (!s.DockAutoHide && !s.DockSmartHide && !_isFullscreenHidden)
            {
                RegisterDockAppBar(s);
            }
            else
            {
                _appBarHelper.Unregister();
            }

            RebuildDockItems();
            EvaluateAutoOrSmartHide(forceUpdate: true);
        }

        public void SetFullscreenHidden(bool hidden)
        {
            if (_isFullscreenHidden == hidden) return;
            _isFullscreenHidden = hidden;
            ApplyDockSettings();
        }

        public void SetTemporaryHidden(bool hidden)
        {
            if (_isTemporarilyHidden == hidden) return;
            _isTemporarilyHidden = hidden;
            ApplyDockSettings();
        }

        public void HideForScreenCapture()
        {
            if (_hwnd != IntPtr.Zero && IsVisible)
            {
                Opacity = 0;
            }
        }

        public void RestoreAfterScreenCapture()
        {
            if (_settingsService.Current.EnableMacDock && !_isTemporarilyHidden)
            {
                Opacity = 1;
            }
        }

        public void RebuildDockItems()
        {
            if (_disposed || !IsLoaded) return;

            AppSettings s = _settingsService.Current;
            if (!s.EnableMacDock) return;

            double dpiScale = GetCurrentDpiScale();
            _currentItems = _dockService.BuildDockItems(_latestGroups, dpiScale);

            StopWaveAnimation();
            _hoveredSlot = null;
            HoverLabelPopup.IsOpen = false;

            BuildDockVisuals(s);
            PositionDockWindow();
        }

        private void RegisterDockAppBar(AppSettings s)
        {
            if (_hwnd == IntPtr.Zero) return;

            int baseSize = Math.Clamp(s.DockIconSize, 32, 72);
            double thicknessDip = baseSize + 24.0;

            AppBarEdge edge = s.DockEdge switch
            {
                DockEdgeMode.Left => AppBarEdge.Left,
                DockEdgeMode.Right => AppBarEdge.Right,
                _ => AppBarEdge.Bottom
            };

            _appBarHelper.Unregister();
            _appBarHelper.Register(this, edge, thicknessDip, autoPositionWindow: false);
        }

        private void ApplyThemeStyles(AppSettings s)
        {
            bool isLight = s.BarTheme == BarThemeMode.Light;
            WpfColor glassTint;
            WpfColor popupBase;
            WpfColor popupText;

            switch (s.BarTheme)
            {
                case BarThemeMode.Light:
                    glassTint = WpfColor.FromArgb(0xC8, 0xF4, 0xF4, 0xF8);
                    popupBase = WpfColor.FromRgb(0xF4, 0xF4, 0xF7);
                    popupText = WpfColor.FromRgb(0x18, 0x18, 0x1B);
                    break;
                case BarThemeMode.Midnight:
                    glassTint = WpfColor.FromArgb(0xB8, 0x0B, 0x13, 0x24);
                    popupBase = WpfColor.FromRgb(0x0F, 0x17, 0x2A);
                    popupText = WpfColor.FromRgb(0xE2, 0xE8, 0xF0);
                    break;
                case BarThemeMode.Blue:
                    glassTint = WpfColor.FromArgb(0xB0, 0x10, 0x32, 0x6E);
                    popupBase = WpfColor.FromRgb(0x10, 0x28, 0x52);
                    popupText = WpfColor.FromRgb(0xEF, 0xF6, 0xFF);
                    break;
                case BarThemeMode.Purple:
                    glassTint = WpfColor.FromArgb(0xB0, 0x3B, 0x12, 0x5E);
                    popupBase = WpfColor.FromRgb(0x2B, 0x10, 0x45);
                    popupText = WpfColor.FromRgb(0xFA, 0xF5, 0xFF);
                    break;
                case BarThemeMode.Red:
                    glassTint = WpfColor.FromArgb(0xB0, 0x7A, 0x13, 0x22);
                    popupBase = WpfColor.FromRgb(0x5B, 0x10, 0x1A);
                    popupText = WpfColor.FromRgb(0xFF, 0xF1, 0xF2);
                    break;
                case BarThemeMode.Transparent:
                    glassTint = WpfColor.FromArgb(0x8E, 0x1C, 0x1E, 0x26);
                    popupBase = WpfColor.FromRgb(0x18, 0x18, 0x1C);
                    popupText = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
                default:
                    glassTint = WpfColor.FromArgb(0xB8, 0x16, 0x16, 0x1A);
                    popupBase = WpfColor.FromRgb(0x18, 0x18, 0x1C);
                    popupText = WpfColor.FromRgb(0xF5, 0xF5, 0xF7);
                    break;
            }

            _currentPopupTint = popupBase;

            var dockBg = new WpfSolidColorBrush(glassTint);
            dockBg.Freeze();
            DockShellBorder.Background = dockBg;
            DockShellBorder.BorderBrush = WindowHelper.CreatePopupBorderBrush(
                s.GlassEffect == GlassEffectMode.Simple ? GlassEffectMode.Blur : GlassEffectMode.LiquidGlass,
                isLight);
            DockSpecularSheen.Visibility = s.GlassEffect == GlassEffectMode.Simple ? Visibility.Collapsed : Visibility.Visible;

            var handleBg = new WpfSolidColorBrush(WpfColor.FromArgb(0xC8, popupBase.R, popupBase.G, popupBase.B));
            handleBg.Freeze();
            DockHandleBorder.Background = handleBg;
            DockHandleBorder.BorderBrush = DockShellBorder.BorderBrush;

            var popBg = new WpfSolidColorBrush(WpfColor.FromArgb(0xE0, popupBase.R, popupBase.G, popupBase.B));
            popBg.Freeze();
            Resources["DockPopupBgBrush"] = popBg;
            Resources["DockPopupBorderBrush"] = DockShellBorder.BorderBrush;

            var popTxt = new WpfSolidColorBrush(popupText);
            popTxt.Freeze();
            Resources["DockPopupTextBrush"] = popTxt;

            var popMuted = new WpfSolidColorBrush(isLight
                ? WpfColor.FromRgb(0x52, 0x52, 0x5B)
                : WpfColor.FromRgb(0xA1, 0xA1, 0xAA));
            popMuted.Freeze();
            Resources["DockPopupMutedBrush"] = popMuted;
        }

        private void BuildDockVisuals(AppSettings s)
        {
            _slots.Clear();
            DockItemsPanel.Children.Clear();

            bool isVertical = s.DockEdge != DockEdgeMode.Bottom;
            DockItemsPanel.Orientation = isVertical ? System.Windows.Controls.Orientation.Vertical : System.Windows.Controls.Orientation.Horizontal;

            int iconSize = Math.Clamp(s.DockIconSize, 32, 72);
            double maxMag = Math.Clamp(s.DockMagnification, 1.0, 1.75);
            double growPad = Math.Ceiling(iconSize * (maxMag - 1.0)) + 26.0;

            DockPaddingHost.HorizontalAlignment = s.DockEdge switch
            {
                DockEdgeMode.Left => System.Windows.HorizontalAlignment.Left,
                DockEdgeMode.Right => System.Windows.HorizontalAlignment.Right,
                _ => System.Windows.HorizontalAlignment.Center
            };
            DockPaddingHost.VerticalAlignment = s.DockEdge switch
            {
                DockEdgeMode.Bottom => VerticalAlignment.Bottom,
                _ => VerticalAlignment.Center
            };

            DockPaddingHost.Margin = s.DockEdge switch
            {
                DockEdgeMode.Left => new Thickness(6, 26, growPad, 26),
                DockEdgeMode.Right => new Thickness(growPad, 26, 6, 26),
                _ => new Thickness(28, growPad, 28, 6)
            };

            double slotExtent = iconSize + 10.0;
            bool isLight = s.BarTheme == BarThemeMode.Light;
            WpfColor accent = ParseColor(s.CustomAccentColorHex, WpfColor.FromRgb(0x3B, 0x82, 0xF6));

            double runningAxisOffset = 0.0;

            foreach (DockItemModel item in _currentItems)
            {
                if (item.Kind == DockItemKind.Separator)
                {
                    double sepTotal = 13.2; // 6 + 1.2 + 6
                    var sep = new Border
                    {
                        Background = new WpfSolidColorBrush(isLight
                            ? WpfColor.FromArgb(0x42, 0x00, 0x00, 0x00)
                            : WpfColor.FromArgb(0x48, 0xFF, 0xFF, 0xFF)),
                        Width = isVertical ? iconSize * 0.65 : 1.2,
                        Height = isVertical ? 1.2 : iconSize * 0.68,
                        Margin = isVertical ? new Thickness(0, 6, 0, 6) : new Thickness(6, 0, 6, 0),
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        IsHitTestVisible = false
                    };
                    DockItemsPanel.Children.Add(sep);
                    runningAxisOffset += sepTotal;
                    continue;
                }

                var scale = new ScaleTransform(1.0, 1.0);
                var offset = new TranslateTransform(0, 0);
                var tfGroup = new TransformGroup();
                tfGroup.Children.Add(scale);
                tfGroup.Children.Add(offset);

                WpfPoint origin = s.DockEdge switch
                {
                    DockEdgeMode.Left => new WpfPoint(0.0, 0.5),
                    DockEdgeMode.Right => new WpfPoint(1.0, 0.5),
                    _ => new WpfPoint(0.5, 1.0)
                };

                var slotGrid = new Grid
                {
                    Width = isVertical ? iconSize + 12 : slotExtent,
                    Height = isVertical ? slotExtent : iconSize + 12,
                    Background = new WpfSolidColorBrush(WpfColor.FromArgb(0x01, 0xFF, 0xFF, 0xFF)),
                    ClipToBounds = false,
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                var iconWrapper = new Grid
                {
                    Width = iconSize,
                    Height = iconSize,
                    RenderTransformOrigin = origin,
                    RenderTransform = tfGroup,
                    HorizontalAlignment = s.DockEdge switch
                    {
                        DockEdgeMode.Left => System.Windows.HorizontalAlignment.Left,
                        DockEdgeMode.Right => System.Windows.HorizontalAlignment.Right,
                        _ => System.Windows.HorizontalAlignment.Center
                    },
                    VerticalAlignment = isVertical ? VerticalAlignment.Center : VerticalAlignment.Top,
                    Margin = isVertical ? new Thickness(4, 0, 4, 0) : new Thickness(0, 2, 0, 0)
                };

                var img = new WpfImage
                {
                    Source = item.Icon,
                    Width = iconSize - 2,
                    Height = iconSize - 2,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconWrapper.Children.Add(img);
                slotGrid.Children.Add(iconWrapper);

                // Chấm báo app đang mở (cố định trên viền khe icon)
                if (item.IsRunning)
                {
                    WpfColor dotColor = item.IsForeground
                        ? accent
                        : (isLight ? WpfColor.FromRgb(0x27, 0x27, 0x2A) : WpfColor.FromArgb(0xE8, 0xFF, 0xFF, 0xFF));

                    var dot = new Ellipse
                    {
                        Width = item.IsForeground ? 5.5 : 4.2,
                        Height = item.IsForeground ? 5.5 : 4.2,
                        Fill = new WpfSolidColorBrush(dotColor),
                        IsHitTestVisible = false
                    };

                    if (s.DockEdge == DockEdgeMode.Left)
                    {
                        dot.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                        dot.VerticalAlignment = VerticalAlignment.Center;
                        dot.Margin = new Thickness(-2, 0, 0, 0);
                    }
                    else if (s.DockEdge == DockEdgeMode.Right)
                    {
                        dot.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
                        dot.VerticalAlignment = VerticalAlignment.Center;
                        dot.Margin = new Thickness(0, 0, -2, 0);
                    }
                    else
                    {
                        dot.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                        dot.VerticalAlignment = VerticalAlignment.Bottom;
                        dot.Margin = new Thickness(0, 0, 0, 0);
                    }

                    slotGrid.Children.Add(dot);
                }

                double restCenter = runningAxisOffset + slotExtent / 2.0;
                runningAxisOffset += slotExtent;

                var visualSlot = new DockSlotVisual
                {
                    Item = item,
                    SlotGrid = slotGrid,
                    ScaleTransform = scale,
                    OffsetTransform = offset,
                    RestCenterAxis = restCenter
                };
                _slots.Add(visualSlot);

                slotGrid.MouseEnter += (_, _) => OnSlotMouseEnter(visualSlot);
                slotGrid.MouseLeave += (_, _) => OnSlotMouseLeave(visualSlot);
                slotGrid.MouseLeftButtonUp += (_, ev) =>
                {
                    ev.Handled = true;
                    OnSlotLeftClick(visualSlot);
                };
                slotGrid.MouseRightButtonUp += (_, ev) =>
                {
                    ev.Handled = true;
                    ShowSlotContextMenu(visualSlot);
                };

                DockItemsPanel.Children.Add(slotGrid);
            }
        }

        private void PositionDockWindow()
        {
            if (_disposed || !IsLoaded) return;

            AppSettings s = _settingsService.Current;
            NativeMethods.RECT monitor = AppBarHelper.GetPrimaryMonitorRect(out double dpiScale);
            if (dpiScale <= 0) dpiScale = 1.0;

            double monLeftDip = monitor.Left / dpiScale;
            double monTopDip = monitor.Top / dpiScale;
            double monRightDip = monitor.Right / dpiScale;
            double monBottomDip = monitor.Bottom / dpiScale;
            double monWidthDip = monRightDip - monLeftDip;
            double monHeightDip = monBottomDip - monTopDip;

            double winW;
            double winH;

            if (_isHandleMode)
            {
                bool isVertical = s.DockEdge != DockEdgeMode.Bottom;
                DockHandleBorder.Width = isVertical ? 22 : 34;
                DockHandleBorder.Height = isVertical ? 34 : 22;

                DockHandleBorder.HorizontalAlignment = s.DockEdge switch
                {
                    DockEdgeMode.Left => System.Windows.HorizontalAlignment.Left,
                    DockEdgeMode.Right => System.Windows.HorizontalAlignment.Right,
                    _ => System.Windows.HorizontalAlignment.Center
                };
                DockHandleBorder.VerticalAlignment = s.DockEdge switch
                {
                    DockEdgeMode.Bottom => VerticalAlignment.Bottom,
                    _ => VerticalAlignment.Center
                };

                winW = isVertical ? 28 : 42;
                winH = isVertical ? 42 : 28;
            }
            else
            {
                DockPaddingHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Size desired = DockPaddingHost.DesiredSize;
                double maxW = monWidthDip - 16;
                double maxH = monHeightDip - 44;
                winW = Math.Clamp(Math.Ceiling(desired.Width), 140, Math.Max(220, maxW));
                winH = Math.Clamp(Math.Ceiling(desired.Height), 84, Math.Max(140, maxH));
            }

            double leftDip;
            double topDip;
            switch (s.DockEdge)
            {
                case DockEdgeMode.Left:
                    leftDip = monLeftDip + 2;
                    topDip = monTopDip + (monHeightDip - winH) / 2.0;
                    break;
                case DockEdgeMode.Right:
                    leftDip = monRightDip - winW - 2;
                    topDip = monTopDip + (monHeightDip - winH) / 2.0;
                    break;
                default:
                    leftDip = monLeftDip + (monWidthDip - winW) / 2.0;
                    topDip = monBottomDip - winH - 2;
                    break;
            }

            Width = winW;
            Height = winH;
            Left = leftDip;
            Top = topDip;

            if (_hwnd != IntPtr.Zero)
            {
                int px = (int)Math.Round(leftDip * dpiScale);
                int py = (int)Math.Round(topDip * dpiScale);
                int pw = (int)Math.Round(winW * dpiScale);
                int ph = (int)Math.Round(winH * dpiScale);

                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_TOPMOST,
                    px, py, pw, ph,
                    NativeMethods.SWP_NOACTIVATE);
            }
        }

        private void DockItemsPanel_MouseMove(object sender, WpfMouseEventArgs e)
        {
            if (_slots.Count == 0 || _isHandleMode) return;

            _isPointerInsideDock = true;
            _lastDockMouseTimeUtc = DateTime.UtcNow;

            AppSettings s = _settingsService.Current;
            double maxMag = Math.Clamp(s.DockMagnification, 1.0, 1.75);
            if (s.EcoMode || maxMag <= 1.02)
            {
                ResetWaveTargets();
                ApplyWaveFrame(1.0);
                return;
            }

            bool isVertical = s.DockEdge != DockEdgeMode.Bottom;
            WpfPoint pos = e.GetPosition(DockItemsPanel);
            double pointerAxis = isVertical ? pos.Y : pos.X;

            double iconSize = Math.Clamp(s.DockIconSize, 32, 72);
            double radius = iconSize * 2.3;
            double maxSpread = iconSize * (maxMag - 1.0) * 0.48;

            // Tính Scale và dãn khoảng cách theo TỌA ĐỘ TĨNH RestCenterAxis -> tuyệt đối không nhảy qua lại giữa 2 app
            foreach (DockSlotVisual slot in _slots)
            {
                double delta = slot.RestCenterAxis - pointerAxis;
                double dist = Math.Abs(delta);

                if (dist < radius)
                {
                    double factor = 0.5 * (1.0 + Math.Cos(Math.PI * dist / radius));
                    slot.TargetScale = 1.0 + (maxMag - 1.0) * factor;
                    slot.TargetSpread = Math.Sign(delta) * Math.Sin(Math.PI * dist / radius) * maxSpread * 0.85;
                }
                else
                {
                    slot.TargetScale = 1.0;
                    slot.TargetSpread = Math.Sign(delta) * maxSpread * 0.18 * Math.Max(0.0, 1.0 - (dist - radius) / (radius * 0.9));
                }
            }

            StartWaveAnimation();
        }

        private void DockItemsPanel_MouseLeave(object sender, WpfMouseEventArgs e)
        {
            _isPointerInsideDock = false;
            _hoveredSlot = null;
            HoverLabelPopup.IsOpen = false;
            ResetWaveTargets();

            if (_settingsService.Current.EcoMode)
            {
                ApplyWaveFrame(1.0);
            }
            else
            {
                StartWaveAnimation();
            }
        }

        private void OnSlotMouseEnter(DockSlotVisual slot)
        {
            _hoveredSlot = slot;
            ShowHoverLabel(slot);
        }

        private void OnSlotMouseLeave(DockSlotVisual slot)
        {
            if (ReferenceEquals(_hoveredSlot, slot))
            {
                _hoveredSlot = null;
                HoverLabelPopup.IsOpen = false;
            }
        }

        private void ShowHoverLabel(DockSlotVisual slot)
        {
            if (_isHandleMode || string.IsNullOrWhiteSpace(slot.Item.Title)) return;

            HoverLabelText.Text = slot.Item.Title;
            HoverLabelPopup.PlacementTarget = slot.SlotGrid;

            switch (_settingsService.Current.DockEdge)
            {
                case DockEdgeMode.Left:
                    HoverLabelPopup.Placement = PlacementMode.Right;
                    HoverLabelPopup.HorizontalOffset = 22;
                    HoverLabelPopup.VerticalOffset = 0;
                    break;
                case DockEdgeMode.Right:
                    HoverLabelPopup.Placement = PlacementMode.Left;
                    HoverLabelPopup.HorizontalOffset = -22;
                    HoverLabelPopup.VerticalOffset = 0;
                    break;
                default:
                    HoverLabelPopup.Placement = PlacementMode.Top;
                    HoverLabelPopup.HorizontalOffset = 0;
                    HoverLabelPopup.VerticalOffset = -22;
                    break;
            }

            HoverLabelPopup.IsOpen = true;
        }

        private void ResetWaveTargets()
        {
            foreach (DockSlotVisual slot in _slots)
            {
                slot.TargetScale = 1.0;
                slot.TargetSpread = 0.0;
            }
        }

        private void StartWaveAnimation()
        {
            if (_isAnimatingWave) return;
            _isAnimatingWave = true;
            _lastRenderTimestamp = Stopwatch.GetTimestamp();
            _lastAdvanceTimestamp = _lastRenderTimestamp;
            CompositionTarget.Rendering += OnWaveRenderingFrame;
        }

        private void StopWaveAnimation()
        {
            if (!_isAnimatingWave) return;
            _isAnimatingWave = false;
            CompositionTarget.Rendering -= OnWaveRenderingFrame;
        }

        private void OnWaveRenderingFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            int targetFps = _settingsService.Current.AnimationRefreshRateFps;

            if (targetFps > 0)
            {
                double elapsedSinceAdvanceMs = (now - _lastAdvanceTimestamp) * 1000.0 / Stopwatch.Frequency;
                double minIntervalMs = 1000.0 / Math.Clamp(targetFps, 15, 240);
                if (elapsedSinceAdvanceMs + 0.4 < minIntervalMs)
                {
                    return;
                }
            }

            double dtSeconds = Math.Clamp((now - _lastRenderTimestamp) / (double)Stopwatch.Frequency, 0.004, 0.08);
            _lastRenderTimestamp = now;
            _lastAdvanceTimestamp = now;

            // Tốc độ tiệm cận độc lập tần số quét: mượt như nhau ở 15/30/60/120 Hz
            double blend = 1.0 - Math.Exp(-19.0 * dtSeconds);
            if (!ApplyWaveFrame(blend))
            {
                StopWaveAnimation();
            }
        }

        private bool ApplyWaveFrame(double blend)
        {
            if (_disposed || _slots.Count == 0) return false;

            AppSettings s = _settingsService.Current;
            bool isVertical = s.DockEdge != DockEdgeMode.Bottom;
            bool stillMoving = false;

            foreach (DockSlotVisual slot in _slots)
            {
                double diffScale = slot.TargetScale - slot.CurrentScale;
                double diffSpread = slot.TargetSpread - slot.CurrentSpread;

                if (Math.Abs(diffScale) > 0.004 || Math.Abs(diffSpread) > 0.12)
                {
                    slot.CurrentScale += diffScale * blend;
                    slot.CurrentSpread += diffSpread * blend;
                    stillMoving = true;
                }
                else
                {
                    slot.CurrentScale = slot.TargetScale;
                    slot.CurrentSpread = slot.TargetSpread;
                }

                double sc = slot.CurrentScale;
                slot.ScaleTransform.ScaleX = sc;
                slot.ScaleTransform.ScaleY = sc;

                double liftPx = (sc - 1.0) * 10.0;
                if (s.DockEdge == DockEdgeMode.Left)
                {
                    slot.OffsetTransform.X = liftPx;
                    slot.OffsetTransform.Y = slot.CurrentSpread;
                }
                else if (s.DockEdge == DockEdgeMode.Right)
                {
                    slot.OffsetTransform.X = -liftPx;
                    slot.OffsetTransform.Y = slot.CurrentSpread;
                }
                else
                {
                    slot.OffsetTransform.X = slot.CurrentSpread;
                    slot.OffsetTransform.Y = -liftPx;
                }
            }

            return stillMoving;
        }

        private void DockStateTimer_Tick(object? sender, EventArgs e)
        {
            EvaluateAutoOrSmartHide(forceUpdate: false);
        }

        private void EvaluateAutoOrSmartHide(bool forceUpdate)
        {
            if (_disposed) return;
            AppSettings s = _settingsService.Current;
            if (!s.EnableMacDock || _isTemporarilyHidden) return;

            if (DownloadsPopup.IsOpen || _isContextMenuOpen)
            {
                _lastDockMouseTimeUtc = DateTime.UtcNow;
                SwitchMode(handleMode: false, forceUpdate);
                return;
            }

            if (_isPointerInsideDock)
            {
                _lastDockMouseTimeUtc = DateTime.UtcNow;
                SwitchMode(handleMode: false, forceUpdate);
                return;
            }

            // Nếu người dùng vừa bấm ô vuông để mở Dock, giữ mở tối thiểu 2.6 giây
            if (DateTime.UtcNow < _manualRevealUntilUtc)
            {
                SwitchMode(handleMode: false, forceUpdate);
                return;
            }

            bool wantHide = _isFullscreenHidden || s.DockAutoHide || (s.DockSmartHide && IsForegroundCoveringDock(s));

            if (wantHide)
            {
                if (s.DockAutoHide && IsCursorAtDockTriggerEdge(s))
                {
                    _lastDockMouseTimeUtc = DateTime.UtcNow;
                    SwitchMode(handleMode: false, forceUpdate);
                    return;
                }

                if (_isHandleMode || (DateTime.UtcNow - _lastDockMouseTimeUtc).TotalMilliseconds > 420)
                {
                    SwitchMode(handleMode: true, forceUpdate);
                }
            }
            else
            {
                SwitchMode(handleMode: false, forceUpdate);
            }
        }

        private void SwitchMode(bool handleMode, bool forceUpdate)
        {
            if (!forceUpdate && _isHandleMode == handleMode && IsVisible) return;

            _isHandleMode = handleMode;
            HoverLabelPopup.IsOpen = false;
            if (handleMode)
            {
                DownloadsPopup.IsOpen = false;
                StopWaveAnimation();
                ResetWaveTargets();
                ApplyWaveFrame(1.0);
                DockPaddingHost.Visibility = Visibility.Collapsed;
                DockHandleBorder.Visibility = Visibility.Visible;
            }
            else
            {
                DockHandleBorder.Visibility = Visibility.Collapsed;
                DockPaddingHost.Visibility = Visibility.Visible;
            }

            if (!IsVisible) Show();
            Opacity = 1;
            PositionDockWindow();
        }

        private void HideAllCompletely()
        {
            HoverLabelPopup.IsOpen = false;
            DownloadsPopup.IsOpen = false;
            if (IsVisible) Hide();
        }

        private bool IsForegroundCoveringDock(AppSettings s)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd || !NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
            {
                return false;
            }

            if (WindowHelper.IsInternalWindow(fg)) return false;

            string cls = NativeMethods.GetWindowClassName(fg);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
            {
                return false;
            }

            IntPtr primaryMon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = 0, Y = 0 }, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            IntPtr fgMon = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (fgMon != primaryMon) return false;

            // Phóng to (Maximize) trên Windows là trường hợp phổ biến nhất cần Dock tự thu gọn như macOS
            if (NativeMethods.IsZoomed(fg)) return true;

            if (!NativeMethods.GetWindowRect(fg, out NativeMethods.RECT winRc)) return false;
            NativeMethods.RECT monRc = AppBarHelper.GetPrimaryMonitorRect(out double dpi);
            if (dpi <= 0) dpi = 1.0;

            int dockBandPx = (int)Math.Round((Math.Clamp(s.DockIconSize, 32, 72) + 22) * dpi);
            return s.DockEdge switch
            {
                DockEdgeMode.Left => winRc.Left <= monRc.Left + dockBandPx && winRc.Bottom > monRc.Top + 60,
                DockEdgeMode.Right => winRc.Right >= monRc.Right - dockBandPx && winRc.Bottom > monRc.Top + 60,
                _ => winRc.Bottom >= monRc.Bottom - dockBandPx && winRc.Right - winRc.Left > 280
            };
        }

        private static bool IsCursorAtDockTriggerEdge(AppSettings s)
        {
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt)) return false;
            NativeMethods.RECT mon = AppBarHelper.GetPrimaryMonitorRect(out _);
            return s.DockEdge switch
            {
                DockEdgeMode.Left => pt.X <= mon.Left + 4 && pt.Y >= mon.Top + 40 && pt.Y <= mon.Bottom - 20,
                DockEdgeMode.Right => pt.X >= mon.Right - 4 && pt.Y >= mon.Top + 40 && pt.Y <= mon.Bottom - 20,
                _ => pt.Y >= mon.Bottom - 4 && pt.X >= mon.Left + 40 && pt.X <= mon.Right - 40
            };
        }

        private void DockHandleBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            RevealDockFromHandle();
        }

        private void DockHandleBorder_MouseEnter(object sender, WpfMouseEventArgs e)
        {
            DockHandleBorder.Opacity = 1.0;
        }

        private void DockHandleBorder_MouseLeave(object sender, WpfMouseEventArgs e)
        {
            DockHandleBorder.Opacity = 0.86;
        }

        public void RevealDockFromHandle()
        {
            _manualRevealUntilUtc = DateTime.UtcNow.AddSeconds(3.0);
            _lastDockMouseTimeUtc = DateTime.UtcNow;
            RebuildDockItems();
            SwitchMode(handleMode: false, forceUpdate: true);
        }

        private void DockShellOrHandle_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            HoverLabelPopup.IsOpen = false;
            AppSettings s = _settingsService.Current;

            var menu = new WpfContextMenu();

            var customDockItem = new WpfMenuItem { Header = "Tùy chỉnh Dock (Mở cài đặt)…" };
            customDockItem.Click += (_, _) => _openDockSettingsAction?.Invoke();
            menu.Items.Add(customDockItem);

            menu.Items.Add(new Separator());

            var smartHideItem = new WpfMenuItem
            {
                Header = "Tự ẩn khi phóng to / toàn màn hình",
                IsCheckable = true,
                IsChecked = s.DockSmartHide
            };
            smartHideItem.Click += (_, _) =>
            {
                _settingsService.Update(st => st.DockSmartHide = !st.DockSmartHide);
                ApplyDockSettings();
            };
            menu.Items.Add(smartHideItem);

            var autoHideItem = new WpfMenuItem
            {
                Header = "Luôn tự động ẩn Dock",
                IsCheckable = true,
                IsChecked = s.DockAutoHide
            };
            autoHideItem.Click += (_, _) =>
            {
                _settingsService.Update(st => st.DockAutoHide = !st.DockAutoHide);
                ApplyDockSettings();
            };
            menu.Items.Add(autoHideItem);

            var restoreTbItem = new WpfMenuItem { Header = "Khôi phục Taskbar Windows" };
            restoreTbItem.Click += (_, _) =>
            {
                _settingsService.Update(st => st.ReplaceWindowsTaskbar = false);
                _restoreTaskbarAction?.Invoke();
            };
            menu.Items.Add(restoreTbItem);

            menu.Opened += (_, _) => _isContextMenuOpen = true;
            menu.Closed += (_, _) => _isContextMenuOpen = false;
            menu.PlacementTarget = sender as UIElement ?? this;
            menu.IsOpen = true;
        }

        private void OnSlotLeftClick(DockSlotVisual slot)
        {
            HoverLabelPopup.IsOpen = false;
            DockItemModel item = slot.Item;

            switch (item.Kind)
            {
                case DockItemKind.DownloadsStack:
                    OpenDownloadsPopup(slot.SlotGrid);
                    break;

                case DockItemKind.Trash:
                    SystemActionsHelper.LaunchUriOrExe("explorer.exe", "shell:RecycleBinFolder");
                    break;

                case DockItemKind.ShowDesktop:
                    SystemActionsHelper.SetAllWindowsMinimized(true);
                    break;

                default:
                    HandleAppClick(item);
                    break;
            }
        }

        private static void HandleAppClick(DockItemModel item)
        {
            if ((Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0)
            {
                IntPtr primaryHwnd = item.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                SystemActionsHelper.OpenNewWindow(primaryHwnd, item.ExePath);
                return;
            }

            if (item.Windows.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(item.ExePath) && File.Exists(item.ExePath))
                {
                    SystemActionsHelper.LaunchUriOrExe(item.ExePath);
                }
                return;
            }

            if (item.Windows.Count == 1)
            {
                IntPtr h = item.Windows[0].Hwnd;
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg == h && !NativeMethods.IsIconic(h))
                {
                    NativeMethods.ShowWindow(h, NativeMethods.SW_MINIMIZE);
                }
                else
                {
                    FocusWindow(h);
                }
                return;
            }

            TrackedWindowInfo? nextWin = item.Windows.FirstOrDefault(w => !w.IsForeground) ?? item.Windows[0];
            FocusWindow(nextWin.Hwnd);
        }

        private void ShowSlotContextMenu(DockSlotVisual slot)
        {
            HoverLabelPopup.IsOpen = false;
            DockItemModel item = slot.Item;

            var menu = new WpfContextMenu();

            if (item.Kind == DockItemKind.Trash)
            {
                var openTrash = new WpfMenuItem { Header = "Mở Thùng rác" };
                openTrash.Click += (_, _) => SystemActionsHelper.LaunchUriOrExe("explorer.exe", "shell:RecycleBinFolder");
                menu.Items.Add(openTrash);

                var emptyTrash = new WpfMenuItem
                {
                    Header = "Dọn sạch Thùng rác",
                    IsEnabled = !SystemActionsHelper.IsRecycleBinEmpty()
                };
                emptyTrash.Click += async (_, _) =>
                {
                    await SystemActionsHelper.EmptyRecycleBinAsync(_notifier);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _lastTrashEmpty = SystemActionsHelper.IsRecycleBinEmpty();
                        RebuildDockItems();
                    });
                };
                menu.Items.Add(emptyTrash);
            }
            else if (item.Kind == DockItemKind.DownloadsStack)
            {
                var openDl = new WpfMenuItem { Header = "Mở thư mục Tải xuống" };
                openDl.Click += (_, _) => SystemActionsHelper.OpenDownloadsFolder();
                menu.Items.Add(openDl);
            }
            else
            {
                if (item.Windows.Count > 0)
                {
                    foreach (TrackedWindowInfo win in item.Windows)
                    {
                        string label = win.Title.Length > 42 ? win.Title[..41] + "…" : win.Title;
                        var wItem = new WpfMenuItem { Header = string.IsNullOrWhiteSpace(label) ? item.Title : label };
                        IntPtr target = win.Hwnd;
                        wItem.Click += (_, _) => FocusWindow(target);
                        menu.Items.Add(wItem);
                    }
                    menu.Items.Add(new Separator());
                }

                IntPtr primaryHwnd = item.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                var newWin = new WpfMenuItem { Header = $"Mở cửa sổ mới ({item.Title})" };
                newWin.Click += (_, _) => SystemActionsHelper.OpenNewWindow(primaryHwnd, item.ExePath);
                menu.Items.Add(newWin);

                if (!string.IsNullOrWhiteSpace(item.ExePath) && File.Exists(item.ExePath))
                {
                    bool pinned = _dockService.IsPinned(item.ExePath);
                    var pinDock = new WpfMenuItem
                    {
                        Header = pinned ? "Bỏ ghim khỏi Dock" : "Ghim vào Dock"
                    };
                    pinDock.Click += (_, _) =>
                    {
                        _dockService.TogglePin(item.ExePath);
                        RebuildDockItems();
                    };
                    menu.Items.Add(pinDock);
                }

                if (primaryHwnd != IntPtr.Zero)
                {
                    bool onTop = SystemActionsHelper.IsWindowTopMost(primaryHwnd);
                    var pinTop = new WpfMenuItem
                    {
                        Header = onTop ? "Bỏ ghim trên cùng" : "Ghim lên trên cùng (Always on Top)"
                    };
                    pinTop.Click += (_, _) =>
                    {
                        SystemActionsHelper.SetWindowTopMost(primaryHwnd, !onTop);
                        _notifier.Notify(!onTop ? $"Đã ghim {item.Title} lên trên cùng" : $"Đã bỏ ghim {item.Title}", NotificationKind.Info);
                    };
                    menu.Items.Add(pinTop);

                    var closeAll = new WpfMenuItem { Header = $"Đóng {item.Title}" };
                    List<IntPtr> hwnds = item.Windows.Select(w => w.Hwnd).ToList();
                    closeAll.Click += (_, _) =>
                    {
                        foreach (IntPtr h in hwnds)
                        {
                            NativeMethods.PostMessage(h, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        }
                    };
                    menu.Items.Add(closeAll);
                }
            }

            menu.Items.Add(new Separator());
            var dockSettingsItem = new WpfMenuItem { Header = "Tùy chỉnh Dock…" };
            dockSettingsItem.Click += (_, _) => _openDockSettingsAction?.Invoke();
            menu.Items.Add(dockSettingsItem);

            menu.Opened += (_, _) => _isContextMenuOpen = true;
            menu.Closed += (_, _) => _isContextMenuOpen = false;
            slot.SlotGrid.ContextMenu = menu;
            menu.PlacementTarget = slot.SlotGrid;
            menu.IsOpen = true;
        }

        private void OpenDownloadsPopup(FrameworkElement anchor)
        {
            if (DownloadsPopup.IsOpen)
            {
                DownloadsPopup.IsOpen = false;
                return;
            }

            if ((DateTime.UtcNow - _lastDownloadsClosedUtc).TotalMilliseconds < 280)
            {
                return;
            }

            DownloadsListPanel.Children.Clear();
            List<FileSystemInfo> files = DockService.GetRecentDownloads(12);
            DownloadsCountText.Text = $"{files.Count} mục";

            if (files.Count == 0)
            {
                DownloadsListPanel.Children.Add(new TextBlock
                {
                    Text = "Thư mục Tải xuống đang trống.",
                    FontSize = 12,
                    Margin = new Thickness(6, 12, 6, 12),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Foreground = (WpfBrush)Resources["DockPopupMutedBrush"]
                });
            }
            else
            {
                double dpi = GetCurrentDpiScale();
                foreach (FileSystemInfo fsi in files)
                {
                    BitmapSource? fileIcon = ShellIconHelper.GetAppIcon(null, fsi.FullName, dpi, IntPtr.Zero, desiredPixelSize: 32);

                    var btn = new WpfButton
                    {
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
                        Cursor = System.Windows.Input.Cursors.Hand,
                        Margin = new Thickness(0, 1, 0, 1)
                    };

                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var icon = new WpfImage
                    {
                        Source = fileIcon,
                        Width = 22,
                        Height = 22,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(icon, 0);
                    row.Children.Add(icon);

                    var textStack = new StackPanel { Margin = new Thickness(4, 2, 2, 2) };
                    textStack.Children.Add(new TextBlock
                    {
                        Text = fsi.Name,
                        FontSize = 12.5,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = (WpfBrush)Resources["DockPopupTextBrush"]
                    });
                    textStack.Children.Add(new TextBlock
                    {
                        Text = fsi.LastWriteTime.ToString("dd/MM/yyyy HH:mm"),
                        FontSize = 10.5,
                        Foreground = (WpfBrush)Resources["DockPopupMutedBrush"]
                    });
                    Grid.SetColumn(textStack, 1);
                    row.Children.Add(textStack);

                    btn.Content = row;
                    string targetPath = fsi.FullName;
                    btn.Click += (_, _) =>
                    {
                        DownloadsPopup.IsOpen = false;
                        SystemActionsHelper.LaunchUriOrExe(targetPath);
                    };

                    DownloadsListPanel.Children.Add(btn);
                }
            }

            DownloadsPopup.PlacementTarget = anchor;
            switch (_settingsService.Current.DockEdge)
            {
                case DockEdgeMode.Left:
                    DownloadsPopup.Placement = PlacementMode.Right;
                    DownloadsPopup.HorizontalOffset = 14;
                    DownloadsPopup.VerticalOffset = 0;
                    break;
                case DockEdgeMode.Right:
                    DownloadsPopup.Placement = PlacementMode.Left;
                    DownloadsPopup.HorizontalOffset = -14;
                    DownloadsPopup.VerticalOffset = 0;
                    break;
                default:
                    DownloadsPopup.Placement = PlacementMode.Top;
                    DownloadsPopup.HorizontalOffset = 0;
                    DownloadsPopup.VerticalOffset = -12;
                    break;
            }

            DownloadsPopup.IsOpen = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                WindowHelper.ApplyPopupGlass(DownloadsPopup, GlassEffectMode.Blur, _currentPopupTint)));
        }

        private void OpenDownloadsFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            DownloadsPopup.IsOpen = false;
            SystemActionsHelper.OpenDownloadsFolder();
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

        private double GetCurrentDpiScale()
        {
            PresentationSource? src = PresentationSource.FromVisual(this);
            return src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }

        private static WpfColor ParseColor(string? hex, WpfColor fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex) &&
                    System.Windows.Media.ColorConverter.ConvertFromString(hex) is WpfColor c)
                {
                    return c;
                }
            }
            catch { }
            return fallback;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _dockStateTimer.Stop();
            _trashPollTimer.Stop();
            StopWaveAnimation();

            _windowTracker.WindowsChanged -= OnWindowsChanged;
            _appBarHelper.Unregister();
            _appBarHelper.Dispose();

            _hwndSource?.RemoveHook(WndProc);
            if (_hwnd != IntPtr.Zero)
            {
                WindowHelper.UnregisterInternalWindow(_hwnd);
            }
        }
    }
}
