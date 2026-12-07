using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;
using Windows.Devices.Radios;

namespace TopBar.Services
{
    public sealed class BluetoothState
    {
        public bool HasBluetooth { get; init; }
        public bool IsEnabled { get; init; }
        public string StatusText => !HasBluetooth ? "Không có Bluetooth" : (IsEnabled ? "Đang bật" : "Đã tắt");
    }

    /// <summary>
    /// Theo dõi và bật/tắt Bluetooth qua WinRT Windows.Devices.Radios.Radio (không polling, 0 NuGet).
    /// </summary>
    public sealed class BluetoothService : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private Radio? _bluetoothRadio;
        private bool _disposed;

        public event Action<BluetoothState>? BluetoothChanged;
        public BluetoothState CurrentState { get; private set; } = new BluetoothState();

        public BluetoothService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _ = InitializeAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                RadioAccessStatus access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed || _disposed)
                {
                    PublishState(new BluetoothState { HasBluetooth = false });
                    return;
                }

                IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync();
                foreach (Radio r in radios)
                {
                    if (r.Kind == RadioKind.Bluetooth)
                    {
                        _bluetoothRadio = r;
                        _bluetoothRadio.StateChanged += OnRadioStateChanged;
                        PublishState(new BluetoothState
                        {
                            HasBluetooth = true,
                            IsEnabled = r.State == RadioState.On
                        });
                        return;
                    }
                }

                PublishState(new BluetoothState { HasBluetooth = false });
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không khởi tạo được BluetoothService: {ex.Message}");
                PublishState(new BluetoothState { HasBluetooth = false });
            }
        }

        private void OnRadioStateChanged(Radio sender, object args)
        {
            if (_disposed) return;
            PublishState(new BluetoothState
            {
                HasBluetooth = true,
                IsEnabled = sender.State == RadioState.On
            });
        }

        public async Task<bool> SetEnabledAsync(bool enable)
        {
            if (_disposed || _bluetoothRadio == null) return false;
            try
            {
                RadioAccessStatus status = await _bluetoothRadio.SetStateAsync(enable ? RadioState.On : RadioState.Off);
                return status == RadioAccessStatus.Allowed;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi bật/tắt Bluetooth: {ex.Message}");
                return false;
            }
        }

        private void PublishState(BluetoothState state)
        {
            if (_disposed) return;
            CurrentState = state;
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    BluetoothChanged?.Invoke(state);
                }
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_bluetoothRadio != null)
            {
                _bluetoothRadio.StateChanged -= OnRadioStateChanged;
                _bluetoothRadio = null;
            }
        }
    }
}
