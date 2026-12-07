namespace TopBar.Services
{
    /// <summary>
    /// Phân loại mức độ thông báo hiển thị lên Dynamic Island.
    /// </summary>
    public enum NotificationKind
    {
        Info,
        Success,
        Warning,
        Error
    }

    /// <summary>
    /// Giao diện gửi thông báo chung trong toàn bộ ứng dụng.
    /// Giai đoạn đầu ghi ra log; Giai đoạn 3 sẽ nối thẳng lên Dynamic Island.
    /// </summary>
    public interface INotifier
    {
        /// <summary>
        /// Gửi một thông báo ngắn gọn cho người dùng.
        /// Lưu ý bảo mật: không truyền nội dung văn bản đã dịch hay dữ liệu nhạy cảm.
        /// </summary>
        void Notify(string message, NotificationKind kind = NotificationKind.Info);
    }
}
