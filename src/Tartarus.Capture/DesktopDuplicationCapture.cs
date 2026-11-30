using System.Runtime.InteropServices;
using Tartarus.Vision;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Tartarus.Capture;

/// <summary>A capture of the screen where the game is: what's over the game comes along, so the app's windows are left out of it.</summary>
public interface IScreenCapture : IGameCapture
{
    /// <summary>Another window stood over the game at the last grab: no frame came of it.</summary>
    bool Covered { get; }

    /// <summary>A window of ours that stays out of the copies (Windows 10 2004 and later can do that): it covers nothing.</summary>
    void Ignore(IntPtr window);

    /// <summary>A window of ours that's taken off the screen for each copy: it blinks, but isn't in the frames.</summary>
    void CloakForCopies(IntPtr window);
}

/// <summary>
/// The game's client area cut out of the monitor's picture by DXGI Desktop Duplication. Unlike Windows.Graphics.Capture,
/// Windows draws no yellow border around the game for it. The desktop image comes without the cursor; windows over the game
/// would come along, so no frame is made while one is there (as with <see cref="ScreenCopyCapture"/>).
/// </summary>
public sealed unsafe class DesktopDuplicationCapture : IScreenCapture
{
    private const int WAIT_TIMEOUT = unchecked((int)0x887A0027), ACCESS_LOST = unchecked((int)0x887A0026),
        UNSUPPORTED = unchecked((int)0x887A0004), NOT_CURRENTLY_AVAILABLE = unchecked((int)0x887A0022), E_ACCESSDENIED = unchecked((int)0x80070005);

    private readonly object _lock = new();
    private readonly HashSet<IntPtr> _ignored = [];
    private readonly List<IntPtr> _cloaked = [];
    private readonly HashSet<string> _told = [];
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _desktop, _staging;
    private IntPtr _monitor;
    private PixelRect _output;
    private ModeRotation _rotation;
    private DateTimeOffset _desktopAt;
    private bool _disposed, _closed;

    public DesktopDuplicationCapture(IntPtr hwnd)
    {
        Hwnd = hwnd;
        // A monitor that can't be duplicated at all shows now, so the app can fall back to the screen copy.
        try { Open(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)); }
        catch
        {
            Close();
            throw;
        }
    }

    /// <summary>No Direct3D 11 duplication here (a remote session, a basic display driver): trying again won't help.</summary>
    public static bool IsUnsupported(Exception ex) => ResultOf(ex) == UNSUPPORTED;

    public IntPtr Hwnd { get; }
    public bool CropToClient => true;
    public PixelRect LastBounds { get; private set; }
    public bool Covered { get; private set; }
    public event Action? Closed;
    public event Action<Exception>? Faulted { add { } remove { } }
    public event Action<string>? Note;

    public void Ignore(IntPtr window)
    {
        lock (_lock) _ignored.Add(window);
    }

    public void CloakForCopies(IntPtr window)
    {
        lock (_lock) _cloaked.Add(window);
    }

    public Frame? Grab(PixelPool? pool = null)
    {
        lock (_lock)
        {
            if (_disposed) return null;
            if (!Win32Windows.Exists(Hwnd))
            {
                if (!_closed)
                {
                    _closed = true;
                    Closed?.Invoke();
                }
                return null;
            }
            if (Win32Windows.IsMinimized(Hwnd)) return null;
            var client = Win32Windows.ClientBounds(Hwnd);
            if (client.IsEmpty) return null;
            IntPtr over = Win32Windows.WindowOver(Hwnd, client, _ignored);
            Covered = over != IntPtr.Zero;
            if (Covered)
            {
                Tell($"Desktop duplication: no frames while a window is over the game: class \"{Win32Windows.ClassName(over)}\" of {Win32Windows.ProcessName(Win32Windows.ProcessIdOf(over))} at {Win32Windows.VisibleBounds(over)}, game's client area {client}");
                return null;
            }

            IntPtr monitor = MonitorFromWindow(Hwnd, MONITOR_DEFAULTTONEAREST);
            if (_duplication == null || monitor != _monitor)
            {
                try { Open(monitor); }
                // The secure desktop (UAC, Ctrl+Alt+Del) or too many duplications at once: the next grab tries again.
                catch (Exception ex) when (ResultOf(ex) is E_ACCESSDENIED or NOT_CURRENTLY_AVAILABLE or ACCESS_LOST)
                {
                    Close();
                    Tell($"Desktop duplication not available now (0x{ResultOf(ex):X8})");
                    return null;
                }
            }

            Cloak(true);
            try
            {
                // The first frame of a duplication can take a moment; after it, only what changed since the last grab.
                if (!TakeLatest(_desktop == null || _cloaked.Count > 0 ? 200u : 0u)) return null;
            }
            finally
            {
                Cloak(false);
            }
            if (_desktop == null) return null;

            if (_rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
            {
                Tell($"Desktop duplication: the monitor is rotated ({_rotation}), not read");
                return null;
            }
            int x0 = client.Left - _output.Left, y0 = client.Top - _output.Top, w = client.Width, h = client.Height;
            if (x0 < 0 || y0 < 0 || x0 + w > _output.Width || y0 + h > _output.Height)
            {
                Tell($"Desktop duplication: the game's client area {client} goes past its monitor {_output}, not read");
                return null;
            }
            LastBounds = client;
            return CopyOut(x0, y0, w, h, pool);
        }
    }

    /// <summary>Takes the newest desktop image into <see cref="_desktop"/>; false when the duplication was lost (it opens anew next time).</summary>
    private bool TakeLatest(uint timeoutMs)
    {
        var result = _duplication!.AcquireNextFrame(timeoutMs, out var info, out var resource);
        if (result.Code == WAIT_TIMEOUT) return true;
        if (result.Code == ACCESS_LOST)
        {
            // A mode change, a full-screen switch or the secure desktop: this duplication is done for.
            Tell("Desktop duplication lost its output (mode change, full screen or secure desktop), opening it again");
            CloseDuplication();
            return false;
        }
        result.CheckError();
        try
        {
            using var texture = resource!.QueryInterface<ID3D11Texture2D>();
            var desc = texture.Description;
            if (_desktop == null || _desktop.Description.Width != desc.Width || _desktop.Description.Height != desc.Height || _desktop.Description.Format != desc.Format)
            {
                _desktop?.Dispose();
                _desktop = _device!.CreateTexture2D(new Texture2DDescription
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                });
            }
            _context!.CopyResource(_desktop, texture);
            _desktopAt = DateTimeOffset.Now;
        }
        finally
        {
            resource?.Dispose();
            _duplication.ReleaseFrame();
        }
        return true;
    }

    private Frame CopyOut(int x0, int y0, int w, int h, PixelPool? pool)
    {
        if (_staging == null || _staging.Description.Width != w || _staging.Description.Height != h || _staging.Description.Format != _desktop!.Description.Format)
        {
            _staging?.Dispose();
            _staging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = _desktop!.Description.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });
        }
        _context!.CopySubresourceRegion(_staging, 0, 0, 0, 0, _desktop, 0, new Vortice.Mathematics.Box(x0, y0, 0, x0 + w, y0 + h, 1));
        var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var pixels = pool?.Rent(w * h * 4) ?? new byte[w * h * 4];
            int row = w * 4;
            fixed (byte* dst = pixels)
            {
                byte* src = (byte*)map.DataPointer;
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(src + (long)y * map.RowPitch, dst + (long)y * row, row, row);
                // The desktop's alpha isn't promised: frames are opaque.
                uint* p = (uint*)dst;
                for (int i = 0, n = w * h; i < n; i++) p[i] |= 0xFF000000;
            }
            return new Frame(w, h, pixels, PixelFormat.Bgra32, _desktopAt);
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }
    }

    /// <summary>A Direct3D device on the adapter that drives <paramref name="monitor"/> and a duplication of that output.</summary>
    private void Open(IntPtr monitor)
    {
        Close();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var desc = output.Description;
                        if (desc.Monitor != monitor) continue;
                        // On a laptop with two graphics cards the monitor belongs to one of them: the device has to be on that one.
                        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out _device!, out _context!).CheckError();
                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        _duplication = output1.DuplicateOutput(_device);
                        _monitor = monitor;
                        var r = desc.DesktopCoordinates;
                        _output = new PixelRect(r.Left, r.Top, r.Right, r.Bottom);
                        _rotation = desc.Rotation;
                        return;
                    }
                }
            }
        }
        throw new InvalidOperationException("Desktop duplication: no graphics output shows the game's monitor");
    }

    private void CloseDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
    }

    private void Close()
    {
        CloseDuplication();
        _desktop?.Dispose();
        _desktop = null;
        _staging?.Dispose();
        _staging = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _monitor = IntPtr.Zero;
    }

    private void Cloak(bool on)
    {
        if (_cloaked.Count == 0) return;
        int value = on ? 1 : 0;
        foreach (var window in _cloaked) DwmSetWindowAttribute(window, DWMWA_CLOAK, ref value, sizeof(int));
        if (on) DwmFlush();
    }

    private void Tell(string note)
    {
        if (_told.Add(note)) Note?.Invoke(note);
    }

    private static int ResultOf(Exception ex) => ex is SharpGen.Runtime.SharpGenException sharp ? sharp.ResultCode.Code : ex.HResult;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            Close();
        }
    }

    private const int DWMWA_CLOAK = 13;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
