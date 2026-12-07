using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace TopBar.Services
{
    public sealed class AudioState
    {
        public bool IsAvailable { get; init; }
        public int VolumePercent { get; init; }
        public bool IsMuted { get; init; }
    }

    /// <summary>
    /// Điều khiển âm lượng hệ thống bằng Windows Core Audio COM (IAudioEndpointVolume + Callback).
    /// Cập nhật theo sự kiện phần cứng/Windows (không polling).
    /// </summary>
    public sealed class AudioService : IDisposable
    {
        private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static Guid _eventContext = Guid.NewGuid();

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport]
        [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolumeCallback
        {
            [PreserveSig]
            int OnNotify(IntPtr pNotify);
        }

        [ComImport]
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComVisible(true)]
        private sealed class EndpointVolumeCallback : IAudioEndpointVolumeCallback
        {
            private readonly Action _onChanged;
            public EndpointVolumeCallback(Action onChanged) => _onChanged = onChanged;

            public int OnNotify(IntPtr pNotify)
            {
                _onChanged();
                return 0;
            }
        }

        private readonly Dispatcher _dispatcher;
        private IMMDeviceEnumerator? _enumerator;
        private IMMDevice? _device;
        private IAudioEndpointVolume? _endpointVolume;
        private EndpointVolumeCallback? _callback;
        private bool _disposed;

        public event Action<AudioState>? AudioChanged;
        public AudioState CurrentState { get; private set; } = new AudioState();

        public AudioService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            InitializeComEndpoint();
            RefreshNow();
        }

        private void InitializeComEndpoint()
        {
            try
            {
                Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
                if (enumType == null) return;

                _enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
                if (_enumerator == null) return;

                // eRender = 0, eMultimedia = 1
                int hr = _enumerator.GetDefaultAudioEndpoint(0, 1, out _device);
                if (hr != 0 || _device == null) return;

                Guid iid = IidIAudioEndpointVolume;
                hr = _device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object epObj);
                if (hr != 0 || epObj is not IAudioEndpointVolume ep) return;

                _endpointVolume = ep;
                _callback = new EndpointVolumeCallback(() =>
                {
                    if (!_disposed)
                    {
                        _dispatcher.BeginInvoke(RefreshNow);
                    }
                });
                _endpointVolume.RegisterControlChangeNotify(_callback);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không khởi tạo được AudioService COM: {ex.Message}");
            }
        }

        public void RefreshNow()
        {
            if (_disposed || _endpointVolume == null)
            {
                CurrentState = new AudioState { IsAvailable = false };
                AudioChanged?.Invoke(CurrentState);
                return;
            }

            try
            {
                _endpointVolume.GetMasterVolumeLevelScalar(out float scalar);
                _endpointVolume.GetMute(out bool muted);

                CurrentState = new AudioState
                {
                    IsAvailable = true,
                    VolumePercent = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100),
                    IsMuted = muted
                };
                AudioChanged?.Invoke(CurrentState);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi đọc âm lượng: {ex.Message}");
            }
        }

        public void SetVolumePercent(int percent)
        {
            if (_disposed || _endpointVolume == null) return;
            try
            {
                float scalar = Math.Clamp(percent, 0, 100) / 100f;
                Guid ctx = _eventContext;
                _endpointVolume.SetMasterVolumeLevelScalar(scalar, ref ctx);
                if (percent > 0 && CurrentState.IsMuted)
                {
                    _endpointVolume.SetMute(false, ref ctx);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi chỉnh âm lượng: {ex.Message}");
            }
        }

        public void ToggleMute()
        {
            if (_disposed || _endpointVolume == null) return;
            try
            {
                Guid ctx = _eventContext;
                _endpointVolume.SetMute(!CurrentState.IsMuted, ref ctx);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi bật/tắt tiếng: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (_endpointVolume != null && _callback != null)
                {
                    _endpointVolume.UnregisterControlChangeNotify(_callback);
                }
            }
            catch { }

            if (_endpointVolume != null && Marshal.IsComObject(_endpointVolume))
            {
                Marshal.FinalReleaseComObject(_endpointVolume);
            }
            if (_device != null && Marshal.IsComObject(_device))
            {
                Marshal.FinalReleaseComObject(_device);
            }
            if (_enumerator != null && Marshal.IsComObject(_enumerator))
            {
                Marshal.FinalReleaseComObject(_enumerator);
            }

            _endpointVolume = null;
            _device = null;
            _enumerator = null;
            _callback = null;
        }
    }
}
