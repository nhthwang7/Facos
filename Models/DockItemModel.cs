using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;
using TopBar.Services;

namespace TopBar.Models
{
    public enum DockItemKind
    {
        PinnedApp,
        RunningApp,
        Separator,
        DownloadsStack,
        ShowDesktop,
        Trash
    }

    /// <summary>
    /// Đại diện một phần tử hiển thị trên Facos Dock (app ghim, app đang chạy, vạch ngăn, thư mục Downloads, Show Desktop, Thùng rác).
    /// </summary>
    public sealed class DockItemModel
    {
        public string Id { get; init; } = string.Empty;
        public DockItemKind Kind { get; init; }
        public string Title { get; init; } = string.Empty;
        public string ExePath { get; init; } = string.Empty;
        public string? AppUserModelId { get; init; }
        public BitmapSource? Icon { get; init; }
        public bool IsPinned { get; init; }
        public bool IsRunning { get; init; }
        public bool IsForeground { get; init; }
        public List<TrackedWindowInfo> Windows { get; init; } = new List<TrackedWindowInfo>();
    }
}
