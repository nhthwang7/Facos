using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using TopBar.Models;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý đọc/ghi %AppData%\TopBar\settings.json.
    /// Hỗ trợ ghi trễ 1 giây (debounce) và ghi nguyên tử qua file tạm để tránh hỏng file.
    /// </summary>
    public sealed class SettingsService : IDisposable
    {
        private const int SaveDebounceMs = 1000;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _syncLock = new object();
        private readonly string _settingsPath;
        private readonly string _tempPath;
        private readonly System.Threading.Timer _debounceTimer;
        private bool _hasPendingSave;
        private bool _disposed;

        /// <summary>
        /// Đối tượng cấu hình hiện tại trong bộ nhớ.
        /// </summary>
        public AppSettings Current { get; private set; }

        public SettingsService()
        {
            _settingsPath = Path.Combine(Logger.DataDirectory, "settings.json");
            _tempPath = Path.Combine(Logger.DataDirectory, "settings.json.tmp");
            _debounceTimer = new System.Threading.Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
            Current = LoadInternal();
        }

        /// <summary>
        /// Đọc lại cấu hình từ đĩa (nếu chưa có file thì tạo mới với giá trị mặc định).
        /// </summary>
        private AppSettings LoadInternal()
        {
            try
            {
                Directory.CreateDirectory(Logger.DataDirectory);

                // Di trú cài đặt cũ từ TopBar -> Facos ở lần chạy đầu tiên
                if (!File.Exists(_settingsPath))
                {
                    string legacySettings = Path.Combine(Logger.LegacyDataDirectory, "settings.json");
                    if (File.Exists(legacySettings))
                    {
                        File.Copy(legacySettings, _settingsPath, overwrite: false);
                    }
                    else
                    {
                        var defaults = new AppSettings();
                        WriteAtomicInternal(defaults);
                        return defaults;
                    }
                }

                string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                // Tương thích ngược từ cấu hình cũ (v3/v4 -> v5)
                json = json.Replace("\"GlassEffect\": \"Acrylic\"", "\"GlassEffect\": \"Blur\"", StringComparison.OrdinalIgnoreCase)
                           .Replace("\"GlassEffect\": \"Mica\"", "\"GlassEffect\": \"Blur\"", StringComparison.OrdinalIgnoreCase)
                           .Replace("\"GlassEffect\": \"Solid\"", "\"GlassEffect\": \"Simple\"", StringComparison.OrdinalIgnoreCase);

                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded == null)
                {
                    var defaults = new AppSettings();
                    WriteAtomicInternal(defaults);
                    return defaults;
                }

                return loaded;
            }
            catch (Exception ex)
            {
                Logger.Error("Không đọc được settings.json, dùng cấu hình mặc định.", ex);
                var defaults = new AppSettings();
                try
                {
                    if (File.Exists(_settingsPath))
                    {
                        string backupPath = Path.Combine(Logger.DataDirectory, $"settings.corrupt.{DateTime.Now:yyyyMMddHHmmss}.json");
                        File.Copy(_settingsPath, backupPath, overwrite: true);
                    }
                    WriteAtomicInternal(defaults);
                }
                catch
                {
                    // Bỏ qua nếu không thể sao lưu file hỏng
                }

                return defaults;
            }
        }

        /// <summary>
        /// Cập nhật cấu hình an toàn theo thread và lên lịch lưu sau 1 giây.
        /// </summary>
        public void Update(Action<AppSettings> mutate)
        {
            if (mutate == null)
            {
                throw new ArgumentNullException(nameof(mutate));
            }

            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                mutate(Current);
                _hasPendingSave = true;
                _debounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
            }
        }

        /// <summary>
        /// Đánh dấu cấu hình đã thay đổi và lưu trễ sau 1 giây.
        /// </summary>
        public void ScheduleSave()
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _hasPendingSave = true;
                _debounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
            }
        }

        /// <summary>
        /// Lưu cấu hình ngay lập tức (dùng khi thoát ứng dụng hoặc cần chắc chắn dữ liệu đã xuống đĩa).
        /// </summary>
        public void SaveImmediate()
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _hasPendingSave = false;
                WriteAtomicInternal(Current);
            }
        }

        private void OnDebounceTimerElapsed(object? state)
        {
            lock (_syncLock)
            {
                if (_disposed || !_hasPendingSave)
                {
                    return;
                }

                _hasPendingSave = false;
                WriteAtomicInternal(Current);
            }
        }

        private void WriteAtomicInternal(AppSettings settings)
        {
            try
            {
                Directory.CreateDirectory(Logger.DataDirectory);
                string json = JsonSerializer.Serialize(settings, JsonOptions);
                File.WriteAllText(_tempPath, json, Encoding.UTF8);
                File.Move(_tempPath, _settingsPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Logger.Error("Lỗi ghi settings.json nguyên tử.", ex);
            }
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_hasPendingSave)
                {
                    _hasPendingSave = false;
                    WriteAtomicInternal(Current);
                }

                _disposed = true;
                _debounceTimer.Dispose();
            }
        }
    }
}
