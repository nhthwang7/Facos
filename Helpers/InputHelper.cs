using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TopBar.Helpers
{
    /// <summary>
    /// Giả lập phím bấm an toàn qua SendInput (nhả phím bổ trợ, gửi Ctrl+C, mở Start bằng Win).
    /// </summary>
    public static class InputHelper
    {
        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_MENU = 0x12; // Alt
        public const ushort VK_LSHIFT = 0xA0;
        public const ushort VK_RSHIFT = 0xA1;
        public const ushort VK_LCONTROL = 0xA2;
        public const ushort VK_RCONTROL = 0xA3;
        public const ushort VK_LMENU = 0xA4;
        public const ushort VK_RMENU = 0xA5;
        public const ushort VK_LWIN = 0x5B;
        public const ushort VK_RWIN = 0x5C;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_SPACE = 0x20;
        public const ushort VK_B = 0x42;
        public const ushort VK_C = 0x43;
        public const ushort VK_N = 0x4E;
        public const ushort VK_P = 0x50;

        /// <summary>
        /// Nhả toàn bộ các phím bổ trợ đang giữ (Alt/Shift/Ctrl/Win) để Ctrl+C giả không bị biến dạng.
        /// </summary>
        public static void ReleaseModifierKeys()
        {
            ushort[] mods =
            {
                VK_LMENU, VK_RMENU, VK_MENU,
                VK_LSHIFT, VK_RSHIFT, VK_SHIFT,
                VK_LCONTROL, VK_RCONTROL, VK_CONTROL,
                VK_LWIN, VK_RWIN
            };

            var inputs = new List<NativeMethods.INPUT>();
            foreach (ushort vk in mods)
            {
                if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0)
                {
                    inputs.Add(CreateKeyInput(vk, keyUp: true));
                }
            }

            if (inputs.Count > 0)
            {
                NativeMethods.INPUT[] arr = inputs.ToArray();
                NativeMethods.SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeMethods.INPUT>());
            }
        }

        /// <summary>
        /// Gửi tổ hợp Ctrl+C vào cửa sổ đang có tiêu điểm.
        /// </summary>
        public static void SendCtrlC()
        {
            var inputs = new[]
            {
                CreateKeyInput(VK_CONTROL, keyUp: false),
                CreateKeyInput(VK_C, keyUp: false),
                CreateKeyInput(VK_C, keyUp: true),
                CreateKeyInput(VK_CONTROL, keyUp: true)
            };

            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        }

        /// <summary>
        /// Nhấn và nhả phím Windows trái (VK_LWIN) để mở Start Menu.
        /// </summary>
        public static void PressWindowsKey()
        {
            var inputs = new[]
            {
                CreateKeyInput(VK_LWIN, keyUp: false),
                CreateKeyInput(VK_LWIN, keyUp: true)
            };

            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        }

        /// <summary>
        /// Gửi tổ hợp Ctrl+N vào cửa sổ đang có tiêu điểm để mở cửa sổ/tài liệu mới.
        /// </summary>
        public static void SendCtrlN()
        {
            ReleaseModifierKeys();
            var inputs = new[]
            {
                CreateKeyInput(VK_CONTROL, keyUp: false),
                CreateKeyInput(VK_N, keyUp: false),
                CreateKeyInput(VK_N, keyUp: true),
                CreateKeyInput(VK_CONTROL, keyUp: true)
            };

            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        }

        /// <summary>
        /// Gửi Win + P để mở chế độ trình chiếu / mở rộng màn hình.
        /// </summary>
        public static void PressWinPlusP() => SendWinCombo(VK_P);

        /// <summary>
        /// Gửi Win + N để mở Trung tâm thông báo của Windows 10/11.
        /// </summary>
        public static void PressWinPlusN() => SendWinCombo(VK_N);

        /// <summary>
        /// Gửi Win + Space để chuyển nhanh ngôn ngữ bàn phím (VIE / ENG).
        /// </summary>
        public static void PressWinPlusSpace() => SendWinCombo(VK_SPACE);

        /// <summary>
        /// Gửi Win + B rồi Enter để bật khay hệ thống ẩn của Windows.
        /// </summary>
        public static void PressWinPlusBEnter()
        {
            SendWinCombo(VK_B);
            var enter = new[]
            {
                CreateKeyInput(VK_RETURN, keyUp: false),
                CreateKeyInput(VK_RETURN, keyUp: true)
            };
            NativeMethods.SendInput((uint)enter.Length, enter, Marshal.SizeOf<NativeMethods.INPUT>());
        }

        private static void SendWinCombo(ushort vk)
        {
            var inputs = new[]
            {
                CreateKeyInput(VK_LWIN, keyUp: false),
                CreateKeyInput(vk, keyUp: false),
                CreateKeyInput(vk, keyUp: true),
                CreateKeyInput(VK_LWIN, keyUp: true)
            };

            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        }

        private static NativeMethods.INPUT CreateKeyInput(ushort vk, bool keyUp)
        {
            uint flags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0;
            if (vk == VK_LWIN || vk == VK_RWIN || vk == VK_RMENU || vk == VK_RCONTROL)
            {
                flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
            }

            return new NativeMethods.INPUT
            {
                Type = NativeMethods.INPUT_KEYBOARD,
                Data = new NativeMethods.INPUTUNION
                {
                    Keyboard = new NativeMethods.KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = 0,
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = System.IntPtr.Zero
                    }
                }
            };
        }
    }
}
