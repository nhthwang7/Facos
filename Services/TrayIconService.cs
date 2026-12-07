using System;
using System.Drawing.Drawing2D;
using TopBar.Helpers;
using TopBar.Models;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingBrushes = System.Drawing.Brushes;
using DrawingColor = System.Drawing.Color;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingIcon = System.Drawing.Icon;
using DrawingSolidBrush = System.Drawing.SolidBrush;
using WinFormsContextMenu = System.Windows.Forms.ContextMenuStrip;
using WinFormsMenuItem = System.Windows.Forms.ToolStripMenuItem;
using WinFormsNotifyIcon = System.Windows.Forms.NotifyIcon;
using WinFormsSeparator = System.Windows.Forms.ToolStripSeparator;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý biểu tượng khay hệ thống (NotifyIcon) và menu chuột phải.
    /// Giải phóng sạch icon/menu khi thoát để không để lại icon ma dưới khay hệ thống.
    /// </summary>
    public sealed class TrayIconService : IDisposable
    {
        private readonly SettingsService _settingsService;
        private readonly WinFormsNotifyIcon _notifyIcon;
        private readonly WinFormsContextMenu _menu;
        private readonly DrawingIcon _trayIcon;

        private readonly WinFormsMenuItem _toggleTopBarItem;
        private readonly WinFormsMenuItem _enableDockItem;
        private readonly WinFormsMenuItem _replaceTaskbarItem;
        private readonly WinFormsMenuItem _hideFullscreenItem;
        private readonly WinFormsMenuItem _autostartItem;

        private readonly WinFormsMenuItem _modWeatherItem;
        private readonly WinFormsMenuItem _modTimerItem;
        private readonly WinFormsMenuItem _modWifiItem;
        private readonly WinFormsMenuItem _modBluetoothItem;
        private readonly WinFormsMenuItem _modDisplayItem;
        private readonly WinFormsMenuItem _modVolumeItem;
        private readonly WinFormsMenuItem _modBatteryItem;
        private readonly WinFormsMenuItem _modKeyboardItem;
        private readonly WinFormsMenuItem _modControlCenterItem;
        private readonly WinFormsMenuItem _modDropShelfItem;
        private readonly WinFormsMenuItem _modActiveAppItem;
        private readonly WinFormsMenuItem _modRunningAppsItem;
        private readonly WinFormsMenuItem _modBgAppsItem;
        private readonly WinFormsMenuItem _modSearchItem;
        private readonly WinFormsMenuItem _modClockItem;
        private readonly WinFormsMenuItem _modClipboardItem;
        private readonly WinFormsMenuItem _modMicItem;
        private readonly WinFormsMenuItem _modMediaItem;
        private readonly WinFormsMenuItem _modTranslateItem;
        private readonly WinFormsMenuItem _hideIslandIdleItem;
        private readonly WinFormsMenuItem _thawCollapseItem;
        private readonly WinFormsMenuItem _zenModeItem;
        private readonly WinFormsMenuItem _ecoModeItem;

        private bool _isTopBarHidden;
        private bool _disposed;

        public event Action? OpenSettingsRequested;
        public event Action? ToggleTopBarRequested;
        public event Action? DockOptionChanged;
        public event Action? RestoreTaskbarRequested;
        public event Action? FullscreenOptionChanged;
        public event Action? ModulesChanged;
        public event Action? OpenDataFolderRequested;
        public event Action? ExitRequested;

        public TrayIconService(SettingsService settingsService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));

            _trayIcon = CreateTrayIcon();
            _menu = new WinFormsContextMenu();

            var openSettingsItem = new WinFormsMenuItem("Cài đặt Facos...");
            openSettingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

            _toggleTopBarItem = new WinFormsMenuItem("Tạm ẩn Facos");
            _toggleTopBarItem.Click += (_, _) => ToggleTopBarRequested?.Invoke();

            _enableDockItem = new WinFormsMenuItem("Bật Facos Dock (macOS)") { CheckOnClick = true };
            _enableDockItem.Click += (_, _) =>
            {
                bool val = _enableDockItem.Checked;
                _settingsService.Update(s => s.EnableMacDock = val);
                DockOptionChanged?.Invoke();
            };

            _replaceTaskbarItem = new WinFormsMenuItem("Ẩn Taskbar Windows mặc định") { CheckOnClick = true };
            _replaceTaskbarItem.Click += (_, _) =>
            {
                bool val = _replaceTaskbarItem.Checked;
                _settingsService.Update(s => s.ReplaceWindowsTaskbar = val);
                DockOptionChanged?.Invoke();
            };

            var restoreTaskbarItem = new WinFormsMenuItem("Khôi phục Taskbar Windows ngay");
            restoreTaskbarItem.Click += (_, _) => RestoreTaskbarRequested?.Invoke();

            _hideFullscreenItem = new WinFormsMenuItem("Ẩn khi mở toàn màn hình") { CheckOnClick = true };
            _hideFullscreenItem.Click += (_, _) =>
            {
                bool val = _hideFullscreenItem.Checked;
                _settingsService.Update(s => s.EnableHideOnFullscreen = val);
                FullscreenOptionChanged?.Invoke();
            };

            _autostartItem = new WinFormsMenuItem("Khởi động cùng Windows") { CheckOnClick = true };
            _autostartItem.Click += (_, _) =>
            {
                AutostartHelper.SetEnabled(_autostartItem.Checked);
                _autostartItem.Checked = AutostartHelper.IsEnabled();
            };

            var modulesSubMenu = new WinFormsMenuItem("Bật/tắt module");
            _modWeatherItem = CreateModuleItem("Thời tiết", (s, v) => s.EnableWeather = v);
            _modTimerItem = CreateModuleItem("Hẹn giờ", (s, v) => s.EnableTimer = v);
            _modWifiItem = CreateModuleItem("Wi-Fi", (s, v) => s.EnableWifi = v);
            _modBluetoothItem = CreateModuleItem("Bluetooth", (s, v) => s.EnableBluetooth = v);
            _modDisplayItem = CreateModuleItem("Độ sáng & Ánh sáng đêm", (s, v) => s.EnableBrightnessNightLight = v);
            _modVolumeItem = CreateModuleItem("Âm thanh", (s, v) => s.EnableVolume = v);
            _modBatteryItem = CreateModuleItem("Pin", (s, v) => s.EnableBattery = v);
            _modKeyboardItem = CreateModuleItem("Ngôn ngữ bàn phím (VIE/ENG)", (s, v) => s.EnableKeyboardLayout = v);
            _modControlCenterItem = CreateModuleItem("Control Center", (s, v) => s.EnableControlCenter = v);
            _modDropShelfItem = CreateModuleItem("Hố đen Dynamic Island (kéo thả lưu trữ)", (s, v) => s.EnableDropShelf = v);
            _modActiveAppItem = CreateModuleItem("Tên ứng dụng đang mở (Finder)", (s, v) => s.EnableActiveAppMenu = v);
            _modRunningAppsItem = CreateModuleItem("Ứng dụng đang chạy", (s, v) => s.EnableRunningApps = v);
            _modBgAppsItem = CreateModuleItem("Ứng dụng chạy ngầm (^)", (s, v) => s.EnableBackgroundApps = v);
            _modSearchItem = CreateModuleItem("Tìm kiếm nhanh", (s, v) => s.EnableSearch = v);
            _modClockItem = CreateModuleItem("Ngày giờ", (s, v) => s.EnableClock = v);
            _modClipboardItem = CreateModuleItem("Theo dõi Clipboard (Island)", (s, v) => s.EnableClipboardMonitor = v);
            _modMicItem = CreateModuleItem("Theo dõi Micro (Island)", (s, v) => s.EnableMicMonitor = v);
            _modMediaItem = CreateModuleItem("Điều khiển Nhạc (Island)", (s, v) => s.EnableMediaMonitor = v);
            _modTranslateItem = CreateModuleItem("Dịch nhanh (Phím tắt)", (s, v) => s.EnableTranslate = v);
            _hideIslandIdleItem = CreateModuleItem("Ẩn Dynamic Island khi nghỉ", (s, v) => s.HideIslandWhenIdle = v);
            _thawCollapseItem = CreateModuleItem("Thu gọn icon phụ (Thaw)", (s, v) => s.EnableThawCollapse = v);
            _zenModeItem = CreateModuleItem("Zen Mode (Tập trung tối đa)", (s, v) => s.ZenMode = v);
            _ecoModeItem = CreateModuleItem("Chế độ siêu nhẹ (Eco Mode)", (s, v) => s.EcoMode = v);

            modulesSubMenu.DropDownItems.AddRange(new System.Windows.Forms.ToolStripItem[]
            {
                _modActiveAppItem,
                _modRunningAppsItem,
                _modBgAppsItem,
                _modSearchItem,
                new WinFormsSeparator(),
                _thawCollapseItem,
                _zenModeItem,
                new WinFormsSeparator(),
                _modWeatherItem,
                _modTimerItem,
                _modWifiItem,
                _modBluetoothItem,
                _modDisplayItem,
                _modVolumeItem,
                _modBatteryItem,
                _modKeyboardItem,
                _modControlCenterItem,
                _modClockItem,
                new WinFormsSeparator(),
                _modDropShelfItem,
                _modClipboardItem,
                _modMicItem,
                _modMediaItem,
                _hideIslandIdleItem,
                _ecoModeItem,
                new WinFormsSeparator(),
                _modTranslateItem
            });

            var openDataDirItem = new WinFormsMenuItem("Mở thư mục dữ liệu");
            openDataDirItem.Click += (_, _) => OpenDataFolderRequested?.Invoke();

            var exitItem = new WinFormsMenuItem("Thoát");
            exitItem.Click += (_, _) => ExitRequested?.Invoke();

            _menu.Items.AddRange(new System.Windows.Forms.ToolStripItem[]
            {
                openSettingsItem,
                new WinFormsSeparator(),
                _toggleTopBarItem,
                _enableDockItem,
                _replaceTaskbarItem,
                restoreTaskbarItem,
                new WinFormsSeparator(),
                _hideFullscreenItem,
                _autostartItem,
                modulesSubMenu,
                openDataDirItem,
                new WinFormsSeparator(),
                exitItem
            });

            _menu.Opening += (_, _) => SyncMenuChecks();

            _notifyIcon = new WinFormsNotifyIcon
            {
                Icon = _trayIcon,
                Text = "Facos",
                ContextMenuStrip = _menu,
                Visible = true
            };

            SyncMenuChecks();
        }

        private WinFormsMenuItem CreateModuleItem(string label, Action<AppSettings, bool> setter)
        {
            var item = new WinFormsMenuItem(label) { CheckOnClick = true };
            item.Click += (_, _) =>
            {
                bool val = item.Checked;
                _settingsService.Update(s => setter(s, val));
                ModulesChanged?.Invoke();
            };
            return item;
        }

        public void SetTopBarHiddenState(bool hidden)
        {
            _isTopBarHidden = hidden;
            _toggleTopBarItem.Text = hidden ? "Hiện Facos" : "Tạm ẩn Facos";
        }

        public void SyncMenuChecks()
        {
            AppSettings s = _settingsService.Current;
            _toggleTopBarItem.Text = _isTopBarHidden ? "Hiện Facos" : "Tạm ẩn Facos";
            _enableDockItem.Checked = s.EnableMacDock;
            _replaceTaskbarItem.Checked = s.ReplaceWindowsTaskbar;
            _hideFullscreenItem.Checked = s.EnableHideOnFullscreen;
            _autostartItem.Checked = AutostartHelper.IsEnabled();

            _modActiveAppItem.Checked = s.EnableActiveAppMenu;
            _modRunningAppsItem.Checked = s.EnableRunningApps;
            _modBgAppsItem.Checked = s.EnableBackgroundApps;
            _modSearchItem.Checked = s.EnableSearch;
            _modWeatherItem.Checked = s.EnableWeather;
            _modTimerItem.Checked = s.EnableTimer;
            _modWifiItem.Checked = s.EnableWifi;
            _modBluetoothItem.Checked = s.EnableBluetooth;
            _modDisplayItem.Checked = s.EnableBrightnessNightLight;
            _modVolumeItem.Checked = s.EnableVolume;
            _modBatteryItem.Checked = s.EnableBattery;
            _modKeyboardItem.Checked = s.EnableKeyboardLayout;
            _modControlCenterItem.Checked = s.EnableControlCenter;
            _modDropShelfItem.Checked = s.EnableDropShelf;
            _modClockItem.Checked = s.EnableClock;
            _modClipboardItem.Checked = s.EnableClipboardMonitor;
            _modMicItem.Checked = s.EnableMicMonitor;
            _modMediaItem.Checked = s.EnableMediaMonitor;
            _modTranslateItem.Checked = s.EnableTranslate;
            _hideIslandIdleItem.Checked = s.HideIslandWhenIdle;
            _thawCollapseItem.Checked = s.EnableThawCollapse;
            _zenModeItem.Checked = s.ZenMode;
            _ecoModeItem.Checked = s.EcoMode;
        }

        private static DrawingIcon CreateTrayIcon()
        {
            using var bmp = new DrawingBitmap(32, 32);
            using (DrawingGraphics g = DrawingGraphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(DrawingColor.Transparent);

                using var bgBrush = new DrawingSolidBrush(DrawingColor.FromArgb(245, 24, 24, 27));
                g.FillEllipse(bgBrush, 1, 1, 30, 30);

                g.FillRectangle(DrawingBrushes.White, 6, 8, 20, 4);
                using var pillBrush = new DrawingSolidBrush(DrawingColor.FromArgb(255, 59, 130, 246));
                g.FillRectangle(pillBrush, 10, 16, 12, 6);
            }

            IntPtr hIcon = bmp.GetHicon();
            DrawingIcon icon = (DrawingIcon)DrawingIcon.FromHandle(hIcon).Clone();
            NativeMethods.DestroyIcon(hIcon);
            return icon;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.ContextMenuStrip = null;
                _notifyIcon.Dispose();
                _menu.Dispose();
                _trayIcon.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi khi giải phóng TrayIconService.", ex);
            }
        }
    }
}
