using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using TopBar.Helpers;

namespace TopBar.Services
{
    public sealed class BackgroundAppItem
    {
        public string ProcessName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public int InstanceCount { get; init; }
        public double MemoryMb { get; init; }
        public BitmapSource? Icon { get; init; }
        public string Tooltip => InstanceCount > 1
            ? $"{DisplayName} ({InstanceCount} tiến trình) — {MemoryMb:0.#} MB\nChuột phải để tắt"
            : $"{DisplayName} — {MemoryMb:0.#} MB\nChuột phải để tắt";
    }

    /// <summary>
    /// Quét nhanh các ứng dụng người dùng đang chạy ngầm CHỈ KHI mở Popup (không chạy nền / không polling),
    /// lọc bỏ tiến trình hệ thống/driver và hiển thị kèm icon thật.
    /// </summary>
    public static class BackgroundAppsService
    {
        private static readonly HashSet<string> ExcludedSystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Idle", "System", "Registry", "smss", "csrss", "wininit", "services", "lsass",
            "svchost", "fontdrvhost", "winlogon", "dwm", "sihost", "taskhostw", "explorer",
            "RuntimeBroker", "SearchHost", "SearchIndexer", "ShellExperienceHost", "StartMenuExperienceHost",
            "ShellHost", "ApplicationFrameHost", "TextInputHost", "ctfmon", "conhost", "dllhost",
            "WmiPrvSE", "spoolsv", "audiodg", "MsMpEng", "SecurityHealthService", "SecurityHealthSystray",
            "WidgetBoard", "Widgets", "WidgetService", "CrossDeviceResume", "PhoneExperienceHost",
            "MicrosoftStartFeedProvider", "AppActions", "msedgewebview2", "webview2", "backgroundTaskHost",
            "LockApp", "UserOOBEBroker", "SystemSettingsBroker", "SmartScreen", "SettingSyncHost",
            "RtkAudUService64", "WaveSvc64", "WavesSysSvc64", "igfxCUIService", "NVDisplay.Container",
            "language_server", "language_server_windows_x64", "TopBar", "dotnet"
        };

        public static List<BackgroundAppItem> ScanBackgroundApps(
            IReadOnlyList<RunningAppGroup>? visibleGroups,
            double dpiScale)
        {
            var visibleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (visibleGroups != null)
            {
                foreach (RunningAppGroup grp in visibleGroups)
                {
                    if (!string.IsNullOrWhiteSpace(grp.ExePath))
                    {
                        visibleNames.Add(Path.GetFileNameWithoutExtension(grp.ExePath));
                    }
                    visibleNames.Add(grp.DisplayName);
                }
            }

            int currentSession = Process.GetCurrentProcess().SessionId;
            var grouped = new Dictionary<string, (int Count, long MemBytes, string ExePath)>(StringComparer.OrdinalIgnoreCase);

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            foreach (Process proc in Process.GetProcesses())
            {
                using (proc)
                {
                    try
                    {
                        if (proc.SessionId != currentSession) continue;
                        string name = proc.ProcessName;
                        if (ExcludedSystemNames.Contains(name) || visibleNames.Contains(name)) continue;
                        if (proc.MainWindowHandle != IntPtr.Zero) continue;

                        string exePath = string.Empty;
                        try
                        {
                            exePath = proc.MainModule?.FileName ?? string.Empty;
                        }
                        catch
                        {
                            continue; // bỏ qua tiến trình hệ thống được bảo vệ
                        }

                        if (string.IsNullOrWhiteSpace(exePath)) continue;
                        // Bỏ qua tiến trình nằm trực tiếp trong C:\Windows\System32 trừ app người dùng
                        if (exePath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;

                        long mem = proc.WorkingSet64;
                        if (mem < 3 * 1024 * 1024) continue;

                        if (grouped.TryGetValue(name, out var cur))
                        {
                            grouped[name] = (cur.Count + 1, cur.MemBytes + mem, string.IsNullOrEmpty(cur.ExePath) ? exePath : cur.ExePath);
                        }
                        else
                        {
                            grouped[name] = (1, mem, exePath);
                        }
                    }
                    catch
                    {
                        // Bỏ qua tiến trình không có quyền đọc
                    }
                }
            }

            return grouped
                .Select(kv => new BackgroundAppItem
                {
                    ProcessName = kv.Key,
                    DisplayName = CleanDisplayName(kv.Key, kv.Value.ExePath),
                    ExePath = kv.Value.ExePath,
                    InstanceCount = kv.Value.Count,
                    MemoryMb = kv.Value.MemBytes / (1024.0 * 1024.0),
                    Icon = ShellIconHelper.GetAppIcon(null, kv.Value.ExePath, dpiScale, IntPtr.Zero, desiredPixelSize: 24)
                })
                .OrderByDescending(x => x.MemoryMb)
                .Take(16)
                .ToList();
        }

        private static string CleanDisplayName(string processName, string exePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                    {
                        return fvi.FileDescription.Trim();
                    }
                }
            }
            catch { }
            return processName;
        }

        public static void LaunchOrActivateApp(BackgroundAppItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.ExePath) && File.Exists(item.ExePath))
            {
                SystemActionsHelper.LaunchUriOrExe(item.ExePath);
            }
        }

        public static bool TerminateApp(string processName)
        {
            bool any = false;
            foreach (Process p in Process.GetProcessesByName(processName))
            {
                using (p)
                {
                    try
                    {
                        if (!p.CloseMainWindow())
                        {
                            p.Kill();
                        }
                        any = true;
                    }
                    catch { }
                }
            }
            return any;
        }
    }
}
