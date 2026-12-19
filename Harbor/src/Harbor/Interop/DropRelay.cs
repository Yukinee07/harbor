using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Harbor.Interop;

/// <summary>Something under the pointer during a drag.</summary>
/// <param name="Key">Says whether the pointer is still on the same thing.</param>
/// <param name="ShellPath">A folder, program or the Recycle Bin that can take the drop itself, or null.</param>
/// <param name="Rest">Run once after resting here, to bring up the window so the drop can go into it.</param>
/// <param name="Highlight">Told true as the drag arrives and false as it leaves.</param>
internal sealed record DropSpot(string Key, string? ShellPath, Action? Rest, Action<bool>? Highlight = null);

/// <summary>
/// Lets files be dragged onto one of Harbor's windows. Drops are handed to Windows' own handler for whatever is under the
/// pointer, so moving, copying, the Ctrl and Shift keys and every prompt work exactly as they do in File Explorer.
/// </summary>
internal sealed class DropRelay : DropRelay.IDropTarget, IDisposable
{
    public const int RestMs = 600;
    const uint EffectNone = 0, EffectCopy = 1, EffectMove = 2, EffectLink = 4;

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropTarget
    {
        [PreserveSig] int DragEnter(IntPtr data, uint keys, Native.POINT pt, ref uint effect);
        [PreserveSig] int DragOver(uint keys, Native.POINT pt, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(IntPtr data, uint keys, Native.POINT pt, ref uint effect);
    }

    /// <summary>Draws the picture of the dragged files over our window, as it is over Explorer's.</summary>
    [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropTargetHelper
    {
        [PreserveSig] int DragEnter(IntPtr hwnd, IntPtr data, ref Native.POINT pt, uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int DragOver(ref Native.POINT pt, uint effect);
        [PreserveSig] int Drop(IntPtr data, ref Native.POINT pt, uint effect);
        [PreserveSig] int Show(bool show);
    }

    [DllImport("ole32.dll")] static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] static extern int RegisterDragDrop(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] IDropTarget target);
    [DllImport("ole32.dll")] static extern int RevokeDragDrop(IntPtr hwnd);

    readonly IntPtr _hwnd;
    readonly Func<Native.POINT, DropSpot?> _find;
    readonly DispatcherTimer _rest = new() { Interval = TimeSpan.FromMilliseconds(RestMs) };
    readonly IDropTargetHelper? _picture;
    IntPtr _data;
    uint _allowed;
    DropSpot? _spot;
    IDropTarget? _shell;
    uint _shellEffect;

    public DropRelay(IntPtr hwnd, Func<Native.POINT, DropSpot?> find)
    {
        _hwnd = hwnd;
        _find = find;
        _rest.Tick += (_, _) => { _rest.Stop(); _spot?.Rest?.Invoke(); };
        OleInitialize(IntPtr.Zero);
        try { _picture = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0"))!) as IDropTargetHelper; }
        catch (Exception ex) { Log.Warn("No drag pictures: " + ex.Message); }
        // WPF claims every one of its windows for its own drag and drop, and only one handler is allowed.
        RevokeDragDrop(hwnd);
        int hr = RegisterDragDrop(hwnd, this);
        if (hr < 0) Log.Warn($"RegisterDragDrop failed: 0x{hr:X8}");
    }

    public int DragEnter(IntPtr data, uint keys, Native.POINT pt, ref uint effect) => Guard(ref effect, (ref uint e) =>
    {
        End();
        _data = data;
        Marshal.AddRef(_data);
        _allowed = e;
        e = Move(keys, pt);
        _picture?.DragEnter(_hwnd, data, ref pt, e);
    });

    public int DragOver(uint keys, Native.POINT pt, ref uint effect) => Guard(ref effect, (ref uint e) =>
    {
        _allowed = e;
        e = Move(keys, pt);
        _picture?.DragOver(ref pt, e);
    });

    public int DragLeave()
    {
        uint none = 0;
        return Guard(ref none, (ref uint e) => { _picture?.DragLeave(); End(); });
    }

    public int Drop(IntPtr data, uint keys, Native.POINT pt, ref uint effect) => Guard(ref effect, (ref uint e) =>
    {
        uint allowed = e;
        Move(keys, pt);
        _rest.Stop();
        _picture?.Drop(data, ref pt, _shellEffect);
        var spot = _spot;
        if (_shell != null && _shellEffect != EffectNone)
        {
            var shell = _shell;
            _shell = null; // a drop ends the visit, so it isn't told the pointer left as well
            e = allowed;
            int hr = shell.Drop(data, keys, pt, ref e);
            if (hr < 0) { Log.Warn($"Drop on {spot?.ShellPath} failed: 0x{hr:X8}"); e = EffectNone; }
            Marshal.ReleaseComObject(shell);
        }
        else
        {
            // Nothing here can take the files, so show the window they were probably meant for. Saying "none" matters: it
            // tells the app they came from that nothing was moved, so it won't delete its copy.
            e = EffectNone;
            if (spot?.Rest is { } rest) Dispatcher.CurrentDispatcher.BeginInvoke(rest);
        }
        End();
    });

    /// <summary>Follows the pointer and returns what dropping here would do.</summary>
    uint Move(uint keys, Native.POINT pt)
    {
        var spot = _find(pt);
        if (spot?.Key != _spot?.Key)
        {
            LeaveSpot();
            _spot = spot;
            spot?.Highlight?.Invoke(true);
            if (spot?.ShellPath is { } path && _data != IntPtr.Zero && ShellInterop.GetDropTarget(path) is { } target)
            {
                _shell = target;
                _shellEffect = _allowed;
                if (_shell.DragEnter(_data, keys, pt, ref _shellEffect) < 0) _shellEffect = EffectNone;
            }
            if (spot?.Rest != null) _rest.Start();
        }
        else if (_shell != null)
        {
            _shellEffect = _allowed;
            if (_shell.DragOver(keys, pt, ref _shellEffect) < 0) _shellEffect = EffectNone;
        }
        if (_shellEffect != EffectNone) return _shellEffect;
        if (_spot?.Rest == null) return EffectNone;
        // Waiting here opens the window, so don't show the blocked sign.
        return (_allowed & EffectLink) != 0 ? EffectLink : (_allowed & EffectCopy) != 0 ? EffectCopy : _allowed & EffectMove;
    }

    void LeaveSpot()
    {
        _rest.Stop();
        _spot?.Highlight?.Invoke(false);
        _spot = null;
        _shellEffect = EffectNone;
        if (_shell is not { } shell) return;
        _shell = null;
        shell.DragLeave();
        Marshal.ReleaseComObject(shell);
    }

    void End()
    {
        LeaveSpot();
        if (_data != IntPtr.Zero) Marshal.Release(_data);
        _data = IntPtr.Zero;
    }

    delegate void Step(ref uint effect);

    /// <summary>The app being dragged from is waiting on these calls, so nothing may escape into it.</summary>
    static int Guard(ref uint effect, Step step)
    {
        try { step(ref effect); }
        catch (Exception ex)
        {
            Log.Error("Drag and drop", ex);
            effect = EffectNone;
        }
        return 0;
    }

    public void Dispose()
    {
        End();
        RevokeDragDrop(_hwnd);
    }
}
