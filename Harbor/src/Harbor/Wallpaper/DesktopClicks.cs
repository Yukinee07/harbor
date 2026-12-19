using System.Runtime.InteropServices;
using System.Windows.Threading;
using Harbor.Interop;

namespace Harbor.Wallpaper;

/// <summary>
/// Gives the desktop its clicks. On Windows 11's raised desktop the icon layer lets the mouse through wherever there's no icon,
/// and what's behind it (the live wallpaper, or the desktop window itself) does nothing with a click, so there was no right-click
/// menu. This is an invisible window just under the icons that passes mouse buttons on to the icon list, which does the rest.
/// </summary>
/// <remarks>
/// It has a thread of its own because a child of Explorer's window shares that window's input queue, and neither the dock nor the
/// renderer should ever be tied to Explorer that way. The thread only posts messages, so it can't hold Explorer up either.
/// </remarks>
internal sealed class DesktopClicks : IDisposable
{
    const int FirstButtonMessage = 0x0201, LastButtonMessage = 0x0209; // left, right and middle: down, up and double-click

    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd, ref Native.POINT pt);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref Native.POINT pt);

    sealed class Layer : NativeWindow
    {
        public void Open(Native.RECT r)
        {
            // Nothing is ever drawn, so it has no bitmap. Fully opaque as far as the mouse goes, and invisible to the eye.
            Create("HarborDesktopClicks", Native.WS_POPUP, Native.WS_EX_LAYERED | Native.WS_EX_NOREDIRECTIONBITMAP,
                r.Left, r.Top, r.Width, r.Height, IntPtr.Zero, "Harbor Desktop Clicks");
            Native.SetLayeredWindowAttributes(Handle, 0, 255, 0x2 /* LWA_ALPHA */);
        }

        protected override bool WndProc(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (msg == Native.WM_ERASEBKGND) { result = (IntPtr)1; return true; }
            if (msg is < FirstButtonMessage or > LastButtonMessage) return false;
            var icons = IconList();
            if (icons == IntPtr.Zero) return false;
            var pt = new Native.POINT { X = Native.LoWord(lParam), Y = Native.HiWord(lParam) };
            ClientToScreen(Handle, ref pt);
            ScreenToClient(icons, ref pt);
            Native.PostMessage(icons, msg, wParam, (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF)));
            return true;
        }
    }

    readonly Thread _thread;
    Dispatcher? _dispatcher;
    Layer? _layer;

    public DesktopClicks()
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            // Explorer restarting takes the layer with it, and screens changing moves the desktop, so keep looking.
            var check = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            check.Tick += (_, _) => Check();
            check.Start();
            _dispatcher.BeginInvoke(Check);
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Harbor desktop clicks" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
    }

    static IntPtr Desktop()
    {
        var progman = Native.GetShellWindow();
        // Only the raised desktop lets clicks through; older ones take them without help.
        return progman != IntPtr.Zero && (Native.GetExStyle(progman) & Native.WS_EX_NOREDIRECTIONBITMAP) != 0 ? progman : IntPtr.Zero;
    }

    static IntPtr IconLayer(IntPtr desktop) => Native.FindWindowEx(desktop, IntPtr.Zero, "SHELLDLL_DefView", null);

    static IntPtr IconList()
    {
        var layer = IconLayer(Native.GetShellWindow());
        return layer == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(layer, IntPtr.Zero, "SysListView32", null);
    }

    void Check()
    {
        try
        {
            var desktop = Desktop();
            var icons = desktop == IntPtr.Zero ? IntPtr.Zero : IconLayer(desktop);
            if (icons == IntPtr.Zero || !Native.GetWindowRect(desktop, out var r)) return;
            bool alive = _layer != null && Native.IsWindow(_layer.Handle);
            if (alive && Native.GetWindowRect(_layer!.Handle, out var now) && now.Left == r.Left && now.Top == r.Top && now.Right == r.Right && now.Bottom == r.Bottom) return;
            if (!alive)
            {
                _layer = new Layer();
                _layer.Open(r);
                uint style = Native.GetStyle(_layer.Handle);
                Native.SetWindowLongPtr(_layer.Handle, Native.GWL_STYLE, (IntPtr)((style & ~Native.WS_POPUP) | Native.WS_CHILD));
                if (Native.SetParent(_layer.Handle, desktop) == IntPtr.Zero)
                {
                    // Not attached, it would be an ordinary window the size of every screen. Never show that; try again next time.
                    Log.Warn("Could not attach to the desktop, so its clicks aren't being passed on yet");
                    _layer.Dispose();
                    _layer = null;
                    return;
                }
                Log.Info("Desktop clicks are being passed to the icons");
            }
            Native.SetWindowPos(_layer!.Handle, icons, 0, 0, r.Width, r.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW | Native.SWP_FRAMECHANGED);
        }
        catch (Exception ex) { Log.Error("Desktop clicks", ex); }
    }

    public void Dispose()
    {
        // Destroying a child of Explorer's window waits on Explorer. Don't wait for longer than a second in case it has hung:
        // the taskbar is still to be put back, and the window goes when the process does.
        _dispatcher?.BeginInvoke(() =>
        {
            _layer?.Dispose();
            _dispatcher.InvokeShutdown();
        });
        _thread.Join(1000);
    }
}
