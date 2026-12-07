using System;
using System.Media;
using System.Windows.Threading;

namespace TopBar.Services
{
    public sealed class TimerState
    {
        public bool HasTimer { get; init; }
        public bool IsRunning { get; init; }
        public TimeSpan Remaining { get; init; }
        public string Label { get; init; } = "Hẹn giờ";
        public string DisplayText => HasTimer
            ? $"{(int)Remaining.TotalMinutes:00}:{Remaining.Seconds:00}"
            : string.Empty;
    }

    /// <summary>
    /// Bộ đếm ngược / Pomodoro nhẹ. Chỉ chạy DispatcherTimer 1 giây khi đang đếm ngược.
    /// </summary>
    public sealed class TimerService : IDisposable
    {
        private readonly INotifier _notifier;
        private readonly DispatcherTimer _timer;
        private TimeSpan _remaining;
        private string _label = "Hẹn giờ";
        private bool _hasTimer;
        private bool _isRunning;
        private bool _disposed;

        public event Action<TimerState>? TimerUpdated;

        public TimerState CurrentState => new TimerState
        {
            HasTimer = _hasTimer,
            IsRunning = _isRunning,
            Remaining = _remaining,
            Label = _label
        };

        public TimerService(Dispatcher dispatcher, INotifier notifier)
        {
            _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _timer.Tick += OnTick;
        }

        public void Start(TimeSpan duration, string label = "Hẹn giờ")
        {
            if (_disposed || duration.TotalSeconds <= 0) return;

            _remaining = duration;
            _label = string.IsNullOrWhiteSpace(label) ? "Hẹn giờ" : label;
            _hasTimer = true;
            _isRunning = true;
            _timer.Start();
            Publish();
        }

        public void TogglePause()
        {
            if (!_hasTimer || _disposed) return;

            _isRunning = !_isRunning;
            if (_isRunning) _timer.Start();
            else _timer.Stop();
            Publish();
        }

        public void Reset()
        {
            if (_disposed) return;
            _timer.Stop();
            _hasTimer = false;
            _isRunning = false;
            _remaining = TimeSpan.Zero;
            Publish();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_disposed || !_isRunning) return;

            _remaining -= TimeSpan.FromSeconds(1);
            if (_remaining <= TimeSpan.Zero)
            {
                _timer.Stop();
                _hasTimer = false;
                _isRunning = false;
                _remaining = TimeSpan.Zero;
                Publish();

                try { SystemSounds.Exclamation.Play(); } catch { }
                _notifier.Notify($"Hết giờ: {_label}!", NotificationKind.Success);
                return;
            }

            Publish();
        }

        private void Publish()
        {
            TimerUpdated?.Invoke(CurrentState);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
        }
    }
}
