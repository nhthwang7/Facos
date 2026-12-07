namespace TopBar.Services
{
    /// <summary>
    /// Bản cài đặt INotifier dùng cho Giai đoạn 0–2: ghi thông báo vào Logger.
    /// Sẽ được thay thế bằng IslandNotifier ở Giai đoạn 3.
    /// </summary>
    public sealed class LogNotifier : INotifier
    {
        public void Notify(string message, NotificationKind kind = NotificationKind.Info)
        {
            switch (kind)
            {
                case NotificationKind.Warning:
                    Logger.Warn($"[Notify] {message}");
                    break;
                case NotificationKind.Error:
                    Logger.Error($"[Notify] {message}");
                    break;
                default:
                    Logger.Info($"[Notify:{kind}] {message}");
                    break;
            }
        }
    }
}
