using System.Runtime.InteropServices;

namespace Harbor.Interop;

/// <summary>Finds which folder a File Explorer window is showing, so files can be dropped into it from the dock.</summary>
internal static class ExplorerWindows
{
    [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, out IntPtr ppv);
    }

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleWindow
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(bool enter);
    }

    public static bool IsFolderWindow(IntPtr hwnd) => Native.GetWindowClass(hwnd) == "CabinetWClass";

    static IntPtr s_window;
    static string? s_path;
    static long s_when;

    /// <summary>The folder in the window's current tab, or null. Asked of Explorer, with a limit in case it's busy.</summary>
    public static string? FolderOf(IntPtr hwnd)
    {
        // A drag asks this on every movement, and the answer rarely changes during one.
        if (hwnd == s_window && Environment.TickCount64 - s_when < 2000) return s_path;
        string? path = null;
        try
        {
            var lookup = Task.Run(() => Lookup(hwnd));
            if (lookup.Wait(500)) path = lookup.Result;
        }
        catch (Exception ex) { Log.Warn("Could not ask Explorer for a folder: " + ex.GetBaseException().Message); }
        (s_window, s_path, s_when) = (hwnd, path, Environment.TickCount64);
        return path;
    }

    static string? Lookup(IntPtr hwnd)
    {
        // Every tab is listed separately under the same window. The one in front is first among the tab windows.
        IntPtr activeTab = Native.FindWindowEx(hwnd, IntPtr.Zero, "ShellTabWindowClass", null);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        string? only = null;
        int tabs = 0;
        foreach (dynamic window in shell.Windows())
        {
            try
            {
                if (window == null || (long)window.HWND != hwnd.ToInt64()) continue;
                string path = window.Document.Folder.Self.Path;
                tabs++;
                only = path;
                if (activeTab != IntPtr.Zero && TabOf(window) == activeTab) return path;
            }
            catch { } // a window that's closing, or one that isn't showing a folder
        }
        return tabs == 1 ? only : null;
    }

    static IntPtr TabOf(object window)
    {
        if (window is not IServiceProvider provider) return IntPtr.Zero;
        var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
        var iid = typeof(IOleWindow).GUID;
        if (provider.QueryService(ref service, ref iid, out IntPtr p) < 0 || p == IntPtr.Zero) return IntPtr.Zero;
        try { return ((IOleWindow)Marshal.GetObjectForIUnknown(p)).GetWindow(out var tab) >= 0 ? tab : IntPtr.Zero; }
        finally { Marshal.Release(p); }
    }
}
