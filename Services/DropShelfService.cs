using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using TopBar.Models;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý kho lưu trữ kéo-thả của "Hố đen" trên Dynamic Island (%AppData%\TopBar\Shelf\ và shelf.json).
    /// Sao chép file nhỏ (<= 80 MB) vào thư mục riêng để xóa khỏi Hố đen không ảnh hưởng file gốc;
    /// file lớn hoặc thư mục sẽ lưu tham chiếu an toàn.
    /// </summary>
    public sealed class DropShelfService
    {
        private const long MaxCopySizeBytes = 80L * 1024 * 1024;
        private const int MaxShelfItems = 30;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        private readonly object _lock = new object();
        private readonly string _shelfDir;
        private readonly string _manifestPath;
        private readonly List<ShelfItem> _items = new List<ShelfItem>();

        public event Action? ItemsChanged;

        public DropShelfService()
        {
            _shelfDir = Path.Combine(Logger.DataDirectory, "Shelf");
            _manifestPath = Path.Combine(Logger.DataDirectory, "shelf.json");
            LoadFromDisk();
        }

        public int Count
        {
            get
            {
                lock (_lock) return _items.Count;
            }
        }

        public IReadOnlyList<ShelfItem> GetSnapshot()
        {
            lock (_lock)
            {
                return _items.ToList();
            }
        }

        public int AddFiles(string[]? paths)
        {
            if (paths == null || paths.Length == 0) return 0;

            int added = 0;
            lock (_lock)
            {
                Directory.CreateDirectory(_shelfDir);

                foreach (string rawPath in paths)
                {
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;

                    try
                    {
                        if (Directory.Exists(rawPath))
                        {
                            var dirInfo = new DirectoryInfo(rawPath);
                            AddItemLocked(new ShelfItem
                            {
                                Kind = ShelfItemKind.Folder,
                                DisplayName = string.IsNullOrWhiteSpace(dirInfo.Name) ? rawPath : dirInfo.Name,
                                PathOrSnippet = rawPath,
                                SizeLabel = "Thư mục",
                                IsStoredCopy = false,
                                AddedUtc = DateTime.UtcNow
                            });
                            added++;
                        }
                        else if (File.Exists(rawPath))
                        {
                            var fileInfo = new FileInfo(rawPath);
                            string id = Guid.NewGuid().ToString("N")[..12];
                            bool copySafe = fileInfo.Length <= MaxCopySizeBytes;
                            string targetPath = rawPath;
                            bool isStoredCopy = false;

                            if (copySafe)
                            {
                                string storedFile = Path.Combine(_shelfDir, $"{id}_{fileInfo.Name}");
                                File.Copy(rawPath, storedFile, overwrite: true);
                                targetPath = storedFile;
                                isStoredCopy = true;
                            }

                            AddItemLocked(new ShelfItem
                            {
                                Id = id,
                                Kind = ShelfItemKind.File,
                                DisplayName = fileInfo.Name,
                                PathOrSnippet = targetPath,
                                SizeLabel = FormatBytes(fileInfo.Length),
                                IsStoredCopy = isStoredCopy,
                                AddedUtc = DateTime.UtcNow
                            });
                            added++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Không thể lưu file vào hố đen: {rawPath}", ex);
                    }
                }

                if (added > 0)
                {
                    SaveLocked();
                }
            }

            if (added > 0)
            {
                ItemsChanged?.Invoke();
            }
            return added;
        }

        public bool AddText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();
            string singleLine = trimmed.Replace("\r", " ").Replace("\n", " ");
            string preview = singleLine.Length > 48 ? singleLine[..47] + "…" : singleLine;

            lock (_lock)
            {
                AddItemLocked(new ShelfItem
                {
                    Kind = ShelfItemKind.Text,
                    DisplayName = preview,
                    PathOrSnippet = singleLine.Length > 90 ? singleLine[..89] + "…" : singleLine,
                    TextContent = trimmed,
                    SizeLabel = $"{trimmed.Length} ký tự",
                    IsStoredCopy = false,
                    AddedUtc = DateTime.UtcNow
                });
                SaveLocked();
            }

            ItemsChanged?.Invoke();
            return true;
        }

        public void RemoveItem(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            bool changed = false;

            lock (_lock)
            {
                ShelfItem? target = _items.FirstOrDefault(i => i.Id == id);
                if (target != null)
                {
                    DeleteStoredCopyIfSafe(target);
                    _items.Remove(target);
                    SaveLocked();
                    changed = true;
                }
            }

            if (changed)
            {
                ItemsChanged?.Invoke();
            }
        }

        public void ClearAll()
        {
            lock (_lock)
            {
                foreach (ShelfItem item in _items)
                {
                    DeleteStoredCopyIfSafe(item);
                }
                _items.Clear();
                SaveLocked();
            }

            ItemsChanged?.Invoke();
        }

        private void AddItemLocked(ShelfItem item)
        {
            _items.Insert(0, item);
            while (_items.Count > MaxShelfItems)
            {
                ShelfItem last = _items[^1];
                DeleteStoredCopyIfSafe(last);
                _items.RemoveAt(_items.Count - 1);
            }
        }

        private static void DeleteStoredCopyIfSafe(ShelfItem item)
        {
            if (!item.IsStoredCopy || string.IsNullOrWhiteSpace(item.PathOrSnippet)) return;
            try
            {
                if (File.Exists(item.PathOrSnippet))
                {
                    File.Delete(item.PathOrSnippet);
                }
            }
            catch { }
        }

        private void LoadFromDisk()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_manifestPath)) return;
                    string json = File.ReadAllText(_manifestPath, Encoding.UTF8);
                    List<ShelfItem>? loaded = JsonSerializer.Deserialize<List<ShelfItem>>(json, JsonOptions);
                    if (loaded == null) return;

                    _items.Clear();
                    foreach (ShelfItem item in loaded)
                    {
                        if (item.Kind == ShelfItemKind.File && !File.Exists(item.PathOrSnippet)) continue;
                        if (item.Kind == ShelfItemKind.Folder && !Directory.Exists(item.PathOrSnippet)) continue;
                        _items.Add(item);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("Không đọc được shelf.json.", ex);
                }
            }
        }

        private void SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(Logger.DataDirectory);
                string json = JsonSerializer.Serialize(_items, JsonOptions);
                File.WriteAllText(_manifestPath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Logger.Error("Không lưu được shelf.json.", ex);
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:0.#} KB";
            double mb = kb / 1024.0;
            return $"{mb:0.##} MB";
        }
    }
}
