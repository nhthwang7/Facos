using System;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TopBar.Services
{
    /// <summary>
    /// Quản lý hiển thị ngày giờ định dạng tiếng Việt ("Th 5, 03/12  20:30").
    /// Lý do dùng DispatcherTimer: đồng hồ hệ thống không phát sự kiện mỗi phút;
    /// Timer tự tính lại Interval để khớp đúng giây 00 mỗi phút nên CPU khi nghỉ ~0%.
    /// </summary>
    public sealed class ClockService : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        public event Action<string>? TimeUpdated;
        public string CurrentText { get; private set; } = string.Empty;

        public ClockService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
            _timer.Tick += OnTick;

            SystemEvents.TimeChanged += OnSystemTimeChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            UpdateAndScheduleNext();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            UpdateAndScheduleNext();
        }

        private void OnSystemTimeChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(UpdateAndScheduleNext);
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (_disposed) return;
            if (e.Mode == PowerModes.Resume)
            {
                _dispatcher.BeginInvoke(UpdateAndScheduleNext);
            }
        }

        public void UpdateAndScheduleNext()
        {
            if (_disposed) return;

            _timer.Stop();
            DateTime now = DateTime.Now;
            CurrentText = FormatVietnameseDateTime(now);
            TimeUpdated?.Invoke(CurrentText);

            // Tính khoảng thời gian chính xác tới giây 00 của phút kế tiếp (+25ms đệm)
            int msUntilNextMinute = ((59 - now.Second) * 1000) + (1000 - now.Millisecond) + 25;
            if (msUntilNextMinute < 100)
            {
                msUntilNextMinute += 60_000;
            }

            _timer.Interval = TimeSpan.FromMilliseconds(msUntilNextMinute);
            _timer.Start();
        }

        /// <summary>
        /// Định dạng cố định không phụ thuộc Culture của Windows: "CN" / "Th 2".."Th 7", "dd/MM  HH:mm".
        /// </summary>
        public static string FormatVietnameseDateTime(DateTime dt)
        {
            string dayName = dt.DayOfWeek switch
            {
                DayOfWeek.Sunday => "CN",
                DayOfWeek.Monday => "Th 2",
                DayOfWeek.Tuesday => "Th 3",
                DayOfWeek.Wednesday => "Th 4",
                DayOfWeek.Thursday => "Th 5",
                DayOfWeek.Friday => "Th 6",
                DayOfWeek.Saturday => "Th 7",
                _ => string.Empty
            };

            return $"{dayName}, {dt:dd/MM}  {dt:HH:mm}";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _timer.Stop();
            _timer.Tick -= OnTick;
            SystemEvents.TimeChanged -= OnSystemTimeChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
    }
}
