using System;
using System.Windows.Threading;
using TopBar.Views;

namespace TopBar.Services
{
    /// <summary>
    /// Chuyển tiếp mọi thông báo INotifier lên Dynamic Island (thay cho LogNotifier ở Giai đoạn 3).
    /// </summary>
    public sealed class IslandNotifier : INotifier
    {
        private readonly IslandWindow _islandWindow;
        private readonly Dispatcher _dispatcher;

        public IslandNotifier(IslandWindow islandWindow)
        {
            _islandWindow = islandWindow ?? throw new ArgumentNullException(nameof(islandWindow));
            _dispatcher = islandWindow.Dispatcher;
        }

        public void Notify(string message, NotificationKind kind = NotificationKind.Info)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            if (kind == NotificationKind.Error)
            {
                Logger.Warn($"[IslandNotify:Error] {message}");
            }

            _dispatcher.BeginInvoke(() => _islandWindow.EnqueueNotification(message, kind));
        }
    }
}
