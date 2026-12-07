using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace TopBar.Services
{
    public sealed class MediaState
    {
        public bool HasSession { get; init; }
        public bool IsPlaying { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Artist { get; init; } = string.Empty;
        public BitmapSource? Thumbnail { get; init; }
    }

    /// <summary>
    /// Theo dõi nhạc/video đang phát qua WinRT GlobalSystemMediaTransportControlsSessionManager.
    /// Chỉ dùng sự kiện (không polling). Tự ẩn Media trên Island khi dừng/đóng hoặc tạm dừng quá 3 giây.
    /// </summary>
    public sealed class MediaMonitorService : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _pauseHideTimer;
        private GlobalSystemMediaTransportControlsSessionManager? _manager;
        private GlobalSystemMediaTransportControlsSession? _currentSession;
        private bool _disposed;

        public event Action<MediaState>? MediaChanged;
        public MediaState CurrentState { get; private set; } = new MediaState();

        public MediaMonitorService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

            // Nếu người dùng tạm dừng quá 3 giây thì tự thu gọn Media để Island tự ẩn
            _pauseHideTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _pauseHideTimer.Tick += (_, _) =>
            {
                _pauseHideTimer.Stop();
                if (!_disposed && !CurrentState.IsPlaying)
                {
                    PublishState(new MediaState { HasSession = false });
                }
            };

            _ = InitializeAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_disposed) return;

                _manager.CurrentSessionChanged += OnCurrentSessionChanged;
                AttachSession(_manager.GetCurrentSession());
                await RefreshMediaPropertiesAsync();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không khởi tạo được MediaMonitorService: {ex.Message}");
            }
        }

        private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            if (_disposed) return;
            AttachSession(sender.GetCurrentSession());
            _ = RefreshMediaPropertiesAsync();
        }

        private void AttachSession(GlobalSystemMediaTransportControlsSession? newSession)
        {
            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _currentSession = null;
            }

            _currentSession = newSession;
            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            }
        }

        private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            if (_disposed) return;
            _ = RefreshMediaPropertiesAsync();
        }

        private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            if (_disposed) return;
            _ = RefreshMediaPropertiesAsync();
        }

        private async Task RefreshMediaPropertiesAsync()
        {
            if (_disposed) return;

            GlobalSystemMediaTransportControlsSession? session = _currentSession;
            if (session == null)
            {
                _ = _dispatcher.BeginInvoke(() => _pauseHideTimer.Stop());
                PublishState(new MediaState { HasSession = false });
                return;
            }

            try
            {
                var playbackInfo = session.GetPlaybackInfo();
                var status = playbackInfo.PlaybackStatus;
                bool isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                // Nếu đã dừng hẳn hoặc đóng -> ẩn ngay lập tức
                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed ||
                    status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped)
                {
                    _ = _dispatcher.BeginInvoke(() => _pauseHideTimer.Stop());
                    PublishState(new MediaState { HasSession = false });
                    return;
                }

                var props = await session.TryGetMediaPropertiesAsync();
                if (_disposed) return;

                string title = props?.Title ?? string.Empty;
                string artist = props?.Artist ?? string.Empty;

                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
                {
                    _ = _dispatcher.BeginInvoke(() => _pauseHideTimer.Stop());
                    PublishState(new MediaState { HasSession = false });
                    return;
                }

                BitmapSource? thumb = null;
                if (props?.Thumbnail != null)
                {
                    thumb = await DecodeThumbnailAsync(props.Thumbnail);
                }

                _ = _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    if (isPlaying)
                    {
                        _pauseHideTimer.Stop();
                    }
                    else
                    {
                        _pauseHideTimer.Stop();
                        _pauseHideTimer.Start();
                    }
                });

                PublishState(new MediaState
                {
                    HasSession = true,
                    IsPlaying = isPlaying,
                    Title = title,
                    Artist = artist,
                    Thumbnail = thumb
                });
            }
            catch
            {
                // Session có thể vừa bị đóng khi đang đọc thuộc tính
            }
        }

        private static async Task<BitmapSource?> DecodeThumbnailAsync(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using IRandomAccessStreamWithContentType winrtStream = await thumbRef.OpenReadAsync();
                using Stream netStream = winrtStream.AsStreamForRead();

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 48;
                bmp.StreamSource = netStream;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private void PublishState(MediaState state)
        {
            if (_disposed) return;
            CurrentState = state;
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    MediaChanged?.Invoke(state);
                }
            });
        }

        public async Task TogglePlayPauseAsync()
        {
            if (_currentSession == null) return;
            try { await _currentSession.TryTogglePlayPauseAsync(); } catch { }
        }

        public async Task NextAsync()
        {
            if (_currentSession == null) return;
            try { await _currentSession.TrySkipNextAsync(); } catch { }
        }

        public async Task PreviousAsync()
        {
            if (_currentSession == null) return;
            try { await _currentSession.TrySkipPreviousAsync(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _pauseHideTimer.Stop();
            AttachSession(null);
            if (_manager != null)
            {
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
                _manager = null;
            }
        }
    }
}
