using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using TopBar.Helpers;

namespace TopBar.Services
{
    public sealed class SearchResultItem
    {
        public string Title { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public Action? Action { get; init; }
    }

    /// <summary>
    /// Tìm kiếm nhanh kiểu Spotlight: quét lười shortcut Start Menu khi mở lần đầu,
    /// tính toán biểu thức toán học, chuyển cửa sổ đang chạy hoặc tìm trên web.
    /// </summary>
    public sealed class QuickSearchService
    {
        private static readonly Regex MathRegex = new Regex(@"^[\d\+\-\*/\.\(\)\s]+$", RegexOptions.Compiled);
        private List<(string Name, string Path)>? _cachedApps;

        public void EnsureIndexed()
        {
            if (_cachedApps != null) return;

            var items = new List<(string Name, string Path)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] dirs =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };

            foreach (string root in dirs)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (seen.Add(name))
                        {
                            items.Add((name, file));
                        }
                    }
                }
                catch { }
            }

            items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            _cachedApps = items;
        }

        public void ReleaseIndex()
        {
            _cachedApps = null;
        }

        public List<SearchResultItem> Search(
            string query,
            IReadOnlyList<RunningAppGroup>? runningApps,
            IReadOnlyList<SearchResultItem>? quickCommands = null)
        {
            EnsureIndexed();
            var results = new List<SearchResultItem>();
            string q = (query ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(q))
            {
                if (runningApps != null)
                {
                    foreach (RunningAppGroup g in runningApps.Take(4))
                    {
                        IntPtr hwnd = g.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                        results.Add(new SearchResultItem
                        {
                            Title = g.DisplayName,
                            Subtitle = "Đang chạy — nhấn để chuyển tới",
                            Action = () => FocusWindow(hwnd)
                        });
                    }
                }
                if (quickCommands != null)
                {
                    foreach (SearchResultItem cmd in quickCommands.Take(4))
                    {
                        results.Add(cmd);
                    }
                }
                return results;
            }

            // 1. Tính toán nhanh nếu là biểu thức số học
            if (MathRegex.IsMatch(q) && q.IndexOfAny(new[] { '+', '-', '*', '/' }) >= 0)
            {
                try
                {
                    using var dt = new DataTable();
                    object? val = dt.Compute(q, null);
                    if (val != null)
                    {
                        string resultStr = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
                        results.Add(new SearchResultItem
                        {
                            Title = $"= {resultStr}",
                            Subtitle = "Kết quả tính toán — nhấn để sao chép",
                            Action = () =>
                            {
                                try { System.Windows.Clipboard.SetText(resultStr); } catch { }
                            }
                        });
                    }
                }
                catch { }
            }

            // 2. Lệnh & Tiện ích thanh TopBar (kể cả icon đang thu gọn theo kiểu Thaw)
            if (quickCommands != null)
            {
                foreach (SearchResultItem cmd in quickCommands)
                {
                    if (cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        cmd.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(cmd);
                    }
                }
            }

            // 3. Ứng dụng đang chạy khớp từ khóa
            if (runningApps != null)
            {
                foreach (RunningAppGroup g in runningApps)
                {
                    if (g.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        IntPtr hwnd = g.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero;
                        results.Add(new SearchResultItem
                        {
                            Title = g.DisplayName,
                            Subtitle = "Đang mở",
                            Action = () => FocusWindow(hwnd)
                        });
                    }
                }
            }

            // 3. Ứng dụng trong Start Menu
            if (_cachedApps != null)
            {
                foreach ((string name, string path) in _cachedApps)
                {
                    if (name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(new SearchResultItem
                        {
                            Title = name,
                            Subtitle = "Ứng dụng",
                            Action = () => SystemActionsHelper.LaunchUriOrExe(path)
                        });
                        if (results.Count >= 10) break;
                    }
                }
            }

            // 4. Tìm kiếm web fallback
            results.Add(new SearchResultItem
            {
                Title = $"Tìm trên Google: \"{q}\"",
                Subtitle = "Mở trình duyệt mặc định",
                Action = () => SystemActionsHelper.LaunchUriOrExe($"https://www.google.com/search?q={Uri.EscapeDataString(q)}")
            });

            return results;
        }

        private static void FocusWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
            if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            NativeMethods.AllowSetForegroundWindow(-1);
            NativeMethods.SetForegroundWindow(hwnd);
        }
    }
}
