using System;
using System.IO;
using System.Text;

namespace TopBar.Services
{
    /// <summary>
    /// Ghi nhật ký lỗi và hoạt động ra %AppData%\TopBar\log.txt (tối đa 1MB, tự xoay vòng).
    /// Tuyệt đối không ghi nội dung văn bản đã dịch hay ảnh chụp màn hình vào log.
    /// </summary>
    public static class Logger
    {
        private const long MaxLogSizeBytes = 1024 * 1024; // 1 MB
        private static readonly object SyncLock = new object();

        /// <summary>
        /// Thư mục dữ liệu người dùng của ứng dụng Facos (%AppData%\Facos).
        /// </summary>
        public static string DataDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Facos");

        /// <summary>
        /// Thư mục dữ liệu cũ (TopBar) để di trú tự động nếu người dùng nâng cấp lên Facos.
        /// </summary>
        public static string LegacyDataDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TopBar");

        /// <summary>
        /// Đường dẫn đầy đủ đến file log hiện tại.
        /// </summary>
        public static string LogFilePath { get; } = Path.Combine(DataDirectory, "log.txt");

        private static string OldLogFilePath { get; } = Path.Combine(DataDirectory, "log.old.txt");

        public static void Info(string message) => Write("INFO", message, null);

        public static void Warn(string message) => Write("WARN", message, null);

        public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

        private static void Write(string level, string message, Exception? ex)
        {
            try
            {
                lock (SyncLock)
                {
                    Directory.CreateDirectory(DataDirectory);
                    RotateIfNeeded();

                    var sb = new StringBuilder();
                    sb.Append('[');
                    sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                    sb.Append("] [");
                    sb.Append(level);
                    sb.Append("] ");
                    sb.AppendLine(message);

                    if (ex != null)
                    {
                        sb.AppendLine(ex.ToString());
                    }

                    File.AppendAllText(LogFilePath, sb.ToString(), Encoding.UTF8);
                }
            }
            catch
            {
                // Không để lỗi ghi log làm sập ứng dụng chính
            }
        }

        private static void RotateIfNeeded()
        {
            if (!File.Exists(LogFilePath))
            {
                return;
            }

            var info = new FileInfo(LogFilePath);
            if (info.Length < MaxLogSizeBytes)
            {
                return;
            }

            if (File.Exists(OldLogFilePath))
            {
                File.Delete(OldLogFilePath);
            }

            File.Move(LogFilePath, OldLogFilePath);
        }
    }
}
