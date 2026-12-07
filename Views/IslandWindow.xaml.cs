using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using TopBar.Helpers;
using TopBar.Models;
using TopBar.Services;
using MediaState = TopBar.Services.MediaState;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDataObject = System.Windows.DataObject;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfPowerLineStatus = System.Windows.Forms.PowerLineStatus;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;
using WpfSystemInformation = System.Windows.Forms.SystemInformation;

namespace TopBar.Views
{
    public partial class IslandWindow : Window, IDisposable
    {
        private enum IslandState
        {
            Idle,
            Media,
            Popup,
            Mic,
            BlackHole
        }

        private sealed class PopupEntry
        {
            public string Message { get; init; } = string.Empty;
            public string IconKey { get; init; } = "IconInfo";
            public string ColorHex { get; init; } = "#60A5FA";
        }

        public static readonly DependencyProperty PillCornerRadiusProperty =
            DependencyProperty.Register(
                nameof(PillCornerRadius),
                typeof(double),
                typeof(IslandWindow),
                new PropertyMetadata(11.0, OnPillCornerRadiusChanged));

        public double PillCornerRadius
        {
            get => (double)GetValue(PillCornerRadiusProperty);
            set => SetValue(PillCornerRadiusProperty, value);
        }

        private static void OnPillCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is IslandWindow w)
            {
                w.PillBorder.CornerRadius = new CornerRadius((double)e.NewValue);
            }
        }

        private readonly SettingsService _settingsService;
        private readonly Queue<PopupEntry> _popupQueue = new Queue<PopupEntry>();
        private readonly DispatcherTimer _popupTimer;

        private MicrophoneMonitorService? _micService;
        private MediaMonitorService? _mediaService;
        private ClipboardMonitorService? _clipboardService;
        private DropShelfService? _dropShelfService;
        private DispatcherTimer? _dragDetectTimer;

        private IslandState _currentState = IslandState.Idle;
        private MicStatus _micStatus = new MicStatus();
        private MediaState _mediaStatus = new MediaState();
        private PopupEntry? _activePopup;

        private IntPtr _hwnd;
        private bool _isTemporarilyHidden;
        private bool _isFullscreenHidden;
        private bool _isMediaMinimized;
        private WpfPowerLineStatus _lastPowerLineStatus;

        // Trạng thái Hố đen kéo-thả lưu trữ
        private bool _isGlobalDragNearNotch;
        private bool _isDragHoveringIsland;
        private bool _isInternalDragOut;
        private bool _wasLeftMouseDown;
        private NativeMethods.POINT _mouseDownOriginPx;
        private DateTime _leftReleasedUtc = DateTime.MinValue;
        private WpfPoint? _shelfDragStartPt;
        private ShelfItem? _shelfDragCandidate;
        private DateTime _lastShelfPopupClosedUtc = DateTime.MinValue;
        private IntPtr _mouseDownFgHwnd;
        private NativeMethods.RECT _mouseDownFgRect;
        private bool _isBlackHoleExiting;
        private int _blackHoleExitToken;
        private bool _disposed;

        public IntPtr HwndHandle => _hwnd;
        public ClipboardMonitorService? ClipboardMonitor => _clipboardService;
        public MediaState CurrentMediaState => _mediaStatus;
        public event Action<MediaState>? MediaStateUpdated;

        public void ToggleMediaPlayPause()
        {
            if (_mediaService != null) _ = _mediaService.TogglePlayPauseAsync();
        }

        public void PreviousMedia()
        {
            if (_mediaService != null) _ = _mediaService.PreviousAsync();
        }

        public void NextMedia()
        {
            if (_mediaService != null) _ = _mediaService.NextAsync();
        }

        public IslandWindow(SettingsService settingsService)
        {
            InitializeComponent();
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _lastPowerLineStatus = WpfSystemInformation.PowerStatus.PowerLineStatus;

            _popupTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _popupTimer.Tick += OnPopupTimerTick;

            SourceInitialized += OnSourceInitialized;
            Closed += (_, _) => Dispose();
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _hwnd = WindowHelper.ConfigureToolWindow(this, noActivate: true);
            RepositionOnPrimaryMonitor();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            ApplyThemeSettings();
            ApplyModuleSettings();
            EvaluateState(animate: false);
        }

        /// <summary>
        /// Cập nhật màu sắc Dynamic Island theo cài đặt IslandTheme và màu nhấn.
        /// </summary>
        public void ApplyThemeSettings()
        {
            AppSettings s = _settingsService.Current;
            WpfColor bg;
            WpfColor border;

            switch (s.IslandTheme)
            {
                case IslandThemeMode.Glass:
                    var clearGlass = new LinearGradientBrush
                    {
                        StartPoint = new WpfPoint(0.1, 0),
                        EndPoint = new WpfPoint(0.9, 1)
                    };
                    clearGlass.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x52, 0xFF, 0xFF, 0xFF), 0.0));
                    clearGlass.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x22, 0xE2, 0xE8, 0xF0), 0.48));
                    clearGlass.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x42, 0xE0, 0xF2, 0xFE), 1.0));
                    clearGlass.Freeze();

                    PillBorder.Background = clearGlass;
                    PillBorder.BorderBrush = WindowHelper.CreatePopupBorderBrush(GlassEffectMode.LiquidGlass, false);
                    IslandSpecularHighlight.Visibility = Visibility.Visible;
                    break;
                case IslandThemeMode.Accent:
                    WpfColor accent = ParseColorOrDefault(s.CustomAccentColorHex, WpfColor.FromRgb(0x3B, 0x82, 0xF6));
                    bg = WpfColor.FromArgb(0xE0, (byte)(accent.R / 5), (byte)(accent.G / 5), (byte)(accent.B / 5));
                    border = WpfColor.FromArgb(0x70, accent.R, accent.G, accent.B);
                    var bgAccent = new WpfSolidColorBrush(bg);
                    bgAccent.Freeze();
                    var accentBorder = new WpfSolidColorBrush(border);
                    accentBorder.Freeze();
                    PillBorder.Background = bgAccent;
                    PillBorder.BorderBrush = accentBorder;
                    IslandSpecularHighlight.Visibility = Visibility.Collapsed;
                    break;
                default:
                    bg = WpfColor.FromArgb(0xE6, 0x0A, 0x0A, 0x0A);
                    border = WpfColor.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
                    var bgDef = new WpfSolidColorBrush(bg);
                    bgDef.Freeze();
                    var defBorder = new WpfSolidColorBrush(border);
                    defBorder.Freeze();
                    PillBorder.Background = bgDef;
                    PillBorder.BorderBrush = defBorder;
                    IslandSpecularHighlight.Visibility = Visibility.Collapsed;
                    break;
            }

            if (s.EcoMode)
            {
                MicDot.BeginAnimation(OpacityProperty, null);
                MicDot.Opacity = 1.0;
                StopMarqueeAnimation();
            }
            else if (_currentState == IslandState.Mic)
            {
                StartMicPulseAnimation();
            }
            else if (_currentState == IslandState.Media && !_isMediaMinimized)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateMarqueeAnimation));
            }
        }

        private static WpfColor ParseColorOrDefault(string? hex, WpfColor fallback)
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

        /// <summary>
        /// Canh giữa Dynamic Island ở cạnh trên màn hình chính theo MONITORINFO và DPI thực tế.
        /// </summary>
        public void RepositionOnPrimaryMonitor()
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;

            NativeMethods.RECT rect = AppBarHelper.GetPrimaryMonitorRect(out double dpiScale);
            int winWidthPx = (int)Math.Round(Width * dpiScale);
            int winHeightPx = (int)Math.Round(Height * dpiScale);
            int leftPx = rect.Left + (rect.Width - winWidthPx) / 2;
            int topPx = rect.Top + (int)Math.Round(4 * dpiScale);

            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                leftPx,
                topPx,
                winWidthPx,
                winHeightPx,
                NativeMethods.SWP_NOACTIVATE);
        }

        /// <summary>
        /// Khởi tạo lười hoặc giải phóng Mic / Media / Clipboard monitor theo settings.json.
        /// </summary>
        public void ApplyModuleSettings()
        {
            AppSettings s = _settingsService.Current;

            if (s.EnableMicMonitor)
            {
                if (_micService == null)
                {
                    _micService = new MicrophoneMonitorService(Dispatcher);
                    _micService.MicStatusChanged += OnMicStatusChanged;
                    _micStatus = _micService.CurrentStatus;
                }
            }
            else
            {
                if (_micService != null)
                {
                    _micService.MicStatusChanged -= OnMicStatusChanged;
                    _micService.Dispose();
                    _micService = null;
                }
                _micStatus = new MicStatus { IsActive = false };
            }

            if (s.EnableMediaMonitor)
            {
                if (_mediaService == null)
                {
                    _mediaService = new MediaMonitorService(Dispatcher);
                    _mediaService.MediaChanged += OnMediaChanged;
                    _mediaStatus = _mediaService.CurrentState;
                }
            }
            else
            {
                if (_mediaService != null)
                {
                    _mediaService.MediaChanged -= OnMediaChanged;
                    _mediaService.Dispose();
                    _mediaService = null;
                }
                _mediaStatus = new MediaState { HasSession = false };
            }

            if (s.EnableClipboardMonitor)
            {
                if (_clipboardService == null)
                {
                    _clipboardService = new ClipboardMonitorService();
                    _clipboardService.ClipboardCopied += OnClipboardCopied;
                }
            }
            else
            {
                if (_clipboardService != null)
                {
                    _clipboardService.ClipboardCopied -= OnClipboardCopied;
                    _clipboardService.Dispose();
                    _clipboardService = null;
                }
            }

            if (s.EnableDropShelf)
            {
                if (_dropShelfService == null)
                {
                    _dropShelfService = new DropShelfService();
                    _dropShelfService.ItemsChanged += OnShelfItemsChanged;
                }

                if (_dragDetectTimer == null)
                {
                    _dragDetectTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(100)
                    };
                    _dragDetectTimer.Tick += OnDragDetectTick;
                    _dragDetectTimer.Start();
                }

                UpdateShelfIndicators();
            }
            else
            {
                ShelfPopup.IsOpen = false;
                _isGlobalDragNearNotch = false;
                _isDragHoveringIsland = false;
                _dragDetectTimer?.Stop();
                _dragDetectTimer = null;

                if (_dropShelfService != null)
                {
                    _dropShelfService.ItemsChanged -= OnShelfItemsChanged;
                    _dropShelfService = null;
                }

                UpdateShelfIndicators();
            }

            EvaluateState(animate: true);
        }

        // =====================================================================
        // NHẬN SỰ KIỆN TỪ CÁC MONITOR & INOTIFIER
        // =====================================================================

        public void EnqueueNotification(string message, NotificationKind kind)
        {
            if (_disposed) return;

            (string iconKey, string colorHex) = kind switch
            {
                NotificationKind.Success => ("IconInfo", "#4ADE80"),
                NotificationKind.Warning => ("IconInfo", "#FBBF24"),
                NotificationKind.Error => ("IconInfo", "#F87171"),
                _ => ("IconInfo", "#60A5FA")
            };

            EnqueuePopup(new PopupEntry
            {
                Message = message,
                IconKey = iconKey,
                ColorHex = colorHex
            });
        }

        private void OnClipboardCopied(string previewText)
        {
            if (_disposed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                EnqueuePopup(new PopupEntry
                {
                    Message = previewText,
                    IconKey = "IconClipboard",
                    ColorHex = "#60A5FA"
                });
            });
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (_disposed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;

                if (e.Mode == PowerModes.Resume)
                {
                    EnqueueNotification("Đã tiếp tục hoạt động sau khi ngủ", NotificationKind.Info);
                    return;
                }

                if (e.Mode == PowerModes.StatusChange)
                {
                    WpfPowerLineStatus current = WpfSystemInformation.PowerStatus.PowerLineStatus;
                    if (current != _lastPowerLineStatus)
                    {
                        _lastPowerLineStatus = current;
                        if (current == WpfPowerLineStatus.Online)
                        {
                            EnqueueNotification("Đang sạc pin", NotificationKind.Success);
                        }
                        else if (current == WpfPowerLineStatus.Offline)
                        {
                            EnqueueNotification("Đã rút sạc", NotificationKind.Warning);
                        }
                    }
                }
            });
        }

        private void EnqueuePopup(PopupEntry entry)
        {
            // Quy tắc máy trạng thái: khi có Mic thì bỏ qua mọi popup tạm thời
            if (_micStatus.IsActive)
            {
                return;
            }

            if (_activePopup == null)
            {
                ShowPopupEntry(entry);
                return;
            }

            if (_popupQueue.Count < 3)
            {
                _popupQueue.Enqueue(entry);
            }
        }

        private void ShowPopupEntry(PopupEntry entry)
        {
            _activePopup = entry;
            PopupMessageText.Text = entry.Message;
            if (TryFindResource(entry.IconKey) is Geometry geo)
            {
                PopupIconPath.Data = geo;
            }
            PopupIconPath.Fill = new WpfSolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(entry.ColorHex));

            _popupTimer.Stop();
            _popupTimer.Start();
            EvaluateState(animate: true);
        }

        private void OnPopupTimerTick(object? sender, EventArgs e)
        {
            _popupTimer.Stop();
            if (_disposed) return;

            if (_popupQueue.Count > 0 && !_micStatus.IsActive)
            {
                ShowPopupEntry(_popupQueue.Dequeue());
                return;
            }

            _activePopup = null;
            EvaluateState(animate: true);
        }

        private void OnMicStatusChanged(MicStatus status)
        {
            if (_disposed) return;
            _micStatus = status;

            if (status.IsActive)
            {
                // Hủy popup tạm thời khi Mic lên ưu tiên cao nhất
                _popupTimer.Stop();
                _popupQueue.Clear();
                _activePopup = null;

                MicAppText.Text = $"{status.AppName} đang dùng Mic";
                MicTimerText.Text = $"{(int)status.Elapsed.TotalMinutes:00}:{status.Elapsed.Seconds:00}";
            }

            EvaluateState(animate: true);
        }

        private void OnMediaChanged(MediaState state)
        {
            if (_disposed) return;
            _mediaStatus = state;

            if (state.HasSession)
            {
                MediaTitleText.Text = string.IsNullOrWhiteSpace(state.Title) ? "Đang phát nhạc" : state.Title;
                MediaArtistText.Text = state.Artist;
                MediaCoverImage.Source = state.Thumbnail;
                MediaMiniCoverImage.Source = state.Thumbnail;
                MediaMiniPlayingDot.Fill = state.IsPlaying
                    ? new WpfSolidColorBrush(WpfColor.FromRgb(0x4A, 0xDE, 0x80))
                    : new WpfSolidColorBrush(WpfColor.FromRgb(0x9C, 0xA3, 0xAF));

                string iconKey = state.IsPlaying ? "IconPause" : "IconPlay";
                if (TryFindResource(iconKey) is Geometry geo)
                {
                    MediaPlayPauseIcon.Data = geo;
                }

                // Cập nhật marquee nếu đang ở trạng thái Media mở rộng
                if (_currentState == IslandState.Media && !_isMediaMinimized)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateMarqueeAnimation));
                }
            }
            else
            {
                _isMediaMinimized = false;
            }

            MediaStateUpdated?.Invoke(state);
            EvaluateState(animate: true);
        }

        // =====================================================================
        // MÁY TRẠNG THÁI & ANIMATION
        // =====================================================================

        private void EvaluateState(bool animate)
        {
            // Thứ tự ưu tiên: Hố đen kéo thả > Mic > Popup > Media > Idle
            IslandState nextState = IslandState.Idle;
            if (_settingsService.Current.EnableDropShelf && (_isDragHoveringIsland || _isGlobalDragNearNotch))
            {
                nextState = IslandState.BlackHole;
            }
            else if (_micStatus.IsActive)
            {
                nextState = IslandState.Mic;
            }
            else if (_activePopup != null)
            {
                nextState = IslandState.Popup;
            }
            else if (_mediaStatus.HasSession)
            {
                nextState = IslandState.Media;
            }

            IslandState prevState = _currentState;
            bool stateChanged = nextState != _currentState;
            _currentState = nextState;

            IdlePanel.Visibility = nextState == IslandState.Idle ? Visibility.Visible : Visibility.Collapsed;
            MicPanel.Visibility = nextState == IslandState.Mic ? Visibility.Visible : Visibility.Collapsed;
            PopupPanel.Visibility = nextState == IslandState.Popup ? Visibility.Visible : Visibility.Collapsed;
            MediaMiniPanel.Visibility = nextState == IslandState.Media && _isMediaMinimized ? Visibility.Visible : Visibility.Collapsed;
            MediaPanel.Visibility = nextState == IslandState.Media && !_isMediaMinimized ? Visibility.Visible : Visibility.Collapsed;

            // Hiệu ứng xuất hiện / hút xoáy biến mất cho Hố đen
            if (nextState == IslandState.BlackHole)
            {
                if (prevState != IslandState.BlackHole)
                {
                    StartBlackHoleEnterAnimation(animate);
                }
            }
            else if (prevState == IslandState.BlackHole)
            {
                StartBlackHoleExitAnimation(animate);
            }
            else if (!_isBlackHoleExiting)
            {
                BlackHolePanel.Visibility = Visibility.Collapsed;
            }

            // Dừng mọi animation phụ khi không còn ở trạng thái tương ứng
            if (nextState != IslandState.Mic)
            {
                MicDot.BeginAnimation(OpacityProperty, null);
                MicDot.Opacity = 1.0;
            }
            else if (stateChanged)
            {
                StartMicPulseAnimation();
            }

            if (nextState != IslandState.Media || _isMediaMinimized)
            {
                StopMarqueeAnimation();
            }
            else if (stateChanged)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateMarqueeAnimation));
            }

            // Nếu đang có file/chữ lưu trong hố đen -> giữ viên thuốc nhỏ gọn ở Idle để người dùng di chuột & ấn mở
            int shelfCount = _dropShelfService?.Count ?? 0;
            bool shouldHideIdle = nextState == IslandState.Idle
                && _settingsService.Current.HideIslandWhenIdle
                && shelfCount == 0
                && !ShelfPopup.IsOpen;

            if (!_isTemporarilyHidden && !_isFullscreenHidden)
            {
                Visibility = shouldHideIdle ? Visibility.Collapsed : Visibility.Visible;
                if (!shouldHideIdle)
                {
                    BringToTopMost();
                }
            }

            (double targetW, double targetH, double targetRadius) = nextState switch
            {
                IslandState.BlackHole => (252.0, 66.0, 26.0),
                IslandState.Mic => (240.0, 30.0, 15.0),
                IslandState.Popup => (295.0, 36.0, 18.0),
                IslandState.Media when _isMediaMinimized => (52.0, 24.0, 12.0),
                IslandState.Media => (342.0, 62.0, 20.0),
                _ when shelfCount > 0 => (116.0, 24.0, 12.0),
                _ => (110.0, 22.0, 11.0)
            };

            AnimatePillSize(targetW, targetH, targetRadius, animate);
        }

        private void AnimatePillSize(double width, double height, double radius, bool animate)
        {
            if (!animate || _settingsService.Current.EcoMode)
            {
                PillBorder.BeginAnimation(WidthProperty, null);
                PillBorder.BeginAnimation(HeightProperty, null);
                BeginAnimation(PillCornerRadiusProperty, null);
                PillBorder.Width = width;
                PillBorder.Height = height;
                PillCornerRadius = radius;
                return;
            }

            var dur = TimeSpan.FromMilliseconds(250);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            PillBorder.BeginAnimation(WidthProperty, new DoubleAnimation(width, dur) { EasingFunction = ease });
            PillBorder.BeginAnimation(HeightProperty, new DoubleAnimation(height, dur) { EasingFunction = ease });
            BeginAnimation(PillCornerRadiusProperty, new DoubleAnimation(radius, dur) { EasingFunction = ease });
        }

        private void StartMicPulseAnimation()
        {
            if (_settingsService.Current.EcoMode)
            {
                MicDot.BeginAnimation(OpacityProperty, null);
                MicDot.Opacity = 1.0;
                return;
            }

            var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            MicDot.BeginAnimation(OpacityProperty, pulse);
        }

        private void UpdateMarqueeAnimation()
        {
            if (_disposed || _currentState != IslandState.Media || _settingsService.Current.EcoMode)
            {
                StopMarqueeAnimation();
                return;
            }

            MediaTitleText.UpdateLayout();
            TitleViewport.UpdateLayout();

            double textWidth = MediaTitleText.ActualWidth;
            double boxWidth = TitleViewport.ActualWidth;

            if (textWidth <= boxWidth + 2 || boxWidth <= 0)
            {
                StopMarqueeAnimation();
                return;
            }

            double overflow = textWidth - boxWidth + 12;
            var marquee = new DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.2))));
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.2 + overflow / 35.0))));
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.4 + overflow / 35.0))));
            marquee.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.9 + overflow / 35.0))));

            MarqueeTransform.BeginAnimation(TranslateTransform.XProperty, marquee);
        }

        private void StopMarqueeAnimation()
        {
            MarqueeTransform.BeginAnimation(TranslateTransform.XProperty, null);
            MarqueeTransform.X = 0;
        }

        // =====================================================================
        // ẨN KHI FULLSCREEN / CHỤP MÀN HÌNH / TẠM ẨN
        // =====================================================================

        public void SetTemporaryHidden(bool hidden)
        {
            _isTemporarilyHidden = hidden;
            if (hidden)
            {
                Visibility = Visibility.Collapsed;
            }
            else if (!_isFullscreenHidden)
            {
                EvaluateState(animate: false);
                IslandSlideTransform.Y = 0;
            }
        }

        public void SetFullscreenHidden(bool hidden)
        {
            if (_isTemporarilyHidden || _isFullscreenHidden == hidden) return;
            _isFullscreenHidden = hidden;

            if (_settingsService.Current.EcoMode)
            {
                IslandSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                IslandSlideTransform.Y = 0;
                if (hidden) Visibility = Visibility.Collapsed;
                else EvaluateState(animate: false);
                return;
            }

            var ease = new QuadraticEase { EasingMode = hidden ? EasingMode.EaseIn : EasingMode.EaseOut };
            if (hidden)
            {
                var anim = new DoubleAnimation(0, -32, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease };
                anim.Completed += (_, _) =>
                {
                    if (_isFullscreenHidden)
                    {
                        Visibility = Visibility.Collapsed;
                    }
                };
                IslandSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
            }
            else
            {
                EvaluateState(animate: false);
                var anim = new DoubleAnimation(-32, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease };
                IslandSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
            }
        }

        public void HideForScreenCapture()
        {
            if (Visibility == Visibility.Visible)
            {
                Opacity = 0;
            }
        }

        public void RestoreAfterScreenCapture()
        {
            if (!_isTemporarilyHidden && !_isFullscreenHidden)
            {
                Opacity = 1;
            }
        }

        /// <summary>
        /// Đưa Dynamic Island lên lại TopMost nếu taskbar Windows vừa tự hiện lên.
        /// </summary>
        public void BringToTopMost()
        {
            if (_disposed || _hwnd == IntPtr.Zero || _isTemporarilyHidden || _isFullscreenHidden) return;
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        private void MediaToggleMinimize_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_currentState != IslandState.Media) return;
            e.Handled = true;
            _isMediaMinimized = !_isMediaMinimized;
            EvaluateState(animate: true);
            if (!_isMediaMinimized)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateMarqueeAnimation));
            }
        }

        private void StartBlackHoleEnterAnimation(bool animate)
        {
            _blackHoleExitToken++;
            _isBlackHoleExiting = false;

            BlackHolePanel.BeginAnimation(OpacityProperty, null);
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BlackHoleRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            BlackHoleRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);

            BlackHoleRotate.Angle = 0;
            BlackHolePanel.IsHitTestVisible = true;
            BlackHolePanel.Visibility = Visibility.Visible;

            if (!animate || _settingsService.Current.EcoMode)
            {
                BlackHoleScale.ScaleX = 1.0;
                BlackHoleScale.ScaleY = 1.0;
                BlackHolePanel.Opacity = 1.0;
                return;
            }

            var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = popEase });
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = popEase });
            BlackHolePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(170)));

            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2.6))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            BlackHoleRingRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        }

        private void StartBlackHoleExitAnimation(bool animate)
        {
            BlackHoleRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);

            if (!animate || _settingsService.Current.EcoMode)
            {
                _isBlackHoleExiting = false;
                BlackHolePanel.Visibility = Visibility.Collapsed;
                return;
            }

            int token = ++_blackHoleExitToken;
            _isBlackHoleExiting = true;
            BlackHolePanel.IsHitTestVisible = false;
            BlackHolePanel.Visibility = Visibility.Visible;

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(250);

            var scaleAnim = new DoubleAnimation(1.0, 0.14, dur) { EasingFunction = ease };
            var spinAnim = new DoubleAnimation(0, 210, dur) { EasingFunction = ease };
            var fadeAnim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(220));

            scaleAnim.Completed += (_, _) =>
            {
                if (_disposed || token != _blackHoleExitToken) return;
                _isBlackHoleExiting = false;
                BlackHolePanel.Visibility = Visibility.Collapsed;
                BlackHoleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                BlackHoleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                BlackHoleRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                BlackHolePanel.BeginAnimation(OpacityProperty, null);
                BlackHoleScale.ScaleX = 1.0;
                BlackHoleScale.ScaleY = 1.0;
                BlackHoleRotate.Angle = 0;
                BlackHolePanel.Opacity = 1.0;
            };

            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.14, dur) { EasingFunction = ease });
            BlackHoleRotate.BeginAnimation(RotateTransform.AngleProperty, spinAnim);
            BlackHolePanel.BeginAnimation(OpacityProperty, fadeAnim);
        }

        private void MediaPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaService != null) _ = _mediaService.PreviousAsync();
        }

        private void MediaPlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaService != null) _ = _mediaService.TogglePlayPauseAsync();
        }

        private void MediaNext_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaService != null) _ = _mediaService.NextAsync();
        }

        // =====================================================================
        // HỐ ĐEN KÉO THẢ FILE / CHỮ & KHO LƯU TRỮ TRÊN DYNAMIC ISLAND
        // =====================================================================

        private void OnDragDetectTick(object? sender, EventArgs e)
        {
            if (_disposed || _isTemporarilyHidden || _isFullscreenHidden || _isInternalDragOut) return;
            if (!_settingsService.Current.EnableDropShelf) return;

            bool leftDown = (NativeMethods.GetAsyncKeyState(0x01) & 0x8000) != 0;
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt)) return;

            if (leftDown)
            {
                if (!_wasLeftMouseDown)
                {
                    _wasLeftMouseDown = true;
                    _mouseDownOriginPx = pt;
                    _leftReleasedUtc = DateTime.MinValue;
                    _mouseDownFgHwnd = NativeMethods.GetForegroundWindow();
                    _mouseDownFgRect = default;
                    if (_mouseDownFgHwnd != IntPtr.Zero)
                    {
                        NativeMethods.GetWindowRect(_mouseDownFgHwnd, out _mouseDownFgRect);
                    }
                    return;
                }

                // 1. Chặn tuyệt đối nếu Windows đang kéo/thay đổi kích thước cửa sổ app (GUI_INMOVESIZE)
                var guiInfo = new NativeMethods.GUITHREADINFO
                {
                    cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GUITHREADINFO>()
                };
                if (NativeMethods.GetGUIThreadInfo(0, ref guiInfo) && (guiInfo.flags & NativeMethods.GUI_INMOVESIZE) != 0)
                {
                    ResetGlobalDragIfNeeded();
                    return;
                }

                // 2. Chặn nếu cửa sổ ứng dụng đang dịch chuyển vị trí (kéo titlebar Electron/Chrome/Antigravity)
                if (_mouseDownFgHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_mouseDownFgHwnd, out NativeMethods.RECT curRect))
                {
                    if (curRect.Left != _mouseDownFgRect.Left || curRect.Top != _mouseDownFgRect.Top ||
                        curRect.Right != _mouseDownFgRect.Right || curRect.Bottom != _mouseDownFgRect.Bottom)
                    {
                        ResetGlobalDragIfNeeded();
                        return;
                    }
                }

                int dx = pt.X - _mouseDownOriginPx.X;
                int dy = pt.Y - _mouseDownOriginPx.Y;
                if (dx * dx + dy * dy < 24 * 24) return;

                // 3. Ưu tiên nhận diện cửa sổ ảnh kéo file của Explorer/Shell ("SysDragImage")
                bool hasShellDragVisual = NativeMethods.FindWindow("SysDragImage", null) != IntPtr.Zero;

                NativeMethods.RECT rect = AppBarHelper.GetPrimaryMonitorRect(out double dpi);
                if (!hasShellDragVisual)
                {
                    // Nếu không phải kéo từ File Explorer/Desktop thì loại bỏ kéo từ thanh tiêu đề app (<= 58px đầu cửa sổ)
                    bool startedInTitlebar = _mouseDownFgHwnd != IntPtr.Zero
                        && _mouseDownFgRect.Width > 0
                        && _mouseDownOriginPx.Y <= _mouseDownFgRect.Top + (int)Math.Round(58 * dpi)
                        && !IsDesktopWindow(_mouseDownFgHwnd);
                    if (startedInTitlebar || dy > -18 * dpi)
                    {
                        ResetGlobalDragIfNeeded();
                        return;
                    }
                }

                int centerX = rect.Left + rect.Width / 2;
                int halfSpanPx = (int)Math.Round((hasShellDragVisual ? 320 : 190) * dpi);
                int topBandPx = rect.Top + (int)Math.Round((hasShellDragVisual ? 150 : 76) * dpi);
                bool insideTopZone = pt.X >= centerX - halfSpanPx && pt.X <= centerX + halfSpanPx && pt.Y >= rect.Top && pt.Y <= topBandPx;

                if (insideTopZone && !_isGlobalDragNearNotch)
                {
                    _isGlobalDragNearNotch = true;
                    BlackHoleTitleText.Text = "Hố đen lưu trữ";
                    BlackHoleHintText.Text = "Thả file hoặc chữ vào đây";
                    EvaluateState(animate: true);
                }
                else if (!insideTopZone && _isGlobalDragNearNotch && !_isDragHoveringIsland)
                {
                    _isGlobalDragNearNotch = false;
                    EvaluateState(animate: true);
                }
            }
            else
            {
                if (_wasLeftMouseDown)
                {
                    _wasLeftMouseDown = false;
                    _leftReleasedUtc = DateTime.UtcNow;
                }

                // Chờ nhẹ 220ms sau khi nhả chuột để không đóng trước khi sự kiện Drop của OLE kịp bắn
                if (_isGlobalDragNearNotch && !_isDragHoveringIsland &&
                    _leftReleasedUtc != DateTime.MinValue &&
                    (DateTime.UtcNow - _leftReleasedUtc).TotalMilliseconds > 220)
                {
                    _isGlobalDragNearNotch = false;
                    EvaluateState(animate: true);
                }
            }
        }

        private void ResetGlobalDragIfNeeded()
        {
            if (_isGlobalDragNearNotch && !_isDragHoveringIsland)
            {
                _isGlobalDragNearNotch = false;
                EvaluateState(animate: true);
            }
        }

        private static bool IsDesktopWindow(IntPtr hwnd)
        {
            string cls = NativeMethods.GetWindowClassName(hwnd);
            return cls is "Progman" or "WorkerW";
        }

        private void Island_DragEnter(object sender, WpfDragEventArgs e)
        {
            if (!_settingsService.Current.EnableDropShelf || _isInternalDragOut)
            {
                e.Effects = WpfDragDropEffects.None;
                e.Handled = true;
                return;
            }

            if (CanAcceptDropData(e.Data))
            {
                _isDragHoveringIsland = true;
                BlackHoleTitleText.Text = "Đang hút vào Hố đen…";
                BlackHoleHintText.Text = "Nhả chuột để lưu ngay";
                e.Effects = WpfDragDropEffects.Copy;
                EvaluateState(animate: true);
            }
            else
            {
                e.Effects = WpfDragDropEffects.None;
            }
            e.Handled = true;
        }

        private void Island_DragOver(object sender, WpfDragEventArgs e)
        {
            if (!_settingsService.Current.EnableDropShelf || _isInternalDragOut)
            {
                e.Effects = WpfDragDropEffects.None;
                e.Handled = true;
                return;
            }

            e.Effects = CanAcceptDropData(e.Data) ? WpfDragDropEffects.Copy : WpfDragDropEffects.None;
            e.Handled = true;
        }

        private void Island_DragLeave(object sender, WpfDragEventArgs e)
        {
            _isDragHoveringIsland = false;
            BlackHoleTitleText.Text = "Hố đen lưu trữ";
            BlackHoleHintText.Text = "Thả file hoặc chữ vào đây";
            EvaluateState(animate: true);
        }

        private void Island_Drop(object sender, WpfDragEventArgs e)
        {
            _isDragHoveringIsland = false;
            _isGlobalDragNearNotch = false;

            if (_dropShelfService == null || !_settingsService.Current.EnableDropShelf || _isInternalDragOut)
            {
                EvaluateState(animate: true);
                return;
            }

            try
            {
                if (e.Data.GetDataPresent(WpfDataFormats.FileDrop) &&
                    e.Data.GetData(WpfDataFormats.FileDrop) is string[] files &&
                    files.Length > 0)
                {
                    int saved = _dropShelfService.AddFiles(files);
                    if (saved > 0)
                    {
                        EnqueueNotification($"Đã lưu {saved} mục vào hố đen", NotificationKind.Success);
                    }
                }
                else if (TryExtractDroppedText(e.Data, out string? droppedText) &&
                         _dropShelfService.AddText(droppedText))
                {
                    EnqueueNotification("Đã lưu đoạn chữ vào hố đen", NotificationKind.Success);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi khi thả dữ liệu vào Hố đen.", ex);
            }
            finally
            {
                EvaluateState(animate: true);
                e.Handled = true;
            }
        }

        private static bool CanAcceptDropData(System.Windows.IDataObject? data)
        {
            if (data == null) return false;
            return data.GetDataPresent(WpfDataFormats.FileDrop)
                || data.GetDataPresent(WpfDataFormats.UnicodeText)
                || data.GetDataPresent(WpfDataFormats.Text);
        }

        private static bool TryExtractDroppedText(System.Windows.IDataObject data, out string? text)
        {
            text = null;
            if (data.GetDataPresent(WpfDataFormats.UnicodeText))
            {
                text = data.GetData(WpfDataFormats.UnicodeText) as string;
            }
            else if (data.GetDataPresent(WpfDataFormats.Text))
            {
                text = data.GetData(WpfDataFormats.Text) as string;
            }
            return !string.IsNullOrWhiteSpace(text);
        }

        private void OnShelfItemsChanged()
        {
            if (_disposed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                UpdateShelfIndicators();
                if (ShelfPopup.IsOpen)
                {
                    BindShelfItems();
                }
                EvaluateState(animate: true);
            });
        }

        private void UpdateShelfIndicators()
        {
            int count = _dropShelfService?.Count ?? 0;
            bool hasItems = count > 0 && _settingsService.Current.EnableDropShelf;
            IdleShelfBadge.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            IdleSubtleDot.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            IdleShelfCountText.Text = $"{count} mục";
            MediaShelfBtn.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        }

        private void PillBorder_MouseEnter(object sender, WpfMouseEventArgs e)
        {
            if (_currentState == IslandState.Idle && (_dropShelfService?.Count ?? 0) > 0)
            {
                IdleShelfCountText.Text = $"Mở ({_dropShelfService!.Count})";
            }
        }

        private void PillBorder_MouseLeave(object sender, WpfMouseEventArgs e)
        {
            int count = _dropShelfService?.Count ?? 0;
            IdleShelfCountText.Text = $"{count} mục";
        }

        private void PillBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_currentState != IslandState.Idle) return;
            if (!_settingsService.Current.EnableDropShelf || (_dropShelfService?.Count ?? 0) == 0) return;

            ToggleShelfPopup();
        }

        private void OpenShelfFromButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleShelfPopup();
        }

        private void ToggleShelfPopup()
        {
            if (ShelfPopup.IsOpen)
            {
                ShelfPopup.IsOpen = false;
                return;
            }
            if ((DateTime.UtcNow - _lastShelfPopupClosedUtc).TotalMilliseconds < 200) return;

            BindShelfItems();

            if (_settingsService.Current.GlassEffect == GlassEffectMode.LiquidGlass)
            {
                AppBarHelper.GetPrimaryMonitorRect(out double dpi);
                LiquidGlassRenderResult res = LiquidGlassRenderer.RenderForPopup(
                    ShelfPopup,
                    PillBorder,
                    16.0,
                    dpi,
                    WpfColor.FromRgb(0xF5, 0xF5, 0xF7));

                System.Windows.Application.Current.Resources["PopupBgBrush"] = res.BackgroundBrush;
            }

            ShelfPopup.IsOpen = true;
        }

        private void BindShelfItems()
        {
            IReadOnlyList<ShelfItem> items = _dropShelfService?.GetSnapshot() ?? Array.Empty<ShelfItem>();
            ShelfItemsControl.ItemsSource = items;
            ShelfHeaderCountText.Text = $"({items.Count})";
            ShelfEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShelfPopup_Opened(object? sender, EventArgs e)
        {
            WindowHelper.ApplyPopupGlass(ShelfPopup, _settingsService.Current.GlassEffect, WpfColor.FromRgb(0x18, 0x18, 0x1C));
        }

        private void ShelfPopup_Closed(object? sender, EventArgs e)
        {
            _lastShelfPopupClosedUtc = DateTime.UtcNow;
            ShelfItemsControl.ItemsSource = null;
            EvaluateState(animate: true);
        }

        private void ShelfItemAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not WpfButton btn || btn.Tag is not ShelfItem item) return;
            try
            {
                if (item.Kind == ShelfItemKind.Text)
                {
                    if (!string.IsNullOrEmpty(item.TextContent))
                    {
                        _clipboardService?.SuppressNext(1000);
                        WpfClipboard.SetText(item.TextContent);
                        ShelfPopup.IsOpen = false;
                        EnqueueNotification("Đã chép đoạn chữ vào Clipboard", NotificationKind.Success);
                    }
                }
                else if (File.Exists(item.PathOrSnippet) || Directory.Exists(item.PathOrSnippet))
                {
                    ShelfPopup.IsOpen = false;
                    SystemActionsHelper.LaunchUriOrExe(item.PathOrSnippet);
                }
                else
                {
                    EnqueueNotification("File không còn tồn tại", NotificationKind.Warning);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi mở/chép mục từ Hố đen.", ex);
            }
        }

        private void ShelfItemDelete_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not WpfButton btn || btn.Tag is not ShelfItem item) return;
            _dropShelfService?.RemoveItem(item.Id);
        }

        private void ShelfClearAll_Click(object sender, RoutedEventArgs e)
        {
            _dropShelfService?.ClearAll();
            ShelfPopup.IsOpen = false;
        }

        private void ShelfItemRow_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is ShelfItem item)
            {
                _shelfDragStartPt = e.GetPosition(null);
                _shelfDragCandidate = item;
            }
        }

        private void ShelfItemRow_MouseMove(object sender, WpfMouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _shelfDragStartPt == null || _shelfDragCandidate == null) return;
            if (sender is not FrameworkElement fe) return;

            WpfPoint pos = e.GetPosition(null);
            if (Math.Abs(pos.X - _shelfDragStartPt.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _shelfDragStartPt.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            ShelfItem item = _shelfDragCandidate;
            _shelfDragStartPt = null;
            _shelfDragCandidate = null;

            try
            {
                _isInternalDragOut = true;
                var data = new WpfDataObject();
                if (item.Kind == ShelfItemKind.Text && !string.IsNullOrEmpty(item.TextContent))
                {
                    data.SetData(WpfDataFormats.UnicodeText, item.TextContent);
                }
                else if (File.Exists(item.PathOrSnippet) || Directory.Exists(item.PathOrSnippet))
                {
                    var list = new StringCollection { item.PathOrSnippet };
                    data.SetFileDropList(list);
                }
                else
                {
                    return;
                }

                DragDrop.DoDragDrop(fe, data, WpfDragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi kéo mục ra khỏi Hố đen.", ex);
            }
            finally
            {
                _isInternalDragOut = false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _popupTimer.Stop();
            _dragDetectTimer?.Stop();
            _dragDetectTimer = null;

            if (_dropShelfService != null)
            {
                _dropShelfService.ItemsChanged -= OnShelfItemsChanged;
                _dropShelfService = null;
            }

            SystemEvents.PowerModeChanged -= OnPowerModeChanged;

            StopMarqueeAnimation();
            MicDot.BeginAnimation(OpacityProperty, null);
            BlackHoleRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BlackHoleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BlackHoleRotate.BeginAnimation(RotateTransform.AngleProperty, null);

            _micService?.Dispose();
            _micService = null;

            _mediaService?.Dispose();
            _mediaService = null;

            _clipboardService?.Dispose();
            _clipboardService = null;

            WindowHelper.UnregisterInternalWindow(_hwnd);
        }
    }
}
