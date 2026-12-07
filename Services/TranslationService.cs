using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TopBar.Services
{
    public interface ITranslateProvider
    {
        string Name { get; }
        Task<string?> TranslateAsync(HttpClient http, string text, string sourceLang, string targetLang, CancellationToken ct);
    }

    /// <summary>
    /// Endpoint công khai của Google Translate (client=gtx, không cần key).
    /// LƯU Ý: Đây là endpoint KHÔNG chính thức, có thể bị thay đổi cấu trúc hoặc giới hạn lượt gọi bất kỳ lúc nào.
    /// </summary>
    internal sealed class GoogleTranslateProvider : ITranslateProvider
    {
        public string Name => "Google";

        public async Task<string?> TranslateAsync(HttpClient http, string text, string sourceLang, string targetLang, CancellationToken ct)
        {
            string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sourceLang)}&tl={Uri.EscapeDataString(targetLang)}&dt=t&q={Uri.EscapeDataString(text)}";
            using HttpResponseMessage resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement sentences = doc.RootElement[0];
            if (sentences.ValueKind != JsonValueKind.Array) return null;

            var sb = new StringBuilder();
            foreach (JsonElement part in sentences.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Array && part.GetArrayLength() > 0)
                {
                    string? seg = part[0].GetString();
                    if (!string.IsNullOrEmpty(seg))
                    {
                        sb.Append(seg);
                    }
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }
    }

    /// <summary>
    /// Nhà cung cấp dự phòng MyMemory (có giới hạn lượt miễn phí theo ngày).
    /// </summary>
    internal sealed class MyMemoryTranslateProvider : ITranslateProvider
    {
        public string Name => "MyMemory";

        public async Task<string?> TranslateAsync(HttpClient http, string text, string sourceLang, string targetLang, CancellationToken ct)
        {
            // MyMemory yêu cầu mã ngôn ngữ nguồn cụ thể; nếu là auto thì mặc định en
            string sl = string.Equals(sourceLang, "auto", StringComparison.OrdinalIgnoreCase) ? "en" : sourceLang;
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(sl)}|{Uri.EscapeDataString(targetLang)}";

            using HttpResponseMessage resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("responseData", out JsonElement data) &&
                data.TryGetProperty("translatedText", out JsonElement translated))
            {
                string? result = translated.GetString();
                return string.IsNullOrWhiteSpace(result) ? null : result;
            }

            return null;
        }
    }

    /// <summary>
    /// Nhà cung cấp tùy chọn DeepL API Free (chỉ dùng khi người dùng điền key trong settings.json).
    /// </summary>
    internal sealed class DeepLTranslateProvider : ITranslateProvider
    {
        private readonly string _apiKey;
        public string Name => "DeepL";

        public DeepLTranslateProvider(string apiKey)
        {
            _apiKey = apiKey;
        }

        public async Task<string?> TranslateAsync(HttpClient http, string text, string sourceLang, string targetLang, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api-free.deepl.com/v2/translate");
            req.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", _apiKey);

            var payload = new Dictionary<string, string>
            {
                ["text"] = text,
                ["target_lang"] = targetLang.ToUpperInvariant()
            };
            if (!string.Equals(sourceLang, "auto", StringComparison.OrdinalIgnoreCase))
            {
                payload["source_lang"] = sourceLang.ToUpperInvariant();
            }

            req.Content = new FormUrlEncodedContent(payload);
            using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("translations", out JsonElement arr) &&
                arr.ValueKind == JsonValueKind.Array &&
                arr.GetArrayLength() > 0)
            {
                return arr[0].GetProperty("text").GetString();
            }

            return null;
        }
    }

    /// <summary>
    /// Dịch vụ dịch dùng chung cho Dịch chữ đang chọn và Dịch màn hình.
    /// Khởi tạo lười HttpClient ở lần dịch đầu tiên, cache tối đa 200 mục trong RAM,
    /// tuyệt đối không ghi nội dung văn bản đã dịch vào log.
    /// </summary>
    public sealed class TranslationService
    {
        private const int MaxCacheEntries = 200;

        // Khởi tạo lười để không tốn tài nguyên nếu người dùng chưa dùng chức năng dịch
        private static readonly Lazy<HttpClient> LazyHttp = new Lazy<HttpClient>(() => new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        });

        private static readonly HashSet<char> VietnameseChars = new HashSet<char>(
            "àáảãạăằắẳẵặâầấẩẫậèéẻẽẹêềếểễệìíỉĩịòóỏõọôồốổỗộơờớởỡợùúủũụưừứửữựỳýỷỹỵđ" +
            "ÀÁẢÃẠĂẰẮẲẴẶÂẦẤẨẪẬÈÉẺẼẸÊỀẾỂỄỆÌÍỈĨỊÒÓỎÕỌÔỒỐỔỖỘƠỜỚỞỠỢÙÚỦŨỤƯỪỨỬỮỰỲÝỶỸỴĐ");

        private readonly SettingsService _settingsService;
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, string> _cache = new Dictionary<string, string>();
        private readonly Queue<string> _cacheOrder = new Queue<string>();

        public TranslationService(SettingsService settingsService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        }

        /// <summary>
        /// Dịch văn bản theo hướng tự động: chữ tiếng Việt -> SecondaryLanguage (mặc định en),
        /// ngôn ngữ khác -> TargetLanguage (mặc định vi).
        /// </summary>
        public async Task<string> TranslateAsync(string text, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            string normalized = text.Trim();
            bool isVietnamese = ContainsVietnameseDiacritics(normalized);
            string targetLang = isVietnamese
                ? _settingsService.Current.SecondaryLanguage
                : _settingsService.Current.TargetLanguage;
            string sourceLang = isVietnamese ? "vi" : "auto";

            string cacheKey = $"{targetLang}:{normalized}";
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(cacheKey, out string? cached))
                {
                    return cached;
                }
            }

            List<ITranslateProvider> providers = BuildProviderChain();
            HttpClient http = LazyHttp.Value;

            foreach (ITranslateProvider provider in providers)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string? translated = await provider.TranslateAsync(http, normalized, sourceLang, targetLang, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(translated))
                    {
                        AddToCache(cacheKey, translated);
                        return translated;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Chỉ ghi tên provider và loại lỗi, KHÔNG ghi nội dung văn bản đã dịch
                    Logger.Warn($"Provider dịch {provider.Name} lỗi: {ex.GetType().Name}");
                }
            }

            throw new InvalidOperationException("Không dịch được, kiểm tra mạng");
        }

        private List<ITranslateProvider> BuildProviderChain()
        {
            var list = new List<ITranslateProvider>();
            string? deepLKey = _settingsService.Current.DeepLApiKey;
            if (!string.IsNullOrWhiteSpace(deepLKey))
            {
                list.Add(new DeepLTranslateProvider(deepLKey.Trim()));
            }

            list.Add(new GoogleTranslateProvider());
            list.Add(new MyMemoryTranslateProvider());
            return list;
        }

        private void AddToCache(string key, string value)
        {
            lock (_cacheLock)
            {
                if (_cache.ContainsKey(key))
                {
                    _cache[key] = value;
                    return;
                }

                while (_cache.Count >= MaxCacheEntries && _cacheOrder.Count > 0)
                {
                    string oldest = _cacheOrder.Dequeue();
                    _cache.Remove(oldest);
                }

                _cache[key] = value;
                _cacheOrder.Enqueue(key);
            }
        }

        private static bool ContainsVietnameseDiacritics(string text)
        {
            int hits = 0;
            foreach (char c in text)
            {
                if (VietnameseChars.Contains(c))
                {
                    hits++;
                    if (hits >= 1) return true;
                }
            }
            return false;
        }
    }
}
