using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Glance
{
    /// <summary>
    /// Low-level keyboard hook on its own thread, so nothing the preview does can ever delay typing.
    /// The callback only does a handful of cheap window queries and hands everything else off.
    /// </summary>
    sealed class KeyHook
    {
        static readonly IntPtr Magic = new IntPtr(0x474C4E43);
        const uint VK_SPACE = 0x20, VK_ESCAPE = 0x1B;
        const int TypeAheadMs = 900;

        public volatile bool PreviewVisible;
        public IntPtr PreviewHwnd;

        public Action<IntPtr> SpacePressed;      // Explorer window handle
        public Action CloseRequested;
        public Action SelectionMayHaveChanged;

        Native.HookProc proc;
        IntPtr hook;
        uint swallowUpVk;
        int lastTypeTick = Environment.TickCount - 10000;

        public void Start()
        {
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "Glance.KeyHook";
            t.Start();
        }

        void Run()
        {
            proc = Callback;
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            Native.MSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try { if (Handle((int)wParam, lParam)) return new IntPtr(1); }
                catch { }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        /// <summary>Returns true to swallow the key.</summary>
        bool Handle(int msg, IntPtr lParam)
        {
            Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
            if ((k.flags & 0x10) != 0 && k.dwExtraInfo == Magic) return false;   // our own re-injected space
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            uint vk = k.vkCode;

            if (!down)
            {
                if (vk == swallowUpVk) { swallowUpVk = 0; return true; }
                return false;
            }
            if (vk == swallowUpVk) return true;   // auto-repeat of a key we already took

            if (vk == VK_SPACE)
            {
                if (ModifierDown()) return false;
                // A space typed right after letters is type-ahead search ("my file"), not a preview request.
                if (unchecked(Environment.TickCount - lastTypeTick) < TypeAheadMs) return false;
                IntPtr fg = Native.GetForegroundWindow();
                if (PreviewVisible)
                {
                    if (fg != PreviewHwnd && !IsFileListFocused(fg)) return false;
                    swallowUpVk = vk;
                    Fire(CloseRequested);
                    return true;
                }
                if (!IsFileListFocused(fg)) return false;
                swallowUpVk = vk;
                Action<IntPtr> sp = SpacePressed;
                if (sp != null) sp(fg);
                return true;
            }

            if (PreviewVisible)
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (vk == VK_ESCAPE)
                {
                    if (fg == PreviewHwnd || IsFileListFocused(fg))
                    {
                        swallowUpVk = vk;
                        Fire(CloseRequested);
                        return true;
                    }
                }
                else if (IsExplorerWindow(fg)) Fire(SelectionMayHaveChanged);   // arrows, Home/End, type-ahead
            }

            if ((vk >= 0x30 && vk <= 0x5A) || (vk >= 0x60 && vk <= 0x6F) || (vk >= 0xBA && vk <= 0xE2))
                lastTypeTick = Environment.TickCount;
            return false;
        }

        static void Fire(Action a) { if (a != null) a(); }

        static bool ModifierDown()
        {
            return Native.GetAsyncKeyState(0x10) < 0 || Native.GetAsyncKeyState(0x11) < 0 || Native.GetAsyncKeyState(0x12) < 0
                || Native.GetAsyncKeyState(0x5B) < 0 || Native.GetAsyncKeyState(0x5C) < 0;
        }

        public static bool IsExplorerWindow(IntPtr hwnd)
        {
            string c = Native.ClassName(hwnd);
            return c == "CabinetWClass" || c == "ExploreWClass" || c == "Progman" || c == "WorkerW";
        }

        /// <summary>
        /// True only when keyboard focus is on the file list itself: not a rename box, the address bar,
        /// the search box, the navigation tree, or a menu.
        /// </summary>
        public static bool IsFileListFocused(IntPtr fg)
        {
            if (!IsExplorerWindow(fg)) return false;
            Native.GUITHREADINFO gti = new Native.GUITHREADINFO();
            gti.cbSize = Marshal.SizeOf(typeof(Native.GUITHREADINFO));
            if (!Native.GetGUIThreadInfo(Native.GetWindowThreadProcessId(fg, IntPtr.Zero), ref gti)) return false;
            if ((gti.flags & (0x2 | 0x4 | 0x8 | 0x10)) != 0) return false;   // move/size or any menu mode
            if (gti.hwndCaret != IntPtr.Zero || gti.hwndFocus == IntPtr.Zero) return false;
            string fc = Native.ClassName(gti.hwndFocus);
            if (fc != "DirectUIHWND" && fc != "SysListView32") return false;
            return Native.ClassName(Native.GetParent(gti.hwndFocus)) == "SHELLDLL_DefView";
        }

        /// <summary>Gives Explorer back a space we swallowed but had no use for.</summary>
        public static void InjectSpace()
        {
            Native.INPUT[] inp = new Native.INPUT[2];
            for (int i = 0; i < 2; i++)
            {
                inp[i].type = 1;
                inp[i].u.ki.wVk = (ushort)VK_SPACE;
                inp[i].u.ki.dwFlags = i == 0 ? 0u : 2u;
                inp[i].u.ki.dwExtraInfo = Magic;
            }
            Native.SendInput(2, inp, Marshal.SizeOf(typeof(Native.INPUT)));
        }
    }
}
