using System;
using Microsoft.Win32;
using TopBar.Services;

namespace TopBar.Helpers
{
    /// <summary>
    /// Quản lý tùy chọn khởi động cùng Windows qua Registry Run (HKCU).
    /// </summary>
    public static class AutostartHelper
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string AppValueName = "Facos";
        private const string LegacyValueName = "TopBar";

        /// <summary>
        /// Kiểm tra ứng dụng hiện có đang được cấu hình tự chạy cùng Windows không.
        /// </summary>
        public static bool IsEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                object? val = key?.GetValue(AppValueName);
                return val is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch (Exception ex)
            {
                Logger.Error("Không đọc được trạng thái khởi động cùng Windows.", ex);
                return false;
            }
        }

        /// <summary>
        /// Bật hoặc tắt tự khởi động cùng Windows bằng đường dẫn file .exe thật đang chạy.
        /// </summary>
        public static bool SetEnabled(bool enabled)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                    ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);

                if (key == null)
                {
                    return false;
                }

                if (enabled)
                {
                    string? exePath = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(exePath))
                    {
                        return false;
                    }

                    key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                    key.SetValue(AppValueName, $"\"{exePath}\"", RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue(AppValueName, throwOnMissingValue: false);
                    key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi cập nhật Registry khởi động cùng Windows.", ex);
                return false;
            }
        }
    }
}
