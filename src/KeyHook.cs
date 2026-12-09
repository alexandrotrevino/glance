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
        const uint VK_SPACE = 0x20, VK_ESCAPE = 0x1B, VK_RETURN = 0x0D, VK_F2 = 0x71, VK_C = 0x43, VK_R = 0x52;
        const int TypeAheadMs = 900;

        public volatile bool PreviewVisible;
        /// <summary>True while the preview shows a picture that the shell can rotate, so R means "rotate".</summary>
        public volatile bool RotatableShowing;
        /// <summary>True while a preview opened with the clipboard hotkey is up: Esc closes it from any app.</summary>
        public volatile bool AnywhereMode;
        public IntPtr PreviewHwnd;

        public Action<IntPtr> SpacePressed;      // Explorer window handle
        public Action CloseRequested;
        public Action SelectionMayHaveChanged;
        public Action OpenWithRequested;         // Ctrl+Enter
        public Action CopyPathRequested;         // Ctrl+Shift+C
        public Action CopyTextRequested;         // Ctrl+Alt+C
        public Action<bool> RotateRequested;     // Alt+R (true) or Alt+Shift+R (false): clockwise?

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
                    if (fg == PreviewHwnd || AnywhereMode || IsFileListFocused(fg))
                    {
                        swallowUpVk = vk;
                        Fire(CloseRequested);
                        return true;
                    }
                }
                else if (fg == PreviewHwnd || IsFileListFocused(fg))
                {
                    if (PreviewKey(vk)) return true;
                    Fire(SelectionMayHaveChanged);   // arrows, Home/End, Delete, type-ahead
                }
                else if (IsExplorerWindow(fg)) Fire(SelectionMayHaveChanged);
            }

            if ((vk >= 0x30 && vk <= 0x5A) || (vk >= 0x60 && vk <= 0x6F) || (vk >= 0xBA && vk <= 0xE2))
                lastTypeTick = Environment.TickCount;
            return false;
        }

        /// <summary>
        /// Keys with a meaning while a preview is up and Explorer's file list has focus. Returns true to swallow.
        /// Explorer keeps keyboard focus the whole time, so Enter, Ctrl+C, Delete and F2 already reach it and do
        /// their usual thing to the selected file; Glance only gets out of the way (closes) where the preview
        /// would hide or outlive what Explorer does next.
        /// </summary>
        bool PreviewKey(uint vk)
        {
            bool ctrl = KeyDown(0x11), shift = KeyDown(0x10), alt = KeyDown(0x12), win = KeyDown(0x5B) || KeyDown(0x5C);
            if (win) return false;

            if (vk == VK_RETURN)
            {
                if (ctrl && !shift && !alt) { swallowUpVk = vk; Fire(OpenWithRequested); return true; }
                if (!ctrl && !alt) Fire(CloseRequested);   // Explorer opens the file; the preview should not linger over it
                return false;
            }
            if (vk == VK_F2 && !ctrl && !alt) { Fire(CloseRequested); return false; }   // Explorer's rename box sits under the preview
            if (vk == VK_C && ctrl)
            {
                // Plain Ctrl+C is left to Explorer, which copies the file itself.
                if (shift && !alt) { swallowUpVk = vk; Fire(CopyPathRequested); return true; }
                if (alt && !shift) { swallowUpVk = vk; Fire(CopyTextRequested); return true; }
                return false;
            }
            if (vk == VK_R && RotatableShowing && Settings.RotateKeys && alt && !ctrl)
            {
                swallowUpVk = vk;
                // Explorer saw Alt go down but will never see the R. Without another key in between, releasing Alt
                // would look like a lone Alt tap and move focus to the menu bar / ribbon key tips.
                InjectMaskKey();
                Action<bool> rr = RotateRequested;
                if (rr != null) rr(!shift);
                return true;
            }
            return false;
        }

        static bool KeyDown(int vk) { return Native.GetAsyncKeyState(vk) < 0; }

        static void Fire(Action a) { if (a != null) a(); }

        static bool ModifierDown()
        {
            return Native.GetAsyncKeyState(0x10) < 0 || Native.GetAsyncKeyState(0x11) < 0 || Native.GetAsyncKeyState(0x12) < 0
                || Native.GetAsyncKeyState(0x5B) < 0 || Native.GetAsyncKeyState(0x5C) < 0;
        }

        public static bool IsExplorerWindow(IntPtr hwnd)
        {
            string c = Native.ClassName(hwnd);
            if (c == "CabinetWClass" || c == "ExploreWClass" || c == "Progman" || c == "WorkerW") return true;
            return c == "#32770" && Settings.Dialogs && IsFileDialog(hwnd);
        }

        /// <summary>An Open or Save dialog: a standard dialog that hosts a shell file list.</summary>
        public static bool IsFileDialog(IntPtr hwnd)
        {
            bool found = false;
            Native.EnumChildWindows(hwnd, delegate(IntPtr h, IntPtr l)
            {
                if (Native.ClassName(h) == "SHELLDLL_DefView") { found = true; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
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

        /// <summary>A key with no meaning (VK 0xE8 is unassigned), sent so a held Alt does not count as a lone tap.</summary>
        static void InjectMaskKey()
        {
            Native.INPUT[] inp = new Native.INPUT[2];
            for (int i = 0; i < 2; i++)
            {
                inp[i].type = 1;
                inp[i].u.ki.wVk = 0xE8;
                inp[i].u.ki.dwFlags = i == 0 ? 0u : 2u;
                inp[i].u.ki.dwExtraInfo = Magic;
            }
            Native.SendInput(2, inp, Marshal.SizeOf(typeof(Native.INPUT)));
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
