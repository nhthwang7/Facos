using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using DrawingIcon = System.Drawing.Icon;

namespace TopBar.Helpers
{
    /// <summary>
    /// Trích xuất và cache icon nhỏ gọn từ Shell (IShellItemImageFactory) cho thanh trên và popup chạy ngầm.
    /// Cache tối đa 48 icon trong RAM, Freeze() mọi BitmapSource và giải phóng HBITMAP/HICON ngay.
    /// </summary>
    public static class ShellIconHelper
    {
        private const int MaxCacheEntries = 48;
        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, BitmapSource> IconCache = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly Queue<string> CacheOrder = new Queue<string>();

        private static readonly Guid IidShellItemImageFactory = new Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B");
        private static readonly Guid IidPropertyStore = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        private static readonly PROPERTYKEY PkeyAppUserModelId = new PROPERTYKEY
        {
            fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            pid = 5
        };

        [Flags]
        private enum SIIGBF
        {
            SIIGBF_RESIZETOFIT = 0x00000000,
            SIIGBF_BIGGERSIZEOK = 0x00000001,
            SIIGBF_ICONONLY = 0x00000004
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr p;
            public IntPtr p2;
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(
            string pszPath,
            IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(
            IntPtr hwnd,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? propertyStore);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        public static string? GetWindowAppUserModelId(IntPtr hwnd)
        {
            IPropertyStore? store = null;
            var pv = new PROPVARIANT();
            try
            {
                int hr = SHGetPropertyStoreForWindow(hwnd, IidPropertyStore, out store);
                if (hr != 0 || store == null) return null;

                PROPERTYKEY key = PkeyAppUserModelId;
                hr = store.GetValue(ref key, out pv);
                if (hr == 0 && pv.vt == 31 && pv.p != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pv.p);
                }
            }
            catch { }
            finally
            {
                PropVariantClear(ref pv);
                if (store != null && Marshal.IsComObject(store))
                {
                    Marshal.FinalReleaseComObject(store);
                }
            }

            return null;
        }

        public static BitmapSource? GetAppIcon(
            string? aumid,
            string? exePath,
            double dpiScale,
            IntPtr fallbackHwnd = default,
            int? desiredPixelSize = null)
        {
            int pixelSize = desiredPixelSize.HasValue
                ? Math.Max(16, (int)Math.Ceiling(desiredPixelSize.Value * dpiScale))
                : Math.Max(32, (int)Math.Ceiling(32 * dpiScale));

            string baseKey = !string.IsNullOrWhiteSpace(aumid)
                ? $"AUMID:{aumid}"
                : (!string.IsNullOrWhiteSpace(exePath) ? $"EXE:{exePath}" : $"HWND:{fallbackHwnd}");
            string cacheKey = $"{pixelSize}:{baseKey}";

            lock (CacheLock)
            {
                if (IconCache.TryGetValue(cacheKey, out BitmapSource? cached))
                {
                    return cached;
                }
            }

            BitmapSource? result = null;
            if (!string.IsNullOrWhiteSpace(aumid))
            {
                result = TryGetShellItemIcon($@"shell:AppsFolder\{aumid}", pixelSize);
            }

            if (result == null && !string.IsNullOrWhiteSpace(exePath))
            {
                result = TryGetShellItemIcon(exePath, pixelSize) ?? TryExtractAssociatedExeIcon(exePath);
            }

            if (result == null && fallbackHwnd != IntPtr.Zero)
            {
                result = TryGetWindowIcon(fallbackHwnd);
            }

            if (result != null)
            {
                AddToCache(cacheKey, result);
            }

            return result;
        }

        private static BitmapSource? TryGetShellItemIcon(string parsingName, int pixelSize)
        {
            IShellItemImageFactory? factory = null;
            IntPtr hBitmap = IntPtr.Zero;

            try
            {
                int hr = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, IidShellItemImageFactory, out factory);
                if (hr != 0 || factory == null) return null;

                var size = new SIZE { cx = pixelSize, cy = pixelSize };
                hr = factory.GetImage(size, SIIGBF.SIIGBF_BIGGERSIZEOK | SIIGBF.SIIGBF_ICONONLY, out hBitmap);
                if (hr != 0 || hBitmap == IntPtr.Zero)
                {
                    hr = factory.GetImage(size, SIIGBF.SIIGBF_RESIZETOFIT, out hBitmap);
                }

                if (hr == 0 && hBitmap != IntPtr.Zero)
                {
                    BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    NativeMethods.DeleteObject(hBitmap);
                }
                if (factory != null && Marshal.IsComObject(factory))
                {
                    Marshal.FinalReleaseComObject(factory);
                }
            }

            return null;
        }

        private static BitmapSource? TryExtractAssociatedExeIcon(string exePath)
        {
            try
            {
                using DrawingIcon? icon = DrawingIcon.ExtractAssociatedIcon(exePath);
                if (icon == null) return null;

                BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            catch
            {
                return null;
            }
        }

        private static BitmapSource? TryGetWindowIcon(IntPtr hwnd)
        {
            const uint WM_GETICON = 0x007F;
            IntPtr hIcon = NativeMethods.SendMessage(hwnd, WM_GETICON, new IntPtr(1), IntPtr.Zero);
            if (hIcon == IntPtr.Zero)
            {
                hIcon = NativeMethods.SendMessage(hwnd, WM_GETICON, IntPtr.Zero, IntPtr.Zero);
            }

            if (hIcon != IntPtr.Zero)
            {
                try
                {
                    BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                        hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static void AddToCache(string key, BitmapSource bmp)
        {
            lock (CacheLock)
            {
                if (IconCache.ContainsKey(key)) return;

                while (IconCache.Count >= MaxCacheEntries && CacheOrder.Count > 0)
                {
                    string oldest = CacheOrder.Dequeue();
                    IconCache.Remove(oldest);
                }

                IconCache[key] = bmp;
                CacheOrder.Enqueue(key);
            }
        }
    }
}
