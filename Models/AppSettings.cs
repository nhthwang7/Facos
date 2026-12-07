using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TopBar.Models
{
    /// <summary>
    /// Chủ đề màu sắc cho thanh TopBar.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BarThemeMode
    {
        Transparent,
        Dark,
        Light,
        Red,
        Blue,
        Midnight,
        Purple,
        Custom
    }

    /// <summary>
    /// Màu sắc cho các bảng mở rộng (Popup/Menu).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PanelThemeMode
    {
        FollowBar,
        Dark,
        Light,
        Red,
        Blue,
        Midnight,
        Purple,
        Custom
    }

    /// <summary>
    /// Hiệu ứng nền: Đơn giản (màu thường) / Mờ (Acrylic) / Kính lỏng (TopBar trong suốt, bảng mở rộng kính lỏng 3D).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum GlassEffectMode
    {
        Simple,
        Blur,
        LiquidGlass
    }

    /// <summary>
    /// Kiểu dáng khung thanh TopBar.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BarGeometryMode
    {
        Docked,
        Floating
    }

    /// <summary>
    /// Kiểu viền cho thanh TopBar.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BarBorderMode
    {
        None,
        Hairline,
        LiquidRim,
        AccentGlow,
        Custom
    }

    /// <summary>
    /// Khoảng cách giữa các icon trên thanh TopBar (lấy cảm hứng từ Thaw).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BarSpacingMode
    {
        Compact,
        Normal,
        Relaxed
    }

    /// <summary>
    /// Vị trí cạnh màn hình cho Facos Dock (lấy cảm hứng từ OpenTaskbar).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DockEdgeMode
    {
        Bottom,
        Left,
        Right
    }

    /// <summary>
    /// Chủ đề hiển thị cho Dynamic Island.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum IslandThemeMode
    {
        ClassicBlack,
        Glass,
        Accent
    }

    /// <summary>
    /// Hiệu ứng phản hồi khi nhấn vào nút trên thanh TopBar.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ClickEffectMode
    {
        Standard,
        ScaleBounce,
        Glow,
        Ripple
    }

    /// <summary>
    /// Toàn bộ cấu hình của ứng dụng TopBar, lưu tại %AppData%\TopBar\settings.json.
    /// </summary>
    public sealed class AppSettings
    {
        public int Version { get; set; } = 4;

        // --- Bật/tắt các module ---
        public bool EnableActiveAppMenu { get; set; } = true;
        public bool EnableWeather { get; set; } = true;
        public bool EnableVolume { get; set; } = true;
        public bool EnableBattery { get; set; } = true;
        public bool EnableKeyboardLayout { get; set; } = true;
        public bool EnableRunningApps { get; set; } = true;
        public bool EnableBackgroundApps { get; set; } = true;
        public bool EnableSearch { get; set; } = true;
        public bool EnableTimer { get; set; } = true;
        public bool EnableWifi { get; set; } = true;
        public bool EnableBluetooth { get; set; } = true;
        public bool EnableBrightnessNightLight { get; set; } = true;
        public bool EnableControlCenter { get; set; } = true;
        public bool EnableClock { get; set; } = true;
        public bool EnableClipboardMonitor { get; set; } = true;
        public bool EnableMicMonitor { get; set; } = true;
        public bool EnableMediaMonitor { get; set; } = true;
        public bool EnableDropShelf { get; set; } = true;
        public bool EnableTranslate { get; set; } = true;

        // --- Facos Dock (kiểu macOS / OpenTaskbar) ---
        public bool EnableMacDock { get; set; } = true;
        public bool ReplaceWindowsTaskbar { get; set; } = true;
        public bool DockSmartHide { get; set; } = true;
        public bool DockAutoHide { get; set; } = false;
        public bool DockShowRunningApps { get; set; } = true;
        public bool DockShowDownloadsStack { get; set; } = true;
        public bool DockShowTrash { get; set; } = true;
        public DockEdgeMode DockEdge { get; set; } = DockEdgeMode.Bottom;
        public int DockIconSize { get; set; } = 46;
        public double DockMagnification { get; set; } = 1.45;
        public int AnimationRefreshRateFps { get; set; } = 0; // 0 = Theo hệ thống, hoặc 15/30/45/60/90/120 Hz
        public List<string> DockPinnedPaths { get; set; } = new List<string>();

        // --- Hành vi & hiển thị ---
        public bool HideIslandWhenIdle { get; set; } = true;
        public bool EnableHideOnFullscreen { get; set; } = true;
        public bool EnableThawCollapse { get; set; } = false;
        public bool ThawRevealOnHoverOrScroll { get; set; } = true;
        public bool ZenMode { get; set; } = false;
        public bool EcoMode { get; set; } = false;

        // --- Giao diện, Màu sắc, Viền, Kính & Hiệu ứng ---
        public BarGeometryMode BarGeometry { get; set; } = BarGeometryMode.Docked;
        public BarBorderMode BarBorder { get; set; } = BarBorderMode.Hairline;
        public BarSpacingMode BarSpacing { get; set; } = BarSpacingMode.Normal;
        public int BarHeight { get; set; } = 30;
        public BarThemeMode BarTheme { get; set; } = BarThemeMode.Transparent;
        public PanelThemeMode PanelTheme { get; set; } = PanelThemeMode.FollowBar;
        public GlassEffectMode GlassEffect { get; set; } = GlassEffectMode.LiquidGlass;
        public IslandThemeMode IslandTheme { get; set; } = IslandThemeMode.ClassicBlack;
        public ClickEffectMode ClickEffect { get; set; } = ClickEffectMode.ScaleBounce;

        public string CustomBarColorHex { get; set; } = "#B8121014";
        public string CustomPanelColorHex { get; set; } = "#B818181C";
        public string CustomTextColorHex { get; set; } = "#F5F5F7";
        public string CustomAccentColorHex { get; set; } = "#3B82F6";
        public string CustomBarBorderColorHex { get; set; } = "#66FFFFFF";

        // --- Thời tiết ---
        public string? WeatherCity { get; set; }
        public double? WeatherLatitude { get; set; }
        public double? WeatherLongitude { get; set; }

        // --- Phím tắt ---
        public string SelectionTranslateHotkey { get; set; } = "Ctrl+Alt+T";
        public string ScreenTranslateHotkey { get; set; } = "Ctrl+Alt+M";

        // --- Dịch & OCR ---
        public string TargetLanguage { get; set; } = "vi";
        public string SecondaryLanguage { get; set; } = "en";
        public string OcrLanguage { get; set; } = "en-US";
        public string? DeepLApiKey { get; set; }
    }
}
