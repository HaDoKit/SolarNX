using System.Runtime.InteropServices;

namespace SolarNX.Input;

/// <summary>
/// Polls (every 250 ms) whether the foreground window of the streamed game has a text caret or an
/// open IME, so the PC can tell the Switch to show its on-screen keyboard (Session/ControlWire.cs,
/// <see cref="Session.ControlWire.HostMessage.KeyboardShow"/>). Debounced: the overlay appears after
/// the field has been focused for 200 ms and hides 800 ms after focus is lost, so a caret that
/// flickers between two child windows doesn't make the overlay flap.
///
/// <see cref="SuppressUntilFieldChanges"/> (the user closed the overlay manually) stops auto-show
/// until the caret/IME has been absent for 500 ms, i.e. until the text field actually changes.
///
/// The poll runs on its own background thread. <see cref="Shown"/>/<see cref="Hidden"/> are raised
/// only on real transitions; every exception inside the poll is caught and logged at most once per
/// 5 s so a bad window handle can never take the thread down.
/// </summary>
public sealed class KeyboardMonitor : IDisposable
{
    private const uint GA_ROOT = 2;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan SuppressReleaseDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromSeconds(5);

    private readonly Func<IntPtr> _capturedWindow;
    private readonly ManualResetEventSlim _stop = new(false);

    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    private int _isShown; // 0/1, read through Volatile
    private volatile bool _suppressed;

    // Poll-thread-only state (see Poll).
    private bool _present;
    private DateTime _presentSinceUtc;
    private DateTime _absentSinceUtc;
    private DateTime _lastErrorLogUtc = DateTime.MinValue;

    public KeyboardMonitor(Func<IntPtr> capturedWindow)
    {
        _capturedWindow = capturedWindow;
    }

    /// <summary>Raised (on the poll thread) when the overlay should open.</summary>
    public event Action? Shown;

    /// <summary>Raised (on the poll thread) when the overlay should close.</summary>
    public event Action? Hidden;

    /// <summary>Whether the overlay is currently considered open (last transition).</summary>
    public bool IsShown => Volatile.Read(ref _isShown) != 0;

    public void Start()
    {
        if (_running || _disposed) return;
        _running = true;
        _stop.Reset();
        _present = false;
        _presentSinceUtc = default;
        _absentSinceUtc = default;
        _suppressed = false;
        Volatile.Write(ref _isShown, 0);
        _thread = new Thread(Loop) { IsBackground = true, Name = "KeyboardMonitor" };
        _thread.Start();
        Logger.Log("KeyboardMonitor", "keyboard monitor started");
    }

    public void Stop()
    {
        if (_disposed) return;
        if (!_running) return; // idempotent
        _running = false;
        _stop.Set();
        var thread = _thread;
        _thread = null;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try { thread.Join(1000); } catch { /* best-effort teardown */ }
        }
        Logger.Log("KeyboardMonitor", "keyboard monitor stopped");
    }

    /// <summary>The user closed the overlay with its close key: don't auto-show it again until the
    /// caret/IME has been absent for <see cref="SuppressReleaseDelay"/> (the text field changed).</summary>
    public void SuppressUntilFieldChanges() => _suppressed = true;

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        try { _stop.Dispose(); } catch { /* best-effort */ }
    }

    private void Loop()
    {
        while (_running)
        {
            try
            {
                Poll();
            }
            catch (Exception ex)
            {
                LogPollError($"keyboard monitor poll failed: {ex.Message}");
            }
            if (_stop.Wait(PollInterval)) break;
        }
    }

    private void Poll()
    {
        var present = DetectPresent();
        var now = DateTime.UtcNow;

        if (present)
        {
            _absentSinceUtc = default;
            if (!_present) _presentSinceUtc = now;
        }
        else
        {
            _presentSinceUtc = default;
            if (_present) _absentSinceUtc = now;
        }
        _present = present;

        // Suppression is cleared only once the field has really been gone for a while - that is the
        // "field changed" the manual close was waiting for.
        if (_suppressed && !present && now - _absentSinceUtc >= SuppressReleaseDelay)
            _suppressed = false;

        if (!IsShown && !_suppressed && present && now - _presentSinceUtc >= ShowDelay)
            Transition(true);
        else if (IsShown && !present && now - _absentSinceUtc >= HideDelay)
            Transition(false);
    }

    private bool DetectPresent()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        var captured = _capturedWindow();
        if (captured != IntPtr.Zero && fg != captured && GetAncestor(fg, GA_ROOT) != captured)
            return false; // the streamed game window is not the foreground one

        var present = false;
        var tid = GetWindowThreadProcessId(fg, out _);
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(tid, ref info)) present = info.hwndCaret != IntPtr.Zero;

        var himc = ImmGetContext(fg);
        if (himc != IntPtr.Zero)
        {
            if (ImmGetOpenStatus(himc)) present = true;
            ImmReleaseContext(fg, himc);
        }
        return present;
    }

    private void Transition(bool shown)
    {
        if (shown == IsShown) return;
        Volatile.Write(ref _isShown, shown ? 1 : 0);
        if (shown) Shown?.Invoke();
        else Hidden?.Invoke();
    }

    private void LogPollError(string message)
    {
        var now = DateTime.UtcNow;
        if (now - _lastErrorLogUtc < ErrorLogInterval) return;
        _lastErrorLogUtc = now;
        Logger.Log("KeyboardMonitor", message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetOpenStatus(IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);
}
