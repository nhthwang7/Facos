using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using TopBar.Helpers;
using Windows.Devices.Power;
using Windows.System.Power;
using WinFormsBatteryChargeStatus = System.Windows.Forms.BatteryChargeStatus;
using WinFormsPowerLineStatus = System.Windows.Forms.PowerLineStatus;
using WinFormsPowerStatus = System.Windows.Forms.PowerStatus;
using WinFormsSystemInformation = System.Windows.Forms.SystemInformation;

namespace TopBar.Services
{
    public sealed class BatteryState
    {
        public bool HasBattery { get; init; }
        public int Percent { get; init; }
        public bool IsCharging { get; init; }
        public string ColorHex { get; init; } = "#F5F5F7";
        public string Tooltip { get; init; } = string.Empty;

        public string StatusText { get; init; } = string.Empty;
        public string TimeRemainingText { get; init; } = string.Empty;
        public int? RemainingCapacityMWh { get; init; }
        public int? FullChargeCapacityMWh { get; init; }
        public int? DesignCapacityMWh { get; init; }
        public string PowerModeName { get; init; } = "Không rõ";
    }

    /// <summary>
    /// Theo dõi trạng thái Pin bằng WinRT AggregateBattery.ReportUpdated và SystemEvents.PowerModeChanged.
    /// Không polling theo giây. Tự ẩn nếu máy bàn không có pin.
    /// </summary>
    public sealed class BatteryService : IDisposable
    {
        // GUID các chế độ nguồn chuẩn của Windows (xem bằng powercfg /list)
        private static readonly Guid PowerSaverGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
        private static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
        private static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        private static readonly Guid UltimatePerformanceGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

        private readonly Dispatcher _dispatcher;
        private Battery? _aggregateBattery;
        private bool _disposed;

        public event Action<BatteryState>? BatteryChanged;
        public BatteryState CurrentState { get; private set; } = new BatteryState();

        public BatteryService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

            bool noBattery = WinFormsSystemInformation.PowerStatus.BatteryChargeStatus
                .HasFlag(WinFormsBatteryChargeStatus.NoSystemBattery);

            if (noBattery)
            {
                CurrentState = new BatteryState { HasBattery = false };
                return;
            }

            try
            {
                _aggregateBattery = Battery.AggregateBattery;
                _aggregateBattery.ReportUpdated += OnReportUpdated;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không khởi tạo được WinRT AggregateBattery, dùng SystemInformation fallback: {ex.Message}");
            }

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            RefreshNow();
        }

        private void OnReportUpdated(Battery sender, object args)
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(RefreshNow);
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(RefreshNow);
        }

        public void RefreshNow()
        {
            if (_disposed) return;

            WinFormsPowerStatus status = WinFormsSystemInformation.PowerStatus;
            if (status.BatteryChargeStatus.HasFlag(WinFormsBatteryChargeStatus.NoSystemBattery))
            {
                CurrentState = new BatteryState { HasBattery = false };
                BatteryChanged?.Invoke(CurrentState);
                return;
            }

            int percent = Math.Clamp((int)Math.Round(status.BatteryLifePercent * 100f), 0, 100);
            bool isCharging = status.BatteryChargeStatus.HasFlag(WinFormsBatteryChargeStatus.Charging)
                || status.PowerLineStatus == WinFormsPowerLineStatus.Online;

            int? remainingMWh = null;
            int? fullChargeMWh = null;
            int? designMWh = null;
            double? ratePercentPerHour = null;

            try
            {
                if (_aggregateBattery != null)
                {
                    BatteryReport report = _aggregateBattery.GetReport();
                    if (report.FullChargeCapacityInMilliwattHours is > 0 &&
                        report.RemainingCapacityInMilliwattHours is >= 0)
                    {
                        double ratio = (double)report.RemainingCapacityInMilliwattHours.Value
                                     / report.FullChargeCapacityInMilliwattHours.Value;
                        percent = Math.Clamp((int)Math.Round(ratio * 100.0), 0, 100);

                        remainingMWh = report.RemainingCapacityInMilliwattHours;
                        fullChargeMWh = report.FullChargeCapacityInMilliwattHours;
                        designMWh = report.DesignCapacityInMilliwattHours;

                        if (report.ChargeRateInMilliwatts is { } rateMw && rateMw != 0 && fullChargeMWh is > 0)
                        {
                            ratePercentPerHour = (rateMw / (double)fullChargeMWh.Value) * 100.0;
                        }
                    }

                    isCharging = report.Status == BatteryStatus.Charging
                              || (report.Status == BatteryStatus.Idle && status.PowerLineStatus == WinFormsPowerLineStatus.Online);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi đọc BatteryReport: {ex.Message}");
            }

            string statusText = percent >= 100 && isCharging
                ? "Pin đã đầy"
                : isCharging ? "Đang sạc" : "Đang dùng pin";

            string timeRemainingText = BuildTimeRemainingText(status, isCharging, ratePercentPerHour, percent);
            string colorHex = isCharging ? "#4ADE80" : (percent < 20 ? "#F87171" : "#F5F5F7");
            string tooltip = isCharging ? $"Đang sạc ({percent}%) • Nhấn để xem chi tiết" : $"Pin còn {percent}% • Nhấn để xem chi tiết";

            CurrentState = new BatteryState
            {
                HasBattery = true,
                Percent = percent,
                IsCharging = isCharging,
                ColorHex = colorHex,
                Tooltip = tooltip,
                StatusText = statusText,
                TimeRemainingText = timeRemainingText,
                RemainingCapacityMWh = remainingMWh,
                FullChargeCapacityMWh = fullChargeMWh,
                DesignCapacityMWh = designMWh,
                PowerModeName = GetActivePowerModeName()
            };

            BatteryChanged?.Invoke(CurrentState);
        }

        private static string BuildTimeRemainingText(
            WinFormsPowerStatus status,
            bool isCharging,
            double? ratePercentPerHour,
            int percent)
        {
            int seconds = isCharging ? status.BatteryFullLifetime : status.BatteryLifeRemaining;
            if (seconds > 0)
            {
                return FormatDuration(TimeSpan.FromSeconds(seconds)) + (isCharging ? " đến khi đầy" : " còn lại");
            }

            if (ratePercentPerHour is { } rate && Math.Abs(rate) > 0.01)
            {
                double hoursLeft = isCharging
                    ? (100.0 - percent) / Math.Abs(rate)
                    : percent / Math.Abs(rate);

                if (hoursLeft is > 0 and < 48)
                {
                    return FormatDuration(TimeSpan.FromHours(hoursLeft)) +
                        (isCharging ? " đến khi đầy (ước tính)" : " còn lại (ước tính)");
                }
            }

            return isCharging ? "Đang tính thời gian sạc…" : "Đang tính thời gian dùng pin…";
        }

        private static string FormatDuration(TimeSpan span)
        {
            int h = (int)span.TotalHours;
            int m = span.Minutes;
            if (h <= 0) return $"{m} phút";
            if (m <= 0) return $"{h} giờ";
            return $"{h} giờ {m} phút";
        }

        private static string GetActivePowerModeName()
        {
            IntPtr schemeGuidPtr = IntPtr.Zero;
            try
            {
                if (NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out schemeGuidPtr) != 0 || schemeGuidPtr == IntPtr.Zero)
                {
                    return "Không rõ";
                }

                Guid activeGuid = Marshal.PtrToStructure<Guid>(schemeGuidPtr);
                if (activeGuid == PowerSaverGuid) return "Tiết kiệm pin";
                if (activeGuid == BalancedGuid) return "Cân bằng";
                if (activeGuid == HighPerformanceGuid) return "Hiệu năng cao";
                if (activeGuid == UltimatePerformanceGuid) return "Hiệu năng tối đa";
                return "Tùy chỉnh";
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi đọc PowerGetActiveScheme: {ex.Message}");
                return "Không rõ";
            }
            finally
            {
                if (schemeGuidPtr != IntPtr.Zero)
                {
                    NativeMethods.LocalFree(schemeGuidPtr);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (_aggregateBattery != null)
            {
                _aggregateBattery.ReportUpdated -= OnReportUpdated;
                _aggregateBattery = null;
            }
        }
    }
}
