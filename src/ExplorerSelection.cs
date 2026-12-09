using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Glance
{
    /// <summary>Finds the item selected in a given Explorer window (active tab) or on the desktop.</summary>
    static class ExplorerSelection
    {
        static readonly Guid CLSID_ShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        static Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        static Guid IID_IShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");

        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IShellWindows
        {
            int Count { get; }
            [return: MarshalAs(UnmanagedType.IDispatch)] object Item([In] object index);
            [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
            void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int cookie);
            void RegisterPending(int threadId, ref object loc, ref object locRoot, int swClass, out int cookie);
            void Revoke(int cookie);
            void OnNavigate(int cookie, ref object loc);
            void OnActivated(int cookie, bool active);
            [return: MarshalAs(UnmanagedType.IDispatch)] object FindWindowSW(ref object loc, ref object locRoot, int swClass, out int hwnd, int options);
        }

        [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IOleServiceProvider
        {
            [PreserveSig] int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        // Only the IOleWindow part of IShellBrowser is needed.
        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellBrowser
        {
            [PreserveSig] int GetWindow(out IntPtr hwnd);
        }

        public static string GetSelectedPath(IntPtr fg)
        {
            try { return Query(fg); }
            catch { return null; }
        }

        static string Query(IntPtr fg)
        {
            string cls = Native.ClassName(fg);
            if (cls == "#32770") return Settings.Dialogs ? DialogSelection.Get(fg) : null;
            IShellWindows sw = (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_ShellWindows));
            object doc = null;
            try
            {
                if (cls == "Progman" || cls == "WorkerW")
                {
                    object loc = 0, root = null;
                    int hwnd;
                    object desk = sw.FindWindowSW(ref loc, ref root, 8 /*SWC_DESKTOP*/, out hwnd, 1 /*SWFO_NEEDDISPATCH*/);
                    if (desk == null) return null;
                    doc = Com.Get(desk, "Document");
                    Com.Release(desk);
                }
                else
                {
                    // With tabs, every tab is its own shell window sharing one top-level handle.
                    IntPtr tab = Native.FindWindowEx(fg, IntPtr.Zero, "ShellTabWindowClass", null);
                    int n = sw.Count;
                    for (int i = 0; i < n && doc == null; i++)
                    {
                        object w = null;
                        try
                        {
                            w = sw.Item(i);
                            if (w == null) continue;
                            if (Convert.ToInt64(Com.Get(w, "HWND")) != fg.ToInt64()) continue;
                            if (tab != IntPtr.Zero && !IsTab(w, tab)) continue;
                            doc = Com.Get(w, "Document");
                        }
                        catch { }
                        finally { Com.Release(w); }
                    }
                }
                return doc == null ? null : PathFrom(doc);
            }
            finally
            {
                Com.Release(doc);
                Com.Release(sw);
            }
        }

        /// <summary>Diagnostics: every shell window, which tab it is, and what is selected in it. Read-only.</summary>
        public static string Diagnose()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            IShellWindows sw = (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_ShellWindows));
            int n = sw.Count;
            sb.AppendLine("shell windows: " + n);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    object w = sw.Item(i);
                    if (w == null) { sb.AppendLine("  [" + i + "] null"); continue; }
                    IntPtr top = new IntPtr(Convert.ToInt64(Com.Get(w, "HWND")));
                    IntPtr firstTab = Native.FindWindowEx(top, IntPtr.Zero, "ShellTabWindowClass", null);
                    string browser = "n/a";
                    IOleServiceProvider sp = w as IOleServiceProvider;
                    object o = null;
                    int hr = sp == null ? -1 : sp.QueryService(ref SID_STopLevelBrowser, ref IID_IShellBrowser, out o);
                    if (hr == 0 && o != null) { IntPtr h; int hr2 = ((IShellBrowser)o).GetWindow(out h); browser = hr2 == 0 ? "0x" + h.ToInt64().ToString("X") : "GetWindow hr=0x" + hr2.ToString("X"); }
                    else browser = "QueryService hr=0x" + hr.ToString("X");
                    string sel;
                    try
                    {
                        object doc = Com.Get(w, "Document");
                        object items = Com.Call(doc, "SelectedItems");
                        sel = Convert.ToInt32(Com.Get(items, "Count")) + " selected, PathFrom=" + (PathFrom(doc) == null ? "(null)" : "ok");
                    }
                    catch (Exception ex) { sel = "ERROR " + (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message; }
                    sb.AppendLine(string.Format("  [{0}] top=0x{1:X} class={2} firstTabChild=0x{3:X} browserHwnd={4} isActiveTabByOurRule={5} | {6} | Query(top)={7}",
                        i, top.ToInt64(), Native.ClassName(top), firstTab.ToInt64(), browser,
                        browser == "0x" + firstTab.ToInt64().ToString("X"), sel, GetSelectedPath(top) == null ? "(null)" : "ok"));
                }
                catch (Exception ex) { sb.AppendLine("  [" + i + "] ERROR " + (ex.InnerException ?? ex).Message); }
            }
            return sb.ToString();
        }

        static bool IsTab(object window, IntPtr tab)
        {
            IOleServiceProvider sp = window as IOleServiceProvider;
            if (sp == null) return true;
            object o;
            if (sp.QueryService(ref SID_STopLevelBrowser, ref IID_IShellBrowser, out o) != 0 || o == null) return true;
            try
            {
                IntPtr h;
                if (((IShellBrowser)o).GetWindow(out h) != 0) return true;
                return h == tab;
            }
            finally { Com.Release(o); }
        }

        static string PathFrom(object doc)
        {
            object sel = Com.Call(doc, "SelectedItems");
            object item = null;
            try
            {
                int count = Convert.ToInt32(Com.Get(sel, "Count"));
                if (count == 0) return null;
                if (count > 1) { try { item = Com.Get(doc, "FocusedItem"); } catch { } }
                if (item == null) item = Com.Call(sel, "Item", 0);
                string p = Com.Get(item, "Path") as string;
                if (string.IsNullOrEmpty(p) || p.StartsWith("::")) return null;
                return File.Exists(p) || Directory.Exists(p) ? p : null;
            }
            finally
            {
                Com.Release(item);
                Com.Release(sel);
            }
        }
    }
}
