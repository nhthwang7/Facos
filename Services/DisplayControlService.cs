using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TopBar.Helpers;

namespace TopBar.Services
{
    /// <summary>
    /// Điều khiển Độ sáng màn hình (powrprof.dll + DDC/CI fallback) và Ánh sáng đêm (Night Light).
    /// Không dùng polling, không cần NuGet WMI.
    /// </summary>
    public static class DisplayControlService
    {
        private static Guid GuidVideoSubgroup = new("7516b95f-f776-4464-8c53-06167f40cc99");
        private static Guid GuidVideoBrightness = new("aded5e82-b909-4619-9949-f5d71dac0bcb");

        private const string NightLightRegPath =
            @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint AcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint DcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            uint AcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            uint DcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

        /// <summary>
        /// Đọc mức độ sáng hiện tại (0..100) từ Power Plan (hoặc DDC/CI cho màn hình rời).
        /// </summary>
        public static int GetBrightnessPercent()
        {
            IntPtr schemePtr = IntPtr.Zero;
            try
            {
                if (NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out schemePtr) == 0 && schemePtr != IntPtr.Zero)
                {
                    Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
                    bool onAc = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
                    uint val;
                    uint res = onAc
                        ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref GuidVideoSubgroup, ref GuidVideoBrightness, out val)
                        : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref GuidVideoSubgroup, ref GuidVideoBrightness, out val);
                    if (res == 0)
                    {
                        return Math.Clamp((int)val, 0, 100);
                    }
                }
            }
            catch { }
            finally
            {
                if (schemePtr != IntPtr.Zero) NativeMethods.LocalFree(schemePtr);
            }

            // Fallback DDC/CI cho màn hình ngoài
            return TryGetDdcBrightness() ?? 80;
        }

        /// <summary>
        /// Đặt độ sáng màn hình (0..100) cho cả laptop (powrprof) và màn hình ngoài (DDC/CI).
        /// </summary>
        public static void SetBrightnessPercent(int percent)
        {
            uint clamped = (uint)Math.Clamp(percent, 5, 100);
            IntPtr schemePtr = IntPtr.Zero;
            try
            {
                if (NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out schemePtr) == 0 && schemePtr != IntPtr.Zero)
                {
                    Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
                    PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref GuidVideoSubgroup, ref GuidVideoBrightness, clamped);
                    PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref GuidVideoSubgroup, ref GuidVideoBrightness, clamped);
                    PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Lỗi chỉnh độ sáng qua PowerScheme: {ex.Message}");
            }
            finally
            {
                if (schemePtr != IntPtr.Zero) NativeMethods.LocalFree(schemePtr);
            }

            TrySetDdcBrightness(clamped);
        }

        private static int? TryGetDdcBrightness()
        {
            IntPtr hMon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = 0, Y = 0 }, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) return null;

            var arr = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr)) return null;
            try
            {
                if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                {
                    return (int)Math.Round((cur - min) * 100.0 / (max - min));
                }
            }
            catch { }
            finally
            {
                DestroyPhysicalMonitors(count, arr);
            }

            return null;
        }

        private static void TrySetDdcBrightness(uint percent)
        {
            IntPtr hMon = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = 0, Y = 0 }, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) return;

            var arr = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr)) return;
            try
            {
                if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out _, out uint max) && max > min)
                {
                    uint val = min + (uint)Math.Round((max - min) * (percent / 100.0));
                    SetMonitorBrightness(arr[0].hPhysicalMonitor, val);
                }
            }
            catch { }
            finally
            {
                DestroyPhysicalMonitors(count, arr);
            }
        }

        /// <summary>
        /// Đọc trạng thái Ánh sáng đêm (Night Light) từ Registry CloudStore.
        /// Lưu ý: định dạng byte CloudStore có thể khác nhau tùy bản Windows 10/11.
        /// </summary>
        public static bool IsNightLightEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightRegPath, writable: false);
                if (key?.GetValue("Data") is byte[] data && data.Length > 18)
                {
                    return data[18] == 0x15;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Bật/tắt Ánh sáng đêm qua CloudStore; nếu không hỗ trợ định dạng bản Windows hiện tại thì mở Cài đặt.
        /// </summary>
        public static bool ToggleNightLight()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightRegPath, writable: true);
                if (key?.GetValue("Data") is byte[] data && data.Length >= 25)
                {
                    bool currentlyOn = data[18] == 0x15;
                    byte[] nextData;

                    if (currentlyOn)
                    {
                        nextData = new byte[data.Length - 2];
                        Array.Copy(data, 0, nextData, 0, 23);
                        nextData[18] = 0x13;
                        if (data.Length > 25)
                        {
                            Array.Copy(data, 25, nextData, 23, data.Length - 25);
                        }
                    }
                    else
                    {
                        nextData = new byte[data.Length + 2];
                        Array.Copy(data, 0, nextData, 0, 23);
                        nextData[18] = 0x15;
                        nextData[23] = 0x10;
                        nextData[24] = 0x00;
                        if (data.Length > 23)
                        {
                            Array.Copy(data, 23, nextData, 25, data.Length - 23);
                        }
                    }

                    // Tăng byte timestamp để Windows Shell nhận biết thay đổi ngay
                    for (int i = 10; i < 15; i++)
                    {
                        if (nextData[i] != 0xFF)
                        {
                            nextData[i]++;
                            break;
                        }
                    }

                    key.SetValue("Data", nextData, RegistryValueKind.Binary);
                    return !currentlyOn;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Không đổi trực tiếp được Night Light, mở Cài đặt: {ex.Message}");
            }

            SystemActionsHelper.LaunchUriOrExe("ms-settings:nightlight");
            return IsNightLightEnabled();
        }
    }
}
