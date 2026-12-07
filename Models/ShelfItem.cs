using System;
using System.Text.Json.Serialization;

namespace TopBar.Models
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ShelfItemKind
    {
        File,
        Folder,
        Text
    }

    /// <summary>
    /// Một mục được kéo thả vào Hố đen lưu trữ trên Dynamic Island (file, thư mục hoặc đoạn chữ).
    /// </summary>
    public sealed class ShelfItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
        public ShelfItemKind Kind { get; set; } = ShelfItemKind.File;
        public string DisplayName { get; set; } = string.Empty;
        public string PathOrSnippet { get; set; } = string.Empty;
        public string? TextContent { get; set; }
        public string SizeLabel { get; set; } = string.Empty;
        public bool IsStoredCopy { get; set; }
        public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public string BadgeGlyph => Kind switch
        {
            ShelfItemKind.Folder => "📁",
            ShelfItemKind.Text => "📝",
            _ => "📄"
        };

        [JsonIgnore]
        public string ActionLabel => Kind == ShelfItemKind.Text ? "Chép" : "Mở";
    }
}
