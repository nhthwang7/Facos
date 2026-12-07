using System;
using System.Windows;
using System.Windows.Input;
using TopBar.Helpers;
using TopBar.Models;
using TopBar.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfRadioButton = System.Windows.Controls.RadioButton;

namespace TopBar.Views
{
    public sealed class ComboChoice<T>
    {
        public T Value { get; init; } = default!;
        public string Label { get; init; } = string.Empty;

        public override string ToString() => Label;
    }

    public partial class SettingsWindow : Window
    {
        private readonly SettingsService _settingsService;
        private readonly Action _onAppearanceOrGeneralChanged;
        private readonly Action _onModulesChanged;
        private readonly Action _onTranslateChanged;
        private readonly Action? _onDockChanged;
        private readonly Action? _onRestoreTaskbarNow;

        private IntPtr _hwnd;
        private bool _isLoading;

        private static readonly int[] RefreshRateOptions = { 15, 30, 45, 60, 90, 120, 0 };

        public SettingsWindow(
            SettingsService settingsService,
            Action onAppearanceOrGeneralChanged,
            Action onModulesChanged,
            Action onTranslateChanged,
            Action? onDockChanged = null,
            Action? onRestoreTaskbarNow = null,
            int initialTabIndex = 0)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _onAppearanceOrGeneralChanged = onAppearanceOrGeneralChanged;
            _onModulesChanged = onModulesChanged;
            _onTranslateChanged = onTranslateChanged;
            _onDockChanged = onDockChanged;
            _onRestoreTaskbarNow = onRestoreTaskbarNow;
            _isLoading = true;

            InitializeComponent();

            SourceInitialized += (_, _) =>
            {
                _hwnd = WindowHelper.ConfigureToolWindow(this);
                WindowHelper.ApplyNativeDarkRoundedWindow(this);
            };
            Loaded += (_, _) =>
            {
                LoadFromSettings();
                SelectTab(initialTabIndex);
            };
            Closed += (_, _) => WindowHelper.UnregisterInternalWindow(_hwnd);
        }

        public void SelectTab(int tabIndex)
        {
            switch (tabIndex)
            {
                case 1: TabAppearanceBtn.IsChecked = true; break;
                case 2: TabDockBtn.IsChecked = true; break;
                case 3: TabModulesBtn.IsChecked = true; break;
                case 4: TabTranslateBtn.IsChecked = true; break;
                default: TabGeneralBtn.IsChecked = true; break;
            }
        }

        private void LoadFromSettings()
        {
            _isLoading = true;
            try
            {
                AppSettings s = _settingsService.Current;

                // Đồng bộ 4 thẻ Theme có sẵn (Tối / Sáng / Liquid Glass / Kính mờ)
                if (s.GlassEffect == GlassEffectMode.LiquidGlass)
                {
                    ThemeCardLiquid.IsChecked = true;
                }
                else if (s.BarTheme == BarThemeMode.Light)
                {
                    ThemeCardLight.IsChecked = true;
                }
                else if (s.GlassEffect == GlassEffectMode.Blur)
                {
                    ThemeCardBlur.IsChecked = true;
                }
                else
                {
                    ThemeCardDark.IsChecked = true;
                }

                CmbBarGeometry.ItemsSource = new[]
                {
                    new ComboChoice<BarGeometryMode> { Value = BarGeometryMode.Docked, Label = "Bám sát mép trên" },
                    new ComboChoice<BarGeometryMode> { Value = BarGeometryMode.Floating, Label = "Nổi bo góc kiểu macOS" }
                };
                CmbBarGeometry.SelectedValuePath = "Value";
                CmbBarGeometry.SelectedValue = s.BarGeometry;

                CmbBarBorder.ItemsSource = new[]
                {
                    new ComboChoice<BarBorderMode> { Value = BarBorderMode.None, Label = "Không viền" },
                    new ComboChoice<BarBorderMode> { Value = BarBorderMode.Hairline, Label = "Viền mảnh tinh tế" },
                    new ComboChoice<BarBorderMode> { Value = BarBorderMode.LiquidRim, Label = "Viền kính 3D tán xạ" },
                    new ComboChoice<BarBorderMode> { Value = BarBorderMode.AccentGlow, Label = "Viền màu nhấn (Accent)" }
                };
                CmbBarBorder.SelectedValuePath = "Value";
                CmbBarBorder.SelectedValue = s.BarBorder == BarBorderMode.Custom ? BarBorderMode.AccentGlow : s.BarBorder;

                CmbBarSpacing.ItemsSource = new[]
                {
                    new ComboChoice<BarSpacingMode> { Value = BarSpacingMode.Compact, Label = "Gọn (Compact)" },
                    new ComboChoice<BarSpacingMode> { Value = BarSpacingMode.Normal, Label = "Tiêu chuẩn" },
                    new ComboChoice<BarSpacingMode> { Value = BarSpacingMode.Relaxed, Label = "Thoáng (Relaxed)" }
                };
                CmbBarSpacing.SelectedValuePath = "Value";
                CmbBarSpacing.SelectedValue = s.BarSpacing;

                CmbIslandTheme.ItemsSource = new[]
                {
                    new ComboChoice<IslandThemeMode> { Value = IslandThemeMode.ClassicBlack, Label = "Đen cổ điển (Apple Island)" },
                    new ComboChoice<IslandThemeMode> { Value = IslandThemeMode.Glass, Label = "Kính lỏng (Apple Glass)" },
                    new ComboChoice<IslandThemeMode> { Value = IslandThemeMode.Accent, Label = "Theo màu nhấn (Accent)" }
                };
                CmbIslandTheme.SelectedValuePath = "Value";
                CmbIslandTheme.SelectedValue = s.IslandTheme;

                CmbClickEffect.ItemsSource = new[]
                {
                    new ComboChoice<ClickEffectMode> { Value = ClickEffectMode.ScaleBounce, Label = "Nảy nhẹ (Scale bounce)" },
                    new ComboChoice<ClickEffectMode> { Value = ClickEffectMode.Glow, Label = "Tỏa sáng (Glow)" },
                    new ComboChoice<ClickEffectMode> { Value = ClickEffectMode.Ripple, Label = "Sóng nhấn (Ripple)" },
                    new ComboChoice<ClickEffectMode> { Value = ClickEffectMode.Standard, Label = "Tiêu chuẩn" }
                };
                CmbClickEffect.SelectedValuePath = "Value";
                CmbClickEffect.SelectedValue = s.ClickEffect;

                ChkAutostart.IsChecked = AutostartHelper.IsEnabled();
                ChkHideFullscreen.IsChecked = s.EnableHideOnFullscreen;
                ChkHideIslandIdle.IsChecked = s.HideIslandWhenIdle;
                ChkThawCollapse.IsChecked = s.EnableThawCollapse;
                ChkThawHoverScroll.IsChecked = s.ThawRevealOnHoverOrScroll;
                ChkZenMode.IsChecked = s.ZenMode;
                ChkEcoMode.IsChecked = s.EcoMode;

                BarHeightSlider.Value = Math.Clamp(s.BarHeight, 26, 38);
                BarHeightValueText.Text = $"{(int)BarHeightSlider.Value} px";

                CmbDockEdge.ItemsSource = new[]
                {
                    new ComboChoice<DockEdgeMode> { Value = DockEdgeMode.Bottom, Label = "Cạnh dưới (Đáy màn hình)" },
                    new ComboChoice<DockEdgeMode> { Value = DockEdgeMode.Left, Label = "Cạnh trái" },
                    new ComboChoice<DockEdgeMode> { Value = DockEdgeMode.Right, Label = "Cạnh phải" }
                };
                CmbDockEdge.SelectedValuePath = "Value";
                CmbDockEdge.SelectedValue = s.DockEdge;

                ChkEnableMacDock.IsChecked = s.EnableMacDock;
                ChkReplaceWindowsTaskbar.IsChecked = s.ReplaceWindowsTaskbar;
                ChkDockSmartHide.IsChecked = s.DockSmartHide;
                ChkDockAutoHide.IsChecked = s.DockAutoHide;
                ChkDockShowRunningApps.IsChecked = s.DockShowRunningApps;
                ChkDockShowDownloadsStack.IsChecked = s.DockShowDownloadsStack;
                ChkDockShowTrash.IsChecked = s.DockShowTrash;

                DockIconSizeSlider.Value = Math.Clamp(s.DockIconSize, 36, 64);
                DockIconSizeValueText.Text = $"{(int)DockIconSizeSlider.Value} px";

                DockMagSlider.Value = Math.Clamp(s.DockMagnification, 1.0, 1.75);
                DockMagValueText.Text = $"{DockMagSlider.Value:0.00}x";

                int fpsIdx = Array.IndexOf(RefreshRateOptions, s.AnimationRefreshRateFps);
                if (fpsIdx < 0) fpsIdx = RefreshRateOptions.Length - 1;
                RefreshRateSlider.Value = fpsIdx;
                RefreshRateValueText.Text = FormatRefreshRateLabel(RefreshRateOptions[fpsIdx]);

                ChkModActiveApp.IsChecked = s.EnableActiveAppMenu;
                ChkModRunningApps.IsChecked = s.EnableRunningApps;
                ChkModBgApps.IsChecked = s.EnableBackgroundApps;
                ChkModSearch.IsChecked = s.EnableSearch;
                ChkModControlCenter.IsChecked = s.EnableControlCenter;
                ChkModWeather.IsChecked = s.EnableWeather;
                ChkModTimer.IsChecked = s.EnableTimer;
                ChkModWifi.IsChecked = s.EnableWifi;
                ChkModBluetooth.IsChecked = s.EnableBluetooth;
                ChkModBrightness.IsChecked = s.EnableBrightnessNightLight;
                ChkModVolume.IsChecked = s.EnableVolume;
                ChkModBattery.IsChecked = s.EnableBattery;
                ChkModKeyboard.IsChecked = s.EnableKeyboardLayout;
                ChkModClock.IsChecked = s.EnableClock;
                ChkModDropShelf.IsChecked = s.EnableDropShelf;
                ChkModMic.IsChecked = s.EnableMicMonitor;
                ChkModMedia.IsChecked = s.EnableMediaMonitor;
                ChkModClipboard.IsChecked = s.EnableClipboardMonitor;
                ChkModTranslate.IsChecked = s.EnableTranslate;

                TxtSelHotkey.Text = s.SelectionTranslateHotkey;
                TxtScreenHotkey.Text = s.ScreenTranslateHotkey;
                TxtTargetLang.Text = s.TargetLanguage;
                TxtOcrLang.Text = s.OcrLanguage;
                TxtDeepLKey.Text = s.DeepLApiKey ?? string.Empty;
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void TabChanged(object sender, RoutedEventArgs e)
        {
            if (PanelGeneral == null) return;

            PanelGeneral.Visibility = TabGeneralBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelAppearance.Visibility = TabAppearanceBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelDock.Visibility = TabDockBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelModules.Visibility = TabModulesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelTranslate.Visibility = TabTranslateBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            PageHeaderText.Text = TabGeneralBtn.IsChecked == true ? "Cài đặt chung"
                : TabAppearanceBtn.IsChecked == true ? "Giao diện TopBar"
                : TabDockBtn.IsChecked == true ? "Facos Dock & Taskbar"
                : TabModulesBtn.IsChecked == true ? "Control Center & Module"
                : "Dịch & Hệ thống";
        }

        private void DockOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;

            _settingsService.Update(s =>
            {
                s.EnableMacDock = ChkEnableMacDock.IsChecked == true;
                s.ReplaceWindowsTaskbar = ChkReplaceWindowsTaskbar.IsChecked == true;
                s.DockSmartHide = ChkDockSmartHide.IsChecked == true;
                s.DockAutoHide = ChkDockAutoHide.IsChecked == true;
                s.DockShowRunningApps = ChkDockShowRunningApps.IsChecked == true;
                s.DockShowDownloadsStack = ChkDockShowDownloadsStack.IsChecked == true;
                s.DockShowTrash = ChkDockShowTrash.IsChecked == true;
            });

            _onDockChanged?.Invoke();
        }

        private void DockCombo_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;

            if (CmbDockEdge.SelectedValue is DockEdgeMode edge)
            {
                _settingsService.Update(s => s.DockEdge = edge);
                _onDockChanged?.Invoke();
            }
        }

        private void DockIconSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || _settingsService == null || DockIconSizeValueText == null) return;
            int sz = (int)Math.Round(e.NewValue);
            DockIconSizeValueText.Text = $"{sz} px";
            _settingsService.Update(s => s.DockIconSize = sz);
            _onDockChanged?.Invoke();
        }

        private void DockMagSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || _settingsService == null || DockMagValueText == null) return;
            double mag = Math.Round(e.NewValue, 2);
            DockMagValueText.Text = $"{mag:0.00}x";
            _settingsService.Update(s => s.DockMagnification = mag);
            _onDockChanged?.Invoke();
        }

        private void RefreshRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || _settingsService == null || RefreshRateValueText == null) return;
            int idx = Math.Clamp((int)Math.Round(e.NewValue), 0, RefreshRateOptions.Length - 1);
            int fps = RefreshRateOptions[idx];
            RefreshRateValueText.Text = FormatRefreshRateLabel(fps);
            _settingsService.Update(s => s.AnimationRefreshRateFps = fps);
            _onDockChanged?.Invoke();
        }

        private void RefreshRateLabel_Click(object sender, RoutedEventArgs e)
        {
            if (sender is WpfButton btn && int.TryParse(btn.Tag?.ToString(), out int idx))
            {
                RefreshRateSlider.Value = Math.Clamp(idx, 0, RefreshRateOptions.Length - 1);
            }
        }

        private static string FormatRefreshRateLabel(int fps) => fps <= 0 ? "Theo hệ thống" : $"{fps} Hz";

        private void RestoreTaskbarBtn_Click(object sender, RoutedEventArgs e)
        {
            _isLoading = true;
            ChkReplaceWindowsTaskbar.IsChecked = false;
            _isLoading = false;

            _settingsService.Update(s => s.ReplaceWindowsTaskbar = false);
            _onRestoreTaskbarNow?.Invoke();
            _onDockChanged?.Invoke();
        }

        private void GeneralOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;

            AutostartHelper.SetEnabled(ChkAutostart.IsChecked == true);
            bool eco = ChkEcoMode.IsChecked == true;
            _settingsService.Update(s =>
            {
                s.EnableHideOnFullscreen = ChkHideFullscreen.IsChecked == true;
                s.HideIslandWhenIdle = ChkHideIslandIdle.IsChecked == true;
                s.EnableThawCollapse = ChkThawCollapse.IsChecked == true;
                s.ThawRevealOnHoverOrScroll = ChkThawHoverScroll.IsChecked == true;
                s.ZenMode = ChkZenMode.IsChecked == true;
                s.EcoMode = eco;
                if (eco)
                {
                    s.GlassEffect = GlassEffectMode.Simple;
                    s.ClickEffect = ClickEffectMode.Standard;
                }
            });

            if (eco) LoadFromSettings();
            _onAppearanceOrGeneralChanged();
        }

        private void ThemeCard_Checked(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;
            if (sender is not WpfRadioButton rb || rb.Tag is not string themeTag) return;

            _settingsService.Update(s =>
            {
                switch (themeTag)
                {
                    case "Dark":
                        s.EcoMode = false;
                        s.BarTheme = BarThemeMode.Dark;
                        s.PanelTheme = PanelThemeMode.Dark;
                        s.GlassEffect = GlassEffectMode.Simple;
                        s.BarBorder = BarBorderMode.Hairline;
                        s.IslandTheme = IslandThemeMode.ClassicBlack;
                        break;
                    case "Light":
                        s.EcoMode = false;
                        s.BarTheme = BarThemeMode.Light;
                        s.PanelTheme = PanelThemeMode.Light;
                        s.GlassEffect = GlassEffectMode.Blur;
                        s.BarBorder = BarBorderMode.Hairline;
                        s.IslandTheme = IslandThemeMode.ClassicBlack;
                        break;
                    case "LiquidGlass":
                        s.EcoMode = false;
                        s.BarTheme = BarThemeMode.Transparent;
                        s.PanelTheme = PanelThemeMode.FollowBar;
                        s.GlassEffect = GlassEffectMode.LiquidGlass;
                        s.BarBorder = BarBorderMode.LiquidRim;
                        s.IslandTheme = IslandThemeMode.Glass;
                        break;
                    case "Blur":
                        s.EcoMode = false;
                        s.BarTheme = BarThemeMode.Dark;
                        s.PanelTheme = PanelThemeMode.Dark;
                        s.GlassEffect = GlassEffectMode.Blur;
                        s.BarBorder = BarBorderMode.Hairline;
                        s.IslandTheme = IslandThemeMode.ClassicBlack;
                        break;
                }
            });

            LoadFromSettings();
            _onAppearanceOrGeneralChanged();
        }

        private void Appearance_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;

            _settingsService.Update(s =>
            {
                if (CmbBarGeometry.SelectedValue is BarGeometryMode bg) s.BarGeometry = bg;
                if (CmbBarBorder.SelectedValue is BarBorderMode bb) s.BarBorder = bb;
                if (CmbBarSpacing.SelectedValue is BarSpacingMode bs) s.BarSpacing = bs;
                if (CmbIslandTheme.SelectedValue is IslandThemeMode it) s.IslandTheme = it;
                if (CmbClickEffect.SelectedValue is ClickEffectMode cm) s.ClickEffect = cm;
            });

            _onAppearanceOrGeneralChanged();
        }

        private void BarHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isLoading || _settingsService == null || BarHeightValueText == null) return;
            int h = (int)Math.Round(e.NewValue);
            BarHeightValueText.Text = $"{h} px";
            _settingsService.Update(s => s.BarHeight = h);
            _onAppearanceOrGeneralChanged();
        }

        private void AccentSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not WpfButton btn || btn.Tag is not string hex) return;
            _settingsService.Update(s => s.CustomAccentColorHex = hex);
            _onAppearanceOrGeneralChanged();
        }

        private void ModuleOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _settingsService == null) return;

            _settingsService.Update(s =>
            {
                s.EnableActiveAppMenu = ChkModActiveApp.IsChecked == true;
                s.EnableRunningApps = ChkModRunningApps.IsChecked == true;
                s.EnableBackgroundApps = ChkModBgApps.IsChecked == true;
                s.EnableSearch = ChkModSearch.IsChecked == true;
                s.EnableControlCenter = ChkModControlCenter.IsChecked == true;
                s.EnableWeather = ChkModWeather.IsChecked == true;
                s.EnableTimer = ChkModTimer.IsChecked == true;
                s.EnableWifi = ChkModWifi.IsChecked == true;
                s.EnableBluetooth = ChkModBluetooth.IsChecked == true;
                s.EnableBrightnessNightLight = ChkModBrightness.IsChecked == true;
                s.EnableVolume = ChkModVolume.IsChecked == true;
                s.EnableBattery = ChkModBattery.IsChecked == true;
                s.EnableKeyboardLayout = ChkModKeyboard.IsChecked == true;
                s.EnableClock = ChkModClock.IsChecked == true;
                s.EnableDropShelf = ChkModDropShelf.IsChecked == true;
                s.EnableMicMonitor = ChkModMic.IsChecked == true;
                s.EnableMediaMonitor = ChkModMedia.IsChecked == true;
                s.EnableClipboardMonitor = ChkModClipboard.IsChecked == true;
                s.EnableTranslate = ChkModTranslate.IsChecked == true;
            });

            _onModulesChanged();
        }

        private void SaveTranslateSettings_Click(object sender, RoutedEventArgs e)
        {
            _settingsService.Update(s =>
            {
                s.SelectionTranslateHotkey = TxtSelHotkey.Text.Trim();
                s.ScreenTranslateHotkey = TxtScreenHotkey.Text.Trim();
                s.TargetLanguage = TxtTargetLang.Text.Trim();
                s.OcrLanguage = TxtOcrLang.Text.Trim();
                s.DeepLApiKey = string.IsNullOrWhiteSpace(TxtDeepLKey.Text) ? null : TxtDeepLKey.Text.Trim();
            });
            _settingsService.SaveImmediate();
            _onTranslateChanged();
        }

        private void ResetDefaults_Click(object sender, RoutedEventArgs e)
        {
            var d = new AppSettings();
            _settingsService.Update(s =>
            {
                s.BarTheme = d.BarTheme;
                s.PanelTheme = d.PanelTheme;
                s.GlassEffect = d.GlassEffect;
                s.BarGeometry = d.BarGeometry;
                s.BarBorder = d.BarBorder;
                s.BarSpacing = d.BarSpacing;
                s.EnableThawCollapse = d.EnableThawCollapse;
                s.ThawRevealOnHoverOrScroll = d.ThawRevealOnHoverOrScroll;
                s.ZenMode = d.ZenMode;
                s.CustomBarBorderColorHex = d.CustomBarBorderColorHex;
                s.CustomAccentColorHex = d.CustomAccentColorHex;
                s.BarHeight = d.BarHeight;
                s.IslandTheme = d.IslandTheme;
                s.ClickEffect = d.ClickEffect;
                s.EcoMode = d.EcoMode;
                s.HideIslandWhenIdle = d.HideIslandWhenIdle;
                s.EnableHideOnFullscreen = d.EnableHideOnFullscreen;
                s.EnableControlCenter = d.EnableControlCenter;
                s.EnableDropShelf = d.EnableDropShelf;
                s.EnableMacDock = d.EnableMacDock;
                s.ReplaceWindowsTaskbar = d.ReplaceWindowsTaskbar;
                s.DockAutoHide = d.DockAutoHide;
                s.DockEdge = d.DockEdge;
                s.DockIconSize = d.DockIconSize;
                s.DockMagnification = d.DockMagnification;
            });
            LoadFromSettings();
            _onAppearanceOrGeneralChanged();
            _onModulesChanged();
            _onDockChanged?.Invoke();
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
        {
            SystemActionsHelper.LaunchUriOrExe("explorer.exe", $"\"{Logger.DataDirectory}\"");
        }

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private void CloseDot_Click(object sender, MouseButtonEventArgs e) => Close();
        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
        }
    }
}
