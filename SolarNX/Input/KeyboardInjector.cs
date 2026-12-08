using System.Runtime.InteropServices;
using SolarNX.Session;

namespace SolarNX.Input;

/// <summary>
/// Injects the on-screen keyboard's key presses (Session/ControlWire.cs,
/// <see cref="ControlWire.KeyboardKeyKind"/>) into the foreground window with Win32 SendInput.
///
/// Two modes: <see cref="UnicodeInput"/> (default) sends a Unicode key down+up
/// (KEYEVENTF_UNICODE), which produces the right character whatever the Windows layout is. Games
/// that ignore injected Unicode (VK_PACKET) need the hardware path instead: VkKeyScanW turns the
/// character into a virtual-key + shift state, and those are injected as ordinary key presses -
/// layout-dependent, hence off by default.
///
/// SendInput is thread-safe and the calls are stateless, so no locking is needed; the class is safe
/// to call from the session's network thread.
/// </summary>
public sealed class KeyboardInjector
{
    public bool UnicodeInput { get; set; } = true;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_BACK = 0x08;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_END = 0x23;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_UP = 0x26;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_DOWN = 0x28;

    // SendInput returning 0 is throttled to one log line per 5s (a game that blocks injection would
    // otherwise log once per key press). Interlocked so concurrent callers can't flood it.
    private long _lastErrorLogTicks;
    private static readonly long ErrorLogIntervalTicks = TimeSpan.FromSeconds(5).Ticks;

    /// <summary>Injects one key press (down+up). <paramref name="code"/> is a UTF-16 code unit for
    /// <see cref="ControlWire.KeyboardKeyKind.Char"/> and ignored otherwise.</summary>
    public void SendKey(ControlWire.KeyboardKeyKind kind, ushort code)
    {
        switch (kind)
        {
            case ControlWire.KeyboardKeyKind.Char:
                SendChar(code);
                break;
            case ControlWire.KeyboardKeyKind.Backspace:
                SendVirtualKey(VK_BACK);
                break;
            case ControlWire.KeyboardKeyKind.Enter:
                SendVirtualKey(VK_RETURN);
                break;
            case ControlWire.KeyboardKeyKind.Left:
                SendVirtualKey(VK_LEFT);
                break;
            case ControlWire.KeyboardKeyKind.Right:
                SendVirtualKey(VK_RIGHT);
                break;
            case ControlWire.KeyboardKeyKind.Up:
                SendVirtualKey(VK_UP);
                break;
            case ControlWire.KeyboardKeyKind.Down:
                SendVirtualKey(VK_DOWN);
                break;
            case ControlWire.KeyboardKeyKind.Home:
                SendVirtualKey(VK_HOME);
                break;
            case ControlWire.KeyboardKeyKind.End:
                SendVirtualKey(VK_END);
                break;
            case ControlWire.KeyboardKeyKind.Tab:
                SendVirtualKey(VK_TAB);
                break;
            case ControlWire.KeyboardKeyKind.Escape:
                SendVirtualKey(VK_ESCAPE);
                break;
        }
    }

    private void SendChar(ushort code)
    {
        if (UnicodeInput)
        {
            Send([
                KeyInput(0, code, KEYEVENTF_UNICODE),
                KeyInput(0, code, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP),
            ]);
            return;
        }

        var scan = VkKeyScanW((char)code);
        if (scan == -1) return; // no key produces this character on the current layout

        var vk = (ushort)(scan & 0xFF);
        var shiftState = (byte)((scan >> 8) & 0xFF);
        var shift = (shiftState & 1) != 0;

        var inputs = new List<INPUT>(4);
        if (shift) inputs.Add(KeyInput(VK_SHIFT, ScanCode(VK_SHIFT), 0));
        inputs.Add(KeyInput(vk, ScanCode(vk), 0));
        inputs.Add(KeyInput(vk, ScanCode(vk), KEYEVENTF_KEYUP));
        if (shift) inputs.Add(KeyInput(VK_SHIFT, ScanCode(VK_SHIFT), KEYEVENTF_KEYUP));
        Send(inputs.ToArray());
    }

    private void SendVirtualKey(ushort vk) =>
        Send([
            KeyInput(vk, ScanCode(vk), 0),
            KeyInput(vk, ScanCode(vk), KEYEVENTF_KEYUP),
        ]);

    private static ushort ScanCode(ushort vk) => (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);

    private static INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
    };

    private void Send(INPUT[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != 0) return;

        var error = Marshal.GetLastWin32Error();
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastErrorLogTicks);
        if (now - last < ErrorLogIntervalTicks) return;
        if (Interlocked.CompareExchange(ref _lastErrorLogTicks, now, last) == last)
            Logger.Log("KeyboardInjector", $"SendInput failed ({inputs.Length} events), Win32 error {error}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    // The union must be as large as the largest member (MOUSEINPUT on x64); KEYBDINPUT alone would
    // make the struct too small for SendInput's cbSize check.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanW(char ch);
}
