using System.Diagnostics;
using System.Runtime.Versioning;
using SolarNX.Native;

namespace SolarNX.Input;

/// <summary>
/// Turns the HID packet's single touch slot (TouchX1/TouchY1) into a real Windows digitizer touch
/// contact via the Touch Injection API - a genuine touchscreen tap/drag at an absolute screen
/// position, mapped directly to where the second person tapped on their Switch's screen (Steam/
/// games are shown on the real screen, so this is a direct mapping, not a workaround).
///
/// Delegates the actual InjectTouchInput call to a small native helper process (Native/TouchHelper,
/// touchhelper.exe) rather than calling user32.dll directly via P/Invoke from this managed
/// process: calling InjectTouchInput via P/Invoke from SolarNX.exe itself consistently fails
/// with ERROR_INVALID_PARAMETER (87), while the identical call from native code succeeds - so
/// native code owns the actual call, and this class just feeds it coordinates over stdin, one
/// line at a time.
///
/// Single-touch only, by design: holding two fingers down on the Switch makes TouchX1/Y1 itself
/// flicker between the two contact points (the client's single touch slot has no stable
/// per-finger identity when more than one finger is down). The wire packet's second touch slot now
/// carries video telemetry instead (HidPacket.VideoLostFrameCount).
/// </summary>
[SupportedOSPlatform("windows8.0")]
public sealed class TouchInjector : IDisposable
{
    // The Switch's touch coordinates arrive already normalized into a 1280x720 reference frame
    // (confirmed against the original main.js: it scales via touchX1 * (screenWidth/1280)) -
    // regardless of the configured stream resolution, so this reference size is fixed, not tied to
    // Config.TargetWidth/Height.
    private const int ReferenceWidth = 1280;
    private const int ReferenceHeight = 720;

    private volatile Process? _helper;
    private bool _startFailed;

    // Engineering diary: the HID read thread used to call _helper.StandardInput.WriteLine()
    // directly. That is a synchronous pipe write - if touchhelper.exe is slow, stopped, or its
    // stdin pipe fills, the whole HID read loop (and with it gamepad/video telemetry) stalls on a
    // touch command. Now Update() only computes the touch state and enqueues a line; a dedicated
    // writer thread drains the queue and does the actual stdin write. The queue is bounded and
    // drops the oldest command on overflow, so a stuck helper can never grow it without bound.
    private const int MaxQueuedCommands = 64;
    private readonly object _queueLock = new();
    private readonly Queue<string> _queue = new();
    private readonly AutoResetEvent _queueSignal = new(false);
    private Thread? _writerThread;
    private volatile bool _writerStopping;

    // Logical touch state as last enqueued, guarded by _queueLock. _wasDown also drives D vs M and
    // whether Release() needs to send U.
    private bool _wasDown;
    private int _lastX;
    private int _lastY;

    public TouchInjector()
    {
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "TouchInjectorWriter" };
        _writerThread.Start();
    }

    /// <summary>Feeds one HID packet's touch fields. Coordinates of (0,0) mean "not touching" -
    /// matches the original client behavior (main.js checked `if (touchX1 &amp;&amp; touchY1)`).</summary>
    /// <summary>When the stream shows a single window (library games - see VideoEncoder's
    /// captureWindow), touches map into that window's client area, accounting for the letterbox the
    /// capture adds to keep its aspect ratio. IntPtr.Zero = whole monitor 0.</summary>
    public IntPtr TargetWindow { get; set; }

    public void Update(uint touchX1, uint touchY1)
    {
        var isDown = touchX1 != 0 && touchY1 != 0;

        if (!isDown)
        {
            Release();
            return;
        }

        if (!EnsureHelperStarted()) return;

        // Deliberately Screen.AllScreens[0], not Screen.PrimaryScreen: the video actually shown on
        // the Switch comes from ffmpeg's "gfxcapture=monitor_idx=0" (see VideoEncoder.cs) - monitor
        // index 0 in DXGI/WGC's own enumeration order, which isn't guaranteed to be the same
        // physical display as whichever one Windows' Display Settings has marked "primary" on a
        // multi-monitor system. Confirmed live: touches landed with a constant offset in one
        // direction, consistent with capturing one monitor but computing touch coordinates against
        // a different one that happens to sit at a different position in the Windows virtual
        // desktop. AllScreens[0] is a closer match to "monitor 0" than PrimaryScreen is.
        if (TargetWindow != IntPtr.Zero)
        {
            if (!TryMapIntoWindow(TargetWindow, touchX1, touchY1, out var wx, out var wy))
            {
                // Touch on the letterbox bars (or the window is gone) - treat as no touch.
                Release();
                return;
            }
            EnqueueTouch(wx, wy);
            return;
        }

        var bounds = System.Windows.Forms.Screen.AllScreens is { Length: > 0 } screens
            ? screens[0].Bounds
            : new System.Drawing.Rectangle(0, 0, ReferenceWidth, ReferenceHeight);
        var x = bounds.X + (int)(touchX1 * (bounds.Width / (double)ReferenceWidth));
        var y = bounds.Y + (int)(touchY1 * (bounds.Height / (double)ReferenceHeight));

        EnqueueTouch(x, y);
    }

    /// <summary>Releases a currently-held touch contact (enqueues U). Safe to call when nothing is
    /// down. Called at session end and from Dispose so a finger never stays "stuck" on Windows.</summary>
    public void Release()
    {
        lock (_queueLock)
        {
            if (!_wasDown) return;
            _wasDown = false;
            _lastX = _lastY = 0;
            EnqueueCommandLocked("U");
        }
    }

    // Caller holds _queueLock. Deduplicates unchanged (x, y, down) states so a stream of identical
    // HID packets doesn't flood the writer/helper.
    private void EnqueueTouch(int x, int y)
    {
        lock (_queueLock)
        {
            if (_wasDown && x == _lastX && y == _lastY) return;
            var command = _wasDown ? $"M {x} {y}" : $"D {x} {y}";
            _wasDown = true;
            _lastX = x;
            _lastY = y;
            EnqueueCommandLocked(command);
        }
    }

    // Caller holds _queueLock. Bounded, drop-oldest - see the field comment above.
    private void EnqueueCommandLocked(string command)
    {
        if (_queue.Count >= MaxQueuedCommands) _queue.Dequeue();
        _queue.Enqueue(command);
        _queueSignal.Set();
    }

    private void WriterLoop()
    {
        while (true)
        {
            string? command;
            lock (_queueLock)
            {
                command = _queue.Count > 0 ? _queue.Dequeue() : null;
            }

            if (command is null)
            {
                // Drain everything still queued before honouring the stop request, so a final U
                // enqueued by Release()/Dispose() still reaches the helper.
                if (_writerStopping) break;
                _queueSignal.WaitOne(200);
                continue;
            }

            WriteCommand(command);
        }
    }

    private static bool TryMapIntoWindow(IntPtr hwnd, uint touchX, uint touchY, out int screenX, out int screenY)
    {
        screenX = screenY = 0;
        if (!WindowGeometry.TryGetClientSize(hwnd, out var clientW, out var clientH)) return false;
        var origin = new POINT();
        if (!ClientToScreen(hwnd, ref origin)) return false;

        // The exact fit VideoEncoder streams (WindowGeometry.Fit, centred with pad), mapped back.
        // Touches arrive in the Switch's 1280x720 frame, which is the stream frame scaled.
        var fit = WindowGeometry.Fit(clientW, clientH, ReferenceWidth, ReferenceHeight);
        var cx = (touchX - fit.OffsetX) * clientW / (double)fit.Width;
        var cy = (touchY - fit.OffsetY) * clientH / (double)fit.Height;
        if (cx < 0 || cy < 0 || cx >= clientW || cy >= clientH) return false;

        screenX = origin.X + (int)cx;
        screenY = origin.Y + (int)cy;
        return true;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    private bool EnsureHelperStarted()
    {
        if (_helper is { HasExited: false }) return true;
        if (_startFailed) return false;

        try
        {
            var exePath = Path.Combine(AppContext.BaseDirectory, "touchhelper.exe");
            _helper = new Process
            {
                StartInfo = new ProcessStartInfo(exePath)
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                },
            };
            _helper.Start();
            ChildProcessJob.Assign(_helper); // see ChildProcessJob - otherwise orphaned on a crash/debugger stop

            // A (re)started helper has no contact down. Drop any stale queued commands (an M
            // without a preceding D would be meaningless to the new process) and reset the logical
            // state so the next contact is sent as D, not M.
            lock (_queueLock)
            {
                _queue.Clear();
                _wasDown = false;
                _lastX = _lastY = 0;
            }

            Logger.Log("TouchInjector", "touchhelper.exe started");
            return true;
        }
        catch (Exception ex)
        {
            _startFailed = true;
            Logger.Log("TouchInjector", $"failed to start touchhelper.exe: {ex}");
            return false;
        }
    }

    // Runs on the dedicated writer thread, never on the HID read thread.
    private void WriteCommand(string command)
    {
        try
        {
            _helper?.StandardInput.WriteLine(command);
        }
        catch (Exception ex)
        {
            Logger.Log("TouchInjector", $"failed to send command to touchhelper.exe: {ex}");
        }
    }

    public void Dispose()
    {
        // Release a held contact first (if any), then let the writer drain that final U before it
        // stops. Without this a finger could stay pressed on the desktop after the session ends.
        Release();
        _writerStopping = true;
        _queueSignal.Set();
        var writerStopped = _writerThread?.Join(500) ?? true;
        _writerThread = null;

        try
        {
            if (_helper is { HasExited: false })
            {
                _helper.StandardInput.Close();
                _helper.WaitForExit(500);
            }
        }
        catch { /* best-effort teardown */ }
        _helper?.Dispose();
        _helper = null;
        // Only dispose the signal if the writer actually exited - otherwise a still-blocked writer
        // could observe a disposed handle.
        if (writerStopped) _queueSignal.Dispose();
    }
}
