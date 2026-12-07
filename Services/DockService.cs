using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using TopBar.Helpers;
using TopBar.Models;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý dữ liệu hiển thị cho Facos Dock:
    /// - Ứng dụng ghim (lưu trong AppSettings.DockPinnedPaths, tự khởi tạo mặc định hợp lý).
    /// - Hợp nhất danh sách app đang chạy theo từng nhóm ứng dụng.
    /// - Thùng rác (icon đầy/trống), Downloads Stack và nút Show Desktop.
    /// </summary>
    public sealed class DockService
    {
        private readonly SettingsService _settingsService;
        private BitmapSource? _downloadsIconCache;

        public DockService(SettingsService settingsService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            EnsureDefaultPinsIfEmpty();
        }

        public void EnsureDefaultPinsIfEmpty()
        {
            if (_settingsService.Current.DockPinnedPaths.Count > 0) return;

            var candidates = new List<string>();
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            void TryAdd(params string[] paths)
            {
                foreach (string p in paths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    {
                        candidates.Add(p);
                        return;
                    }
                }
            }

            TryAdd(Path.Combine(winDir, "explorer.exe"));
            TryAdd(
                Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(pf, "Mozilla Firefox", "firefox.exe"));
            TryAdd(
                Path.Combine(localApp, "Microsoft", "WindowsApps", "wt.exe"),
                Path.Combine(winDir, "System32", "cmd.exe"));
            TryAdd(Path.Combine(winDir, "System32", "notepad.exe"));
            TryAdd(Path.Combine(winDir, "System32", "calc.exe"));

            if (candidates.Count > 0)
            {
                _settingsService.Update(s => s.DockPinnedPaths = candidates);
            }
        }

        public bool IsPinned(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            return _settingsService.Current.DockPinnedPaths.Any(p => p.Equals(exePath, StringComparison.OrdinalIgnoreCase));
        }

        public void TogglePin(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            _settingsService.Update(s =>
            {
                int idx = s.DockPinnedPaths.FindIndex(p => p.Equals(exePath, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) s.DockPinnedPaths.RemoveAt(idx);
                else s.DockPinnedPaths.Add(exePath);
            });
        }

        public List<DockItemModel> BuildDockItems(IReadOnlyList<RunningAppGroup>? runningGroups, double dpiScale)
        {
            AppSettings s = _settingsService.Current;
            var result = new List<DockItemModel>();
            var matchedRunningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Các ứng dụng đã ghim trên Dock
            foreach (string pinPath in s.DockPinnedPaths)
            {
                if (string.IsNullOrWhiteSpace(pinPath) || !File.Exists(pinPath)) continue;

                string fileNameNoExt = Path.GetFileNameWithoutExtension(pinPath);
                RunningAppGroup? running = runningGroups?.FirstOrDefault(g =>
                    (!string.IsNullOrEmpty(g.ExePath) && g.ExePath.Equals(pinPath, StringComparison.OrdinalIgnoreCase)) ||
                    g.GroupKey.Equals(fileNameNoExt, StringComparison.OrdinalIgnoreCase));

                if (running != null)
                {
                    matchedRunningKeys.Add(running.GroupKey);
                }

                IntPtr hwnd = running?.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                BitmapSource? icon = ShellIconHelper.GetAppIcon(running?.AppUserModelId, pinPath, dpiScale, hwnd, desiredPixelSize: 64);

                result.Add(new DockItemModel
                {
                    Id = $"pin:{pinPath}",
                    Kind = DockItemKind.PinnedApp,
                    Title = running?.DisplayName ?? FormatFriendlyName(fileNameNoExt),
                    ExePath = pinPath,
                    AppUserModelId = running?.AppUserModelId,
                    Icon = icon,
                    IsPinned = true,
                    IsRunning = running != null && running.Windows.Count > 0,
                    IsForeground = running?.IsForeground ?? false,
                    Windows = running?.Windows ?? new List<TrackedWindowInfo>()
                });
            }

            // 2. Các ứng dụng đang chạy nhưng chưa ghim
            if (s.DockShowRunningApps && runningGroups != null)
            {
                var unpinned = runningGroups
                    .Where(g => !matchedRunningKeys.Contains(g.GroupKey) && g.Windows.Count > 0)
                    .ToList();

                if (unpinned.Count > 0 && result.Count > 0)
                {
                    result.Add(new DockItemModel { Id = "sep:running", Kind = DockItemKind.Separator });
                }

                foreach (RunningAppGroup grp in unpinned)
                {
                    IntPtr hwnd = grp.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                    BitmapSource? icon = ShellIconHelper.GetAppIcon(grp.AppUserModelId, grp.ExePath, dpiScale, hwnd, desiredPixelSize: 64);

                    result.Add(new DockItemModel
                    {
                        Id = $"run:{grp.GroupKey}",
                        Kind = DockItemKind.RunningApp,
                        Title = grp.DisplayName,
                        ExePath = grp.ExePath,
                        AppUserModelId = grp.AppUserModelId,
                        Icon = icon,
                        IsPinned = false,
                        IsRunning = true,
                        IsForeground = grp.IsForeground,
                        Windows = grp.Windows
                    });
                }
            }

            // 3. Nhóm Tiện ích cuối Dock (Downloads Stack + Thùng rác) kiểu macOS
            bool hasUtilityTail = s.DockShowDownloadsStack || s.DockShowTrash;
            if (hasUtilityTail && result.Count > 0)
            {
                result.Add(new DockItemModel { Id = "sep:utils", Kind = DockItemKind.Separator });
            }

            if (s.DockShowDownloadsStack)
            {
                string dlPath = NativeMethods.GetKnownFolderPath(NativeMethods.FOLDERID_Downloads);
                result.Add(new DockItemModel
                {
                    Id = "sys:downloads",
                    Kind = DockItemKind.DownloadsStack,
                    Title = "Tải xuống (Downloads)",
                    ExePath = dlPath,
                    Icon = GetFolderStockIcon()
                });
            }

            if (s.DockShowTrash)
            {
                bool empty = SystemActionsHelper.IsRecycleBinEmpty();
                result.Add(new DockItemModel
                {
                    Id = "sys:trash",
                    Kind = DockItemKind.Trash,
                    Title = empty ? "Thùng rác (Trống)" : "Thùng rác",
                    Icon = GetTrashStockIcon(empty)
                });
            }

            return result;
        }

        public static List<FileSystemInfo> GetRecentDownloads(int maxCount = 12)
        {
            var list = new List<FileSystemInfo>();
            try
            {
                string dlDir = NativeMethods.GetKnownFolderPath(NativeMethods.FOLDERID_Downloads);
                if (string.IsNullOrWhiteSpace(dlDir) || !Directory.Exists(dlDir)) return list;

                var di = new DirectoryInfo(dlDir);
                list.AddRange(di.EnumerateFileSystemInfos()
                    .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(maxCount));
            }
            catch { }
            return list;
        }

        private BitmapSource? GetFolderStockIcon()
        {
            if (_downloadsIconCache != null) return _downloadsIconCache;
            string dlDir = NativeMethods.GetKnownFolderPath(NativeMethods.FOLDERID_Downloads);
            _downloadsIconCache = ShellIconHelper.GetAppIcon(null, dlDir, 1.0, IntPtr.Zero, desiredPixelSize: 64);
            return _downloadsIconCache;
        }

        private static BitmapSource? GetTrashStockIcon(bool empty)
        {
            var sii = new NativeMethods.SHSTOCKICONINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.SHSTOCKICONINFO>()
            };
            uint id = empty ? NativeMethods.SIID_RECYCLER : NativeMethods.SIID_RECYCLERFULL;
            int hr = NativeMethods.SHGetStockIconInfo(id, NativeMethods.SHGSI_ICON | NativeMethods.SHGSI_LARGEICON, ref sii);
            if (hr != 0 || sii.hIcon == IntPtr.Zero) return null;

            try
            {
                BitmapSource bmp = Imaging.CreateBitmapSourceFromHIcon(
                    sii.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                return bmp;
            }
            finally
            {
                NativeMethods.DestroyIcon(sii.hIcon);
            }
        }

        private static string FormatFriendlyName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "App";
            return raw.ToLowerInvariant() switch
            {
                "explorer" => "Finder",
                "msedge" => "Microsoft Edge",
                "chrome" => "Google Chrome",
                "firefox" => "Firefox",
                "code" => "VS Code",
                "wt" or "windowsterminal" => "Terminal",
                "notepad" => "Notepad",
                "calc" => "Máy tính",
                _ => char.ToUpperInvariant(raw[0]) + raw[1..]
            };
        }
    }
}
