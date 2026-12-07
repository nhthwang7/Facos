using System;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace TopBar.Services
{
    public sealed class WifiState
    {
        public bool HasWifiAdapter { get; init; }
        public bool IsConnected { get; init; }
        public string Ssid { get; init; } = "Chưa kết nối";
        public uint SignalQuality { get; init; }
    }

    /// <summary>
    /// Lấy thông tin kết nối Wi-Fi qua wlanapi.dll theo sự kiện thay đổi mạng (không polling).
    /// </summary>
    public sealed class WifiService : IDisposable
    {
        private const uint WlanIntfOpcodeCurrentConnection = 7;
        private const int WlanInterfaceStateConnected = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_INTERFACE_INFO_LIST
        {
            public uint dwNumberOfItems;
            public uint dwIndex;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strInterfaceDescription;
            public int isState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DOT11_SSID
        {
            public uint uSSIDLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] ucSSID;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_ASSOCIATION_ATTRIBUTES
        {
            public DOT11_SSID dot11Ssid;
            public int dot11BssType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] dot11Bssid;
            public int dot11PhyType;
            public uint uDot11PhyIndex;
            public uint wlanSignalQuality;
            public uint ulRxRate;
            public uint ulTxRate;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_ATTRIBUTES
        {
            public int isState;
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public WLAN_ASSOCIATION_ATTRIBUTES wlanAssociationAttributes;
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            uint OpCode,
            IntPtr pReserved,
            out uint pdwDataSize,
            out IntPtr ppData,
            IntPtr pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        private readonly Dispatcher _dispatcher;
        private bool _disposed;

        public event Action<WifiState>? WifiChanged;
        public WifiState CurrentState { get; private set; } = new WifiState();

        public WifiService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            RefreshNow();
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (!_disposed) _dispatcher.BeginInvoke(RefreshNow);
        }

        private void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            if (!_disposed) _dispatcher.BeginInvoke(RefreshNow);
        }

        public void RefreshNow()
        {
            if (_disposed) return;

            WifiState state = QueryWifiState();
            CurrentState = state;
            WifiChanged?.Invoke(state);
        }

        private static WifiState QueryWifiState()
        {
            IntPtr clientHandle = IntPtr.Zero;
            IntPtr listPtr = IntPtr.Zero;

            try
            {
                if (WlanOpenHandle(2, IntPtr.Zero, out _, out clientHandle) != 0 || clientHandle == IntPtr.Zero)
                {
                    return new WifiState { HasWifiAdapter = false };
                }

                if (WlanEnumInterfaces(clientHandle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                {
                    return new WifiState { HasWifiAdapter = false };
                }

                var listHeader = Marshal.PtrToStructure<WLAN_INTERFACE_INFO_LIST>(listPtr);
                if (listHeader.dwNumberOfItems == 0)
                {
                    return new WifiState { HasWifiAdapter = false };
                }

                int infoSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                IntPtr itemPtr = IntPtr.Add(listPtr, 8); // bỏ qua dwNumberOfItems + dwIndex

                for (int i = 0; i < listHeader.dwNumberOfItems; i++)
                {
                    var iface = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(itemPtr, i * infoSize));
                    if (iface.isState == WlanInterfaceStateConnected)
                    {
                        Guid guid = iface.InterfaceGuid;
                        if (WlanQueryInterface(clientHandle, ref guid, WlanIntfOpcodeCurrentConnection, IntPtr.Zero, out _, out IntPtr connPtr, IntPtr.Zero) == 0 &&
                            connPtr != IntPtr.Zero)
                        {
                            try
                            {
                                var conn = Marshal.PtrToStructure<WLAN_CONNECTION_ATTRIBUTES>(connPtr);
                                uint len = Math.Min(32u, conn.wlanAssociationAttributes.dot11Ssid.uSSIDLength);
                                string ssid = len > 0
                                    ? Encoding.UTF8.GetString(conn.wlanAssociationAttributes.dot11Ssid.ucSSID, 0, (int)len)
                                    : conn.strProfileName;

                                return new WifiState
                                {
                                    HasWifiAdapter = true,
                                    IsConnected = true,
                                    Ssid = string.IsNullOrWhiteSpace(ssid) ? "Đã kết nối Wi-Fi" : ssid,
                                    SignalQuality = conn.wlanAssociationAttributes.wlanSignalQuality
                                };
                            }
                            finally
                            {
                                WlanFreeMemory(connPtr);
                            }
                        }

                        return new WifiState { HasWifiAdapter = true, IsConnected = true, Ssid = "Đã kết nối Wi-Fi", SignalQuality = 100 };
                    }
                }

                return new WifiState { HasWifiAdapter = true, IsConnected = false, Ssid = "Chưa kết nối Wi-Fi" };
            }
            catch
            {
                return new WifiState { HasWifiAdapter = false };
            }
            finally
            {
                if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
                if (clientHandle != IntPtr.Zero) WlanCloseHandle(clientHandle, IntPtr.Zero);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
    }
}
