using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TopBar.Services
{
    public sealed class WeatherState
    {
        public bool HasData { get; init; }
        public double TemperatureC { get; init; }
        public int WmoCode { get; init; }
        public string IconKey { get; init; } = "IconSun";
        public string City { get; init; } = string.Empty;
        public string DisplayText => HasData ? $"{Math.Round(TemperatureC):0}°C" : "--°C";
        public string Tooltip { get; init; } = "Đang tải thời tiết...";
    }

    public sealed class GeocodingResult
    {
        public string DisplayName { get; init; } = string.Empty;
        public string CityName { get; init; } = string.Empty;
        public double Latitude { get; init; }
        public double Longitude { get; init; }
    }

    /// <summary>
    /// Lấy thời tiết từ Open-Meteo (không cần API key).
    /// Lý do dùng Timer 30 phút: Open-Meteo không có push notification nên phải cập nhật định kỳ 30 phút/lần,
    /// chỉ gọi khi có mạng và dùng backoff tăng dần nếu lỗi (vẫn giữ giá trị cũ trên UI).
    /// Lưu ý: ip-api.com ở lần chạy đầu chỉ hỗ trợ HTTP và có giới hạn lượt gọi (~45 lượt/phút).
    /// </summary>
    public sealed class WeatherService : IDisposable
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private static readonly TimeSpan NormalInterval = TimeSpan.FromMinutes(30);

        private readonly SettingsService _settingsService;
        private readonly Dispatcher _dispatcher;
        private readonly System.Threading.Timer _refreshTimer;
        private CancellationTokenSource? _cts;
        private int _consecutiveFailures;
        private bool _disposed;

        public WeatherState CurrentState { get; private set; } = new WeatherState();
        public event Action<WeatherState>? WeatherUpdated;

        public WeatherService(SettingsService settingsService, Dispatcher dispatcher)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

            // Gọi lần đầu ngay, sau đó lặp lại mỗi 30 phút
            _refreshTimer = new System.Threading.Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromMilliseconds(300), NormalInterval);
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (_disposed) return;
            if (e.IsAvailable)
            {
                _consecutiveFailures = 0;
                _ = RefreshAsync();
            }
        }

        /// <summary>
        /// Làm mới thời tiết ngay lập tức (khi người dùng click hoặc đổi thành phố).
        /// </summary>
        public async Task RefreshAsync()
        {
            if (_disposed) return;
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                ScheduleRetryOrNormal(failed: true);
                return;
            }

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;

            try
            {
                double? lat = _settingsService.Current.WeatherLatitude;
                double? lon = _settingsService.Current.WeatherLongitude;
                string? city = _settingsService.Current.WeatherCity;

                // Lần chạy đầu: lấy tọa độ gần đúng qua ip-api.com (chỉ hỗ trợ HTTP ở gói miễn phí, có giới hạn lượt gọi)
                if (!lat.HasValue || !lon.HasValue)
                {
                    (double ipLat, double ipLon, string ipCity) = await FetchLocationFromIpAsync(ct).ConfigureAwait(false);
                    lat = ipLat;
                    lon = ipLon;
                    if (string.IsNullOrWhiteSpace(city))
                    {
                        city = ipCity;
                    }

                    _settingsService.Update(s =>
                    {
                        s.WeatherLatitude = lat;
                        s.WeatherLongitude = lon;
                        s.WeatherCity = city;
                    });
                }

                string url = string.Format(
                    CultureInfo.InvariantCulture,
                    "https://api.open-meteo.com/v1/forecast?latitude={0:F4}&longitude={1:F4}&current=temperature_2m,weather_code&timezone=auto",
                    lat.Value,
                    lon.Value);

                using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);

                JsonElement current = doc.RootElement.GetProperty("current");
                double temp = current.GetProperty("temperature_2m").GetDouble();
                int wmo = current.GetProperty("weather_code").GetInt32();

                (string iconKey, string desc) = MapWmoCode(wmo);
                string cityDisplay = string.IsNullOrWhiteSpace(city) ? "Vị trí hiện tại" : city;

                var state = new WeatherState
                {
                    HasData = true,
                    TemperatureC = temp,
                    WmoCode = wmo,
                    IconKey = iconKey,
                    City = cityDisplay,
                    Tooltip = $"{cityDisplay}: {temp:0.#}°C — {desc}\nNhấn để cập nhật • Chuột phải để đổi thành phố"
                };

                _consecutiveFailures = 0;
                CurrentState = state;
                ScheduleRetryOrNormal(failed: false);

                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed)
                    {
                        WeatherUpdated?.Invoke(state);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Bị hủy bởi lượt gọi mới hơn
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi cập nhật thời tiết (giữ nguyên giá trị cũ): {ex.Message}");
                ScheduleRetryOrNormal(failed: true);
            }
        }

        private void ScheduleRetryOrNormal(bool failed)
        {
            if (_disposed) return;

            if (!failed)
            {
                _refreshTimer.Change(NormalInterval, NormalInterval);
                return;
            }

            _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 5);
            int backoffMinutes = Math.Min(30, 1 << (_consecutiveFailures - 1)); // 1, 2, 4, 8, 16, 30 phút
            _refreshTimer.Change(TimeSpan.FromMinutes(backoffMinutes), NormalInterval);
        }

        private static async Task<(double Lat, double Lon, string City)> FetchLocationFromIpAsync(CancellationToken ct)
        {
            // Lưu ý: ip-api.com gói miễn phí chỉ hỗ trợ HTTP và giới hạn ~45 req/phút
            using HttpResponseMessage resp = await Http.GetAsync("http://ip-api.com/json/?fields=status,city,lat,lon", ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("status", out var statusEl) && statusEl.GetString() == "success")
            {
                double lat = doc.RootElement.GetProperty("lat").GetDouble();
                double lon = doc.RootElement.GetProperty("lon").GetDouble();
                string city = doc.RootElement.TryGetProperty("city", out var cityEl) ? (cityEl.GetString() ?? "") : "";
                return (lat, lon, city);
            }

            // Fallback về Hà Nội nếu IP lookup bị giới hạn
            return (21.0285, 105.8542, "Hanoi");
        }

        /// <summary>
        /// Tìm kiếm thành phố bằng Geocoding API của Open-Meteo.
        /// </summary>
        public static async Task<List<GeocodingResult>> SearchCityAsync(string query, CancellationToken ct = default)
        {
            var results = new List<GeocodingResult>();
            if (string.IsNullOrWhiteSpace(query)) return results;

            string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(query.Trim())}&count=5&language=vi&format=json";
            using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("results", out JsonElement arr))
            {
                return results;
            }

            foreach (JsonElement item in arr.EnumerateArray())
            {
                string name = item.GetProperty("name").GetString() ?? "";
                string country = item.TryGetProperty("country", out var cEl) ? (cEl.GetString() ?? "") : "";
                string admin1 = item.TryGetProperty("admin1", out var aEl) ? (aEl.GetString() ?? "") : "";
                double lat = item.GetProperty("latitude").GetDouble();
                double lon = item.GetProperty("longitude").GetDouble();

                string display = string.IsNullOrWhiteSpace(admin1)
                    ? $"{name}, {country}".Trim(' ', ',')
                    : $"{name}, {admin1}, {country}".Trim(' ', ',');

                results.Add(new GeocodingResult
                {
                    DisplayName = display,
                    CityName = name,
                    Latitude = lat,
                    Longitude = lon
                });
            }

            return results;
        }

        public async Task SetCityAsync(GeocodingResult city)
        {
            _settingsService.Update(s =>
            {
                s.WeatherCity = city.CityName;
                s.WeatherLatitude = city.Latitude;
                s.WeatherLongitude = city.Longitude;
            });
            _consecutiveFailures = 0;
            await RefreshAsync().ConfigureAwait(false);
        }

        private static (string IconKey, string Description) MapWmoCode(int code)
        {
            return code switch
            {
                0 => ("IconSun", "Trời quang"),
                1 or 2 or 3 => ("IconCloud", "Có mây"),
                45 or 48 => ("IconCloud", "Sương mù"),
                >= 51 and <= 67 => ("IconRain", "Mưa"),
                >= 71 and <= 77 => ("IconCloud", "Tuyết"),
                >= 80 and <= 82 => ("IconRain", "Mưa rào"),
                >= 95 and <= 99 => ("IconStorm", "Dông sét"),
                _ => ("IconCloud", "Nhiều mây")
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _cts?.Cancel();
            _cts?.Dispose();
            _refreshTimer.Dispose();
        }
    }
}
