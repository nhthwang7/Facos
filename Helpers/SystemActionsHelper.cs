using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using TopBar.Services;
using WpfMessageBox = System.Windows.MessageBox;

namespace TopBar.Helpers
{
    /// <summary>
    /// Tập hợp các hành động hệ thống cho 4 menu bên trái thanh trên và Dock:
    /// nguồn, thư mục người dùng, tiện ích, dọn thùng rác, thu nhỏ/khôi phục cửa sổ.
    /// </summary>
    public static class SystemActionsHelper
    {
        public static void LaunchUriOrExe(string target, string? arguments = null)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = target,
                    Arguments = arguments ?? string.Empty,
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Logger.Error($"Không thể mở '{target}'.", ex);
            }
        }

        public static void ShutdownWithConfirm()
        {
            MessageBoxResult res = WpfMessageBox.Show(
                "Bạn có chắc chắn muốn tắt máy tính ngay bây giờ?",
                "Xác nhận tắt máy",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                LaunchUriOrExe("shutdown", "/s /t 0");
            }
        }

        public static void RestartWithConfirm()
        {
            MessageBoxResult res = WpfMessageBox.Show(
                "Bạn có chắc chắn muốn khởi động lại máy tính ngay bây giờ?",
                "Xác nhận khởi động lại",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                LaunchUriOrExe("shutdown", "/r /t 0");
            }
        }

        public static void Sleep()
        {
            try
            {
                NativeMethods.SetSuspendState(false, true, true);
            }
            catch (Exception ex)
            {
                Logger.Error("Không thể đưa máy vào chế độ Ngủ.", ex);
            }
        }

        public static void Hibernate()
        {
            try
            {
                NativeMethods.SetSuspendState(true, false, false);
            }
            catch (Exception ex)
            {
                Logger.Error("Không thể đưa máy vào chế độ Ngủ đông (Hibernate).", ex);
            }
        }

        public static void SignOutWithConfirm()
        {
            MessageBoxResult res = WpfMessageBox.Show(
                "Bạn có chắc chắn muốn đăng xuất (Sign Out) ngay bây giờ?",
                "Xác nhận đăng xuất",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                NativeMethods.ExitWindowsEx(0, 0);
            }
        }

        /// <summary>
        /// Kiểm tra cửa sổ có đang được ghim trên cùng (WS_EX_TOPMOST) hay không.
        /// </summary>
        public static bool IsWindowTopMost(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
            int exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt32();
            return (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
        }

        /// <summary>
        /// Ghim hoặc bỏ ghim cửa sổ luôn nổi lên trên cùng (Always on Top).
        /// </summary>
        public static bool SetWindowTopMost(IntPtr hwnd, bool topMost)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;
            IntPtr insertAfter = topMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST;
            return NativeMethods.SetWindowPos(
                hwnd,
                insertAfter,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        public static void LockScreen()
        {
            NativeMethods.LockWorkStation();
        }

        /// <summary>
        /// Mở một cửa sổ mới cho ứng dụng hiện tại (trình duyệt / VS Code / Explorer / app bất kỳ).
        /// </summary>
        public static void OpenNewWindow(IntPtr hwnd, string? exePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    string file = Path.GetFileName(exePath).ToLowerInvariant();
                    string? args = file switch
                    {
                        "chrome.exe" or "msedge.exe" or "brave.exe" or "opera.exe" => "--new-window",
                        "firefox.exe" => "-new-window",
                        "code.exe" => "-n",
                        _ => null
                    };

                    if (file is "chrome.exe" or "msedge.exe" or "brave.exe" or "opera.exe" or "firefox.exe"
                        or "code.exe" or "explorer.exe" or "wt.exe" or "windowsterminal.exe" or "notepad.exe")
                    {
                        LaunchUriOrExe(exePath, args);
                        return;
                    }
                }

                if (hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.AllowSetForegroundWindow(-1);
                    NativeMethods.SetForegroundWindow(hwnd);
                    InputHelper.SendCtrlN();
                    return;
                }

                LaunchUriOrExe("explorer.exe");
            }
            catch (Exception ex)
            {
                Logger.Error("Không thể mở cửa sổ mới.", ex);
            }
        }

        /// <summary>
        /// Đọc trạng thái Dark Mode hiện tại của Windows Apps.
        /// </summary>
        public static bool IsWindowsDarkMode()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
                object? val = key?.GetValue("AppsUseLightTheme");
                return val is int i && i == 0;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Chuyển đổi Dark / Light Mode cho Windows qua Registry Personalize.
        /// </summary>
        public static bool ToggleWindowsDarkMode()
        {
            bool nextDark = !IsWindowsDarkMode();
            try
            {
                using RegistryKey? key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", true);
                if (key != null)
                {
                    int val = nextDark ? 0 : 1;
                    key.SetValue("AppsUseLightTheme", val, RegistryValueKind.DWord);
                    key.SetValue("SystemUsesLightTheme", val, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không đổi được chế độ tối Windows: {ex.Message}");
            }
            return nextDark;
        }

        public static void OpenTerminal()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "wt.exe",
                    UseShellExecute = true
                });
            }
            catch
            {
                // Nếu máy chưa cài Windows Terminal thì mở cmd.exe
                LaunchUriOrExe("cmd.exe");
            }
        }

        public static void OpenKnownFolder(Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                LaunchUriOrExe("explorer.exe", $"\"{path}\"");
            }
        }

        public static void OpenDownloadsFolder()
        {
            string path = NativeMethods.GetKnownFolderPath(NativeMethods.FOLDERID_Downloads);
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                LaunchUriOrExe("explorer.exe", $"\"{path}\"");
            }
        }

        public static void OpenThisPc()
        {
            LaunchUriOrExe("explorer.exe", "shell:MyComputerFolder");
        }

        /// <summary>
        /// Kiểm tra Thùng rác hiện có vật phẩm nào hay không.
        /// </summary>
        public static bool IsRecycleBinEmpty()
        {
            try
            {
                var info = new NativeMethods.SHQUERYRBINFO
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>()
                };
                int hr = NativeMethods.SHQueryRecycleBin(null, ref info);
                return hr != 0 || info.i64NumItems <= 0;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Dọn sạch Thùng rác không hộp thoại và báo kết quả qua INotifier.
        /// </summary>
        public static Task EmptyRecycleBinAsync(INotifier notifier)
        {
            return Task.Run(() =>
            {
                try
                {
                    if (IsRecycleBinEmpty())
                    {
                        notifier.Notify("Thùng rác đang trống", NotificationKind.Info);
                        return;
                    }

                    uint flags = NativeMethods.SHERB_NOCONFIRMATION
                               | NativeMethods.SHERB_NOPROGRESSUI
                               | NativeMethods.SHERB_NOSOUND;

                    int hr = NativeMethods.SHEmptyRecycleBin(IntPtr.Zero, null, flags);
                    if (hr == 0 || unchecked((uint)hr) == 0x8000FFFF) // E_UNEXPECTED xảy ra nếu vừa trống
                    {
                        notifier.Notify("Đã dọn sạch Thùng rác", NotificationKind.Success);
                    }
                    else
                    {
                        Logger.Warn($"SHEmptyRecycleBin trả về mã 0x{hr:X8}");
                        notifier.Notify("Không thể dọn Thùng rác", NotificationKind.Warning);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("Lỗi khi dọn Thùng rác.", ex);
                    notifier.Notify("Lỗi khi dọn Thùng rác", NotificationKind.Error);
                }
            });
        }

        /// <summary>
        /// Thu nhỏ hoặc khôi phục toàn bộ cửa sổ bằng COM Shell.Application và giải phóng COM ngay lập tức.
        /// </summary>
        public static void SetAllWindowsMinimized(bool minimize)
        {
            object? shellApp = null;
            try
            {
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return;

                shellApp = Activator.CreateInstance(shellType);
                if (shellApp == null) return;

                string method = minimize ? "MinimizeAll" : "UndoMinimizeALL";
                shellType.InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, shellApp, null);
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi điều khiển Shell.Application (MinimizeAll/UndoMinimizeALL).", ex);
            }
            finally
            {
                if (shellApp != null && Marshal.IsComObject(shellApp))
                {
                    Marshal.FinalReleaseComObject(shellApp);
                }
            }
        }
    }
}
