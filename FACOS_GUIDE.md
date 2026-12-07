# Facos — Hướng dẫn nhanh cho phiên Antigravity / máy mới

Ứng dụng desktop Windows (**WPF + WinForms trên .NET 8**) mô phỏng giao diện **macOS TopBar + Dynamic Island + Hố đen lưu trữ file + Facos Dock**.

## 1. Thông tin kỹ thuật cốt lõi
- File project: `TopBar.csproj` (`AssemblyName`: `Facos`, `RootNamespace`: `TopBar`, `TargetFramework`: `net8.0-windows10.0.19041.0`)
- Dữ liệu người dùng & log runtime: `%AppData%\Facos\` (`settings.json`, `log.txt`, `taskbar_state.json`)
- Lệnh khôi phục khẩn cấp Taskbar Windows: `Facos.exe --restore`

## 2. Cấu trúc thư mục
- `Models/`:
  - `AppSettings.cs`: toàn bộ cấu hình giao diện, module, Facos Dock (`DockEdgeMode`, `DockSmartHide`, `DockAutoHide`, `AnimationRefreshRateFps` = `0` hệ thống hoặc `15/30/45/60/90/120` Hz).
  - `DockItemModel.cs`: mô hình các mục trên Dock (`PinnedApp`, `RunningApp`, `Separator`, `DownloadsStack`, `ShowDesktop`, `Trash`).
- `Services/`:
  - `SettingsService.cs`, `Logger.cs`, `TrayIconService.cs`, `WindowTrackerService.cs`, `FullscreenDetectorService.cs`, `DockService.cs`, `TaskbarManagerService.cs`, và các service hệ thống (Wi-Fi, Bluetooth, Audio, Battery, Weather, Clock, Timer, Search, Translate/OCR, Mic/Media/Clipboard).
- `Helpers/`:
  - `NativeMethods.cs`, `AppBarHelper.cs`, `WindowHelper.cs`, `SystemActionsHelper.cs`, `ShellIconHelper.cs`, `LiquidGlassRenderer.cs`, `AutostartHelper.cs`, `ClickEffectBehavior.cs`, `ScreenCaptureHelper.cs`, `InputHelper.cs`.
- `Views/`:
  - `BarWindow.xaml(.cs)`: thanh TopBar kiểu macOS + Control Center + Thaw collapse / Zen Mode + hook đóng/mở Popup (`ShouldSkipReopen`, `WH_MOUSE_LL`).
  - `IslandWindow.xaml(.cs)`: Dynamic Island + Media + Hố đen kéo thả lưu trữ file.
  - `DockWindow.xaml(.cs)`: Facos Dock kiểu macOS (Wave Magnification theo tọa độ tĩnh `RestCenterAxis`, hỗ trợ `Bottom/Left/Right`, `DockSmartHide` thu gọn về ô vuông nhỏ bấm mở lại, Downloads Stack, Thùng rác live).
  - `SettingsWindow.xaml(.cs)`: cửa sổ cài đặt (Chung, Giao diện, Dock (macOS), Control Center, Dịch & Hệ thống).
- `Resources/Styles.xaml`: style dùng chung (`MacToggleSwitch`, `DarkComboBox`, icon vector).

## 3. Quy ước khi code tiếp
- Giữ ngôn ngữ UI và comment bằng **tiếng Việt**.
- Project bật đồng thời `UseWPF` và `UseWindowsForms`, nên các lớp dùng chung (`Color`, `Brush`, `Button`, `Image`, `Point`, `ContextMenu`, `MenuItem`, `Application`, `MouseEventArgs`) cần đặt `using` alias rõ ràng (`WpfColor`, `WpfBrush`, `WpfButton`...).
- Chỉ mở rộng `TrayIconService` / `SettingsWindow` khi thêm module mới, giữ RAM gọn (tránh render/capture nền liên tục khi không cần thiết hoặc khi bật `EcoMode`).

## 4. Lệnh build & xuất `Facos.exe`
```powershell
dotnet publish TopBar.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish\Facos
```
*(Nếu môi trường bị chặn cấu hình NuGet global, thêm cờ `--no-restore` sau khi đã restore trước đó.)*
