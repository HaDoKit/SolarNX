using System.Buffers.Binary;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace SolarNX.Input;

/// <summary>Which virtual controller type new connections use - see VirtualGamepadHub.Mode.</summary>
public enum ControllerMode
{
    Xbox360,
    DualShock4,
}

/// <summary>
/// Owns up to 4 virtual controllers via ViGEmBus (Nefarius.ViGEm.Client) - an independent, actively
/// maintained driver (also used by Sunshine, DS4Windows). Mirrors main.js's handleControllerInput
/// mapping exactly (button swap, boolean-threshold triggers, dpad combination logic). Deliberately
/// does not touch the real mouse/keyboard - all input is gamepad-only.
///
/// Two controller types are supported (see <see cref="Mode"/>): Xbox360 (default, used for Steam/
/// Big Picture - the client only ever sees "a standard Xbox 360 controller" through XInput) and
/// DualShock4 (used for shadPS4). DualShock4 is the only path that can carry real gyro/accelerometer
/// data - XInput/Xbox360 has no motion-sensor concept at all, and ViGEm's convenience DS4 API
/// (SetAxisValue/SetButtonState/...) has no gyro/accel setters either, so the DS4 path builds and
/// submits the full 63-byte raw HID report by hand (SubmitRawReport) instead. That layout was
/// cross-verified against two independent sources (ViGEmClient's own DS4_REPORT_EX struct and the
/// Linux kernel's hid-playstation.c driver, which agree): bThumbLX/LY/RX/RY (bytes 0-3), wButtons
/// (bytes 4-5: bits 0-3 dpad hat, 4=Square 5=Cross 6=Circle 7=Triangle, 8=L1 9=R1 10=L2 11=R2
/// 12=Share 13=Options 14=L3 15=R3), bSpecial (byte 6: PS/touchpad, unused here), bTriggerL/R
/// (bytes 7-8), wTimestamp (bytes 9-10), bBatteryLvl (byte 11), wGyroX/Y/Z (bytes 12-17, signed),
/// wAccelX/Y/Z (bytes 18-23, signed), remaining bytes (touchpad/reserved) zeroed.
///
/// The exact raw-unit calibration (how many gyro/accel units per real deg/s or g) could not be
/// verified against real hardware - see GyroRawUnitsPerDegPerSecond/AccelRawUnitsPerG below; these
/// are reasoned defaults, tune them if motion controls feel too weak/strong/inverted once tested
/// live in an actual game.
/// </summary>
public sealed class VirtualGamepadHub : IDisposable
{
    /// <summary>True (default) swaps A/B and X/Y (or the DualShock4 equivalent positions) to match
    /// the client's physical Nintendo Switch controller layout - the Switch's own button positions
    /// are diagonally mirrored relative to an Xbox/DS4 controller's, so without this, prompts/muscle
    /// memory from an Xbox-style game would point at the physically wrong button. Settable at
    /// runtime from the main window's checkbox (see MainForm) - takes effect on the very next
    /// packet, no reconnect needed.</summary>
    public bool SwapAbxy { get; set; } = true;

    /// <summary>Which virtual controller type new connections use. Switching disconnects any
    /// currently-connected controllers of the OTHER type first - a game/Steam Input expects one
    /// consistent controller identity per session, not both types plugged in at once. Set by
    /// AppOrchestrator based on the active AppTarget (ShadPs4 -> DualShock4, BigPicture ->
    /// Xbox360).</summary>
    public ControllerMode Mode
    {
        get => _mode;
        set
        {
            // Same lock as Apply/DisconnectAll - a Mode change must not tear pads down while the
            // HID read thread is in the middle of applying a packet.
            lock (_gate)
            {
                if (_mode == value) return;
                _mode = value;
                DisconnectAllLocked();
            }
        }
    }
    private ControllerMode _mode = ControllerMode.Xbox360;

    // Serializes Apply (HID read thread) against Mode switches / DisconnectAll (session teardown
    // thread) so a controller can't be unplugged mid-Apply or a stale Mode read half-applied.
    private readonly object _gate = new();

    // Engineering diary: this used to be `= new()` in the field initializer, so a machine without
    // ViGEmBus installed threw out of the VirtualGamepadHub constructor - which AppOrchestrator
    // constructs eagerly, taking the whole app down before the window even appeared. The client is
    // now created lazily on first use; a failure is remembered as Unavailable and every later
    // Apply() is a no-op (one log line, not one per packet). The settings screen's "install driver"
    // button still works because nothing here prevents the app from starting.
    private ViGEmClient? _client;
    private bool _clientTried;
    private readonly IXbox360Controller?[] _xbox360Controllers = new IXbox360Controller?[5]; // 1-based, 0 unused
    private readonly IDualShock4Controller?[] _ds4Controllers = new IDualShock4Controller?[5];

    // Last submitted Xbox360 state per slot (1-based), used to skip a report entirely when nothing
    // changed - see ApplyXbox360State. Valid=false forces the next Apply to submit a full report.
    private readonly Xbox360StateCache[] _xbox360Caches = Enumerable.Range(0, 5).Select(_ => new Xbox360StateCache()).ToArray();

    // Minus+Plus -> Guide/PS, per controller slot (1-based like the arrays above) - see GuideButtonChord.
    private readonly GuideButtonChord[] _guideChords = Enumerable.Range(0, 5).Select(_ => new GuideButtonChord()).ToArray();

    public VirtualGamepadHub()
    {
        GameBarSuppressor.Disable();
    }

    /// <summary>Whether virtual controllers can actually be created right now (ViGEmBus present and
    /// the client could be constructed). Queried lazily - the first call attempts the connection, so
    /// this is also how the UI can tell the user the driver is missing without a session.</summary>
    public bool IsAvailable
    {
        get
        {
            lock (_gate) return EnsureClient() is not null;
        }
    }

    // Caller must hold _gate. Creates the ViGEm client at most once; a failure is sticky (no retry
    // per packet) and logged exactly once - see the field comment.
    private ViGEmClient? EnsureClient()
    {
        if (_client is not null) return _client;
        if (_clientTried) return null;
        _clientTried = true;
        try
        {
            _client = new ViGEmClient();
            Logger.Log("VirtualGamepad", "ViGEmBus client created");
            return _client;
        }
        catch (Exception ex)
        {
            Logger.Log("VirtualGamepad", $"ViGEmBus unavailable - virtual controllers disabled until the driver is installed: {ex.Message}");
            return null;
        }
    }

    /// <summary>A game set a virtual pad's motors: player index 0-3, large motor, small motor (0-255).
    /// Raised on ViGEm's callback thread (Xbox360) or the pad's output-report thread (DualShock4).</summary>
    public event Action<int, byte, byte>? RumbleChanged;

    public void Apply(HidPacket packet)
    {
        // Called from the HID read thread; Mode/DisconnectAll run on session teardown. Serializing
        // them keeps a pad from being disconnected mid-Apply or Mode changing between the check
        // and the plug-in below.
        lock (_gate)
        {
            // No ViGEmBus: no-op, silently after the one log line EnsureClient already wrote. This is
            // the hot path (every HID packet) - it must never throw and must never spam the log.
            if (EnsureClient() is null) return;

            var count = Math.Clamp((int)packet.ControllerCount, 0, 4);

            for (var i = 0; i < 4; i++)
            {
                var id = i + 1;
                if (i < count)
                {
                    var state = packet.Controllers[i];
                    var chord = _guideChords[id].Update(state.Minus, state.Plus);
                    if (_mode == ControllerMode.Xbox360)
                    {
                        if (_xbox360Controllers[id] is null)
                        {
                            _xbox360Controllers[id] = PlugInXbox360(id);
                        }
                        ApplyXbox360State(id, _xbox360Controllers[id]!, state, chord, SwapAbxy);
                    }
                    else
                    {
                        if (_ds4Controllers[id] is null)
                        {
                            _ds4Controllers[id] = PlugInDs4(id);
                        }
                        ApplyDs4State(_ds4Controllers[id]!, state, chord, SwapAbxy);
                    }
                }
                else
                {
                    if (_xbox360Controllers[id] is not null) UnplugXbox360At(id);
                    if (_ds4Controllers[id] is not null) UnplugDs4At(id);
                    _guideChords[id].Reset();
                }
            }
        }
    }

    private IXbox360Controller PlugInXbox360(int id)
    {
        // Apply() only reaches here after EnsureClient() returned non-null.
        var pad = _client!.CreateXbox360Controller();
        // Engineering diary: AutoSubmitReport used to be left at its default (true), so every one
        // of the 22 SetAxisValue/SetButtonState/SetSliderValue calls in ApplyXbox360State submitted
        // its own report - 22 IOCTLs per packet, plus the game briefly saw every intermediate
        // state (e.g. dpad pressed before the stick moved). We now stage the whole frame locally
        // and submit exactly once (see ApplyXbox360State).
        pad.AutoSubmitReport = false;
        // Not obsolete for Xbox360 (unlike DS4's, see PlugInDs4) - the driver's own XInput
        // SetState notifications, one per change.
        pad.FeedbackReceived += (_, e) => RumbleChanged?.Invoke(id - 1, e.LargeMotor, e.SmallMotor);
        pad.Connect();
        // A freshly plugged pad starts at neutral; make sure the first Apply submits a full report
        // instead of being skipped against a stale cache from a previous controller in this slot.
        _xbox360Caches[id].Valid = false;
        Logger.Log("VirtualGamepad", $"controller {id} connected via ViGEmBus (Xbox360)");
        return pad;
    }

    private readonly CancellationTokenSource?[] _ds4DrainCts = new CancellationTokenSource?[5];

    private IDualShock4Controller PlugInDs4(int id)
    {
        var pad = _client!.CreateDualShock4Controller();
        pad.Connect();
        Logger.Log("VirtualGamepad", $"controller {id} connected via ViGEmBus (DualShock4)");

        // Output reports (rumble, lightbar colour) must be actively consumed - since 0.2.5 the motor
        // levels are forwarded to the Switch's HD rumble (RumbleChanged), the rest is still dropped.
        // Suspected root cause of a
        // confirmed live regression (video stutter/artifacts tied to WSAENOBUFS - UDP send buffer
        // exhaustion - specifically in DualShock4 mode): a game continuously sending output reports
        // (e.g. per-frame lightbar color) with nothing on this end ever reading them could back up
        // the underlying report queue and stall the writer (shadPS4) waiting for buffer space.
        // AwaitRawOutputReport (not the FeedbackReceived event, which ViGEm.Client itself marks
        // obsolete/unreliable) is the documented way to drain this. Xbox360 has no equivalent stall
        // surface (no output-report handling exists in ApplyXbox360State either, and that mode has
        // never shown this symptom).
        // A dedicated Thread, not Task.Run: this loop spends virtually all its time blocked inside
        // AwaitRawOutputReport for as long as the controller stays connected (which can be the
        // entire session), and Task.Run schedules onto the shared .NET thread pool - a pool sized
        // and tuned for short-lived work. Parking a thread-pool worker in a long-running blocking
        // wait like this starves the pool for everything else that needs it (async socket I/O
        // completions for the video/audio/HID sockets included), and .NET's thread-pool growth is
        // deliberately slow (roughly one new thread per ~1s under the hill-climbing algorithm) -
        // confirmed live as the cause of a real regression: video lag and audio glitching that
        // persisted for the rest of the process's life even after switching back to Xbox360/Steam
        // in the same run, well past when this specific DS4 session had already ended.
        var cts = new CancellationTokenSource();
        _ds4DrainCts[id] = cts;
        var thread = new Thread(() => DrainDs4OutputReports(pad, id, cts.Token, (large, small) => RumbleChanged?.Invoke(id - 1, large, small)))
        {
            IsBackground = true,
            Name = $"Ds4OutputDrain-{id}",
        };
        thread.Start();

        return pad;
    }

    private static void DrainDs4OutputReports(IDualShock4Controller pad, int id, CancellationToken ct, Action<byte, byte> onRumble)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Bounded per-call wait (not the no-arg overload, which blocks indefinitely) so this
                // loop notices cancellation within ~500ms of Disconnect() instead of potentially
                // blocking forever on a device that's already gone. Draining is still the main point
                // (see PlugInDs4's comment); the motor levels are picked out on the way.
                var report = pad.AwaitRawOutputReport(500, out var timedOut).ToArray();
                if (!timedOut && TryParseDs4Rumble(report, out var large, out var small))
                    onRumble(large, small);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                Logger.Log("VirtualGamepad", $"controller {id} output-report drain loop ended: {ex.Message}");
                break;
            }
        }
    }

    // The raw report is whatever the game wrote to the pad: the USB output report 0x05 (flags at 1,
    // weak/right motor at 4, strong/left at 5 - SDL's and DS4Windows' layout) or the Bluetooth one
    // 0x11 (the same three, 2 bytes later). Flag bit 0 = "the motor bytes are valid"; a report
    // without it only changes the lightbar and leaves the motors as they were.
    private static bool TryParseDs4Rumble(byte[] report, out byte large, out byte small)
    {
        large = small = 0;
        var at = report is [0x05, ..] ? 1 : report is [0x11, ..] ? 3 : -1;
        if (at < 0 || report.Length < at + 5 || (report[at] & 0x01) == 0) return false;
        small = report[at + 3];
        large = report[at + 4];
        return true;
    }

    private void UnplugXbox360At(int id)
    {
        try { _xbox360Controllers[id]?.Disconnect(); }
        catch (Exception ex) { Logger.Log("VirtualGamepad", $"controller {id} disconnect failed (already gone?): {ex.Message}"); }
        _xbox360Controllers[id] = null;
        _xbox360Caches[id].Valid = false; // next plug-in must submit a full report
        _guideChords[id].Reset();
        Logger.Log("VirtualGamepad", $"controller {id} disconnected (Xbox360)");
    }

    private void UnplugDs4At(int id)
    {
        // Capture, cancel and release the drain-loop token source. Cancelling lets the drain thread
        // notice within its ~500ms wait; disposing the CTS here (and nulling the slot) is what the
        // old code was missing - the sources otherwise lived until the process ended.
        var cts = _ds4DrainCts[id];
        _ds4DrainCts[id] = null;
        try { cts?.Cancel(); } catch { /* best-effort teardown */ }
        try { cts?.Dispose(); } catch { /* best-effort teardown */ }
        try { _ds4Controllers[id]?.Disconnect(); }
        catch (Exception ex) { Logger.Log("VirtualGamepad", $"controller {id} disconnect failed (already gone?): {ex.Message}"); }
        _ds4Controllers[id] = null;
        _guideChords[id].Reset();
        Logger.Log("VirtualGamepad", $"controller {id} disconnected (DualShock4)");
    }

    private sealed class Xbox360StateCache
    {
        public bool Valid;
        public short LeftX, LeftY, RightX, RightY;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
    }

    /// <summary>Stages the whole packet and submits it once. Engineering diary: with
    /// AutoSubmitReport left at its default (true), each of the 22 convenience setters issued its
    /// own IOCTL - 22 reports per packet, and the game saw every intermediate state (e.g. dpad
    /// pressed before the sticks moved). Now the setters only update local state and a single
    /// SubmitReport() flushes it; when the packet is identical to the last submitted one,
    /// SubmitReport() is skipped entirely (0 IOCTLs).</summary>
    private void ApplyXbox360State(int id, IXbox360Controller pad, ControllerState s, GuideButtonChord.Output chord, bool swapAbxy)
    {
        var leftX = ToShortAxis(ConvertAnalog(s.LJoyX));
        var leftY = ToShortAxis(ConvertAnalog(s.LJoyY));
        var rightX = ToShortAxis(ConvertAnalog(s.RJoyX));
        var rightY = ToShortAxis(ConvertAnalog(s.RJoyY));

        // Confirmed live: the two branches below were swapped relative to reality - with
        // swapAbxy=true (the "Раскладка Switch" toggle checked), the controller actually behaved
        // as plain Xbox passthrough, and vice versa. Branch bodies fixed in place; the swapAbxy
        // condition itself is unchanged.
        bool a, b, x, y;
        if (swapAbxy)
        {
            b = s.B; a = s.A; x = s.X; y = s.Y;
        }
        else
        {
            b = s.A; a = s.B; x = s.Y; y = s.X;
        }

        // Build the full XInput button bitmask (SetButtonsFull) in one shot instead of 15 separate
        // SetButtonState calls. The static Xbox360Button instances carry the same bit values the
        // driver's XInput state uses.
        ushort buttons = 0;
        if (a) buttons |= Xbox360Button.A.Value;
        if (b) buttons |= Xbox360Button.B.Value;
        if (x) buttons |= Xbox360Button.X.Value;
        if (y) buttons |= Xbox360Button.Y.Value;
        // Minus/Plus go through the chord filter (Minus+Plus = Guide, i.e. Steam's menu button).
        if (chord.Minus) buttons |= Xbox360Button.Back.Value;
        if (chord.Plus) buttons |= Xbox360Button.Start.Value;
        if (chord.Guide) buttons |= Xbox360Button.Guide.Value;
        if (s.L) buttons |= Xbox360Button.LeftShoulder.Value;
        if (s.R) buttons |= Xbox360Button.RightShoulder.Value;
        if (s.LS) buttons |= Xbox360Button.LeftThumb.Value;
        if (s.RS) buttons |= Xbox360Button.RightThumb.Value;
        if (s.Up) buttons |= Xbox360Button.Up.Value;
        if (s.Down) buttons |= Xbox360Button.Down.Value;
        if (s.Left) buttons |= Xbox360Button.Left.Value;
        if (s.Right) buttons |= Xbox360Button.Right.Value;

        // ZL/ZR are boolean in the wire format, so triggers are all-or-nothing (matches main.js).
        var leftTrigger = (byte)(s.ZL ? 255 : 0);
        var rightTrigger = (byte)(s.ZR ? 255 : 0);

        var cache = _xbox360Caches[id];
        if (cache.Valid &&
            cache.LeftX == leftX && cache.LeftY == leftY &&
            cache.RightX == rightX && cache.RightY == rightY &&
            cache.Buttons == buttons &&
            cache.LeftTrigger == leftTrigger && cache.RightTrigger == rightTrigger)
        {
            return; // nothing changed since the last report - no IOCTL at all
        }

        cache.Valid = true;
        cache.LeftX = leftX;
        cache.LeftY = leftY;
        cache.RightX = rightX;
        cache.RightY = rightY;
        cache.Buttons = buttons;
        cache.LeftTrigger = leftTrigger;
        cache.RightTrigger = rightTrigger;

        pad.SetAxisValue(Xbox360Axis.LeftThumbX, leftX);
        pad.SetAxisValue(Xbox360Axis.LeftThumbY, leftY);
        pad.SetAxisValue(Xbox360Axis.RightThumbX, rightX);
        pad.SetAxisValue(Xbox360Axis.RightThumbY, rightY);
        pad.SetButtonsFull(buttons);
        pad.SetSliderValue(Xbox360Slider.LeftTrigger, leftTrigger);
        pad.SetSliderValue(Xbox360Slider.RightTrigger, rightTrigger);
        pad.SubmitReport(); // one report for the whole packet (AutoSubmitReport is off)
    }

    // --- DualShock4 raw-report path (see class doc comment for the verified byte layout) ---

    private const int Ds4ReportSize = 63; // matches ViGEm's DS4_REPORT_EX.ReportBuffer size exactly

    // Unverifiable against real hardware without a physical DS4 to compare against - the consuming
    // game/its own DS4 calibration ultimately decides what these raw units mean. Reasoned defaults
    // based on commonly-cited DS4 sensor resolutions; tune if motion feels too weak/strong.
    private const float GyroRawUnitsPerDegPerSecond = 16.0f;
    private const float AccelRawUnitsPerG = 8192.0f;

    private ushort _ds4Timestamp;

    private void ApplyDs4State(IDualShock4Controller pad, ControllerState s, GuideButtonChord.Output chord, bool swapAbxy)
    {
        Span<byte> report = stackalloc byte[Ds4ReportSize];

        report[0] = ToDs4AxisByte(ConvertAnalog(s.LJoyX), invert: false);
        report[1] = ToDs4AxisByte(ConvertAnalog(s.LJoyY), invert: true);
        report[2] = ToDs4AxisByte(ConvertAnalog(s.RJoyX), invert: false);
        report[3] = ToDs4AxisByte(ConvertAnalog(s.RJoyY), invert: true);

        // See ApplyXbox360State's comment - branches fixed the same way here.
        bool circle, cross, square, triangle;
        if (swapAbxy) { cross = s.A; circle = s.B; square = s.X; triangle = s.Y; }
        else { circle = s.A; cross = s.B; square = s.Y; triangle = s.X; }

        ushort buttons = (ushort)ToDs4DPadHat(s.Up, s.Down, s.Left, s.Right);
        if (square) buttons |= 1 << 4;
        if (cross) buttons |= 1 << 5;
        if (circle) buttons |= 1 << 6;
        if (triangle) buttons |= 1 << 7;
        if (s.L) buttons |= 1 << 8;
        if (s.R) buttons |= 1 << 9;
        if (s.ZL) buttons |= 1 << 10;
        if (s.ZR) buttons |= 1 << 11;
        if (chord.Minus) buttons |= 1 << 12; // Share - via the chord filter, see GuideButtonChord
        if (chord.Plus) buttons |= 1 << 13; // Options
        if (s.LS) buttons |= 1 << 14;
        if (s.RS) buttons |= 1 << 15;
        BinaryPrimitives.WriteUInt16LittleEndian(report[4..6], buttons);

        report[6] = (byte)(chord.Guide ? 0x01 : 0x00); // bSpecial: bit 0 = PS (Minus+Plus chord), bit 1 = touchpad click (unused)
        report[7] = (byte)(s.ZL ? 255 : 0); // bTriggerL - boolean in the wire format, matches Xbox360 path
        report[8] = (byte)(s.ZR ? 255 : 0); // bTriggerR

        // Real hardware increments this at a fixed internal clock rate the game uses for its own
        // gyro integration - the exact tick unit couldn't be confirmed (see class doc comment), so
        // this just increments steadily call-to-call, which is enough for a monotonic, non-repeating
        // value; a fixed step is a reasonable stand-in given calls arrive at a roughly steady rate.
        _ds4Timestamp += 188;
        BinaryPrimitives.WriteUInt16LittleEndian(report[9..11], _ds4Timestamp);
        report[11] = 0xFF; // bBatteryLvl - cosmetic only, "full" placeholder

        // Every controller now carries its own motion reading (see ControllerState's doc comment) -
        // no more "primary player only" special-casing here.
        WriteS16(report[12..14], s.GyroX * (180f / MathF.PI) * GyroRawUnitsPerDegPerSecond);
        WriteS16(report[14..16], s.GyroY * (180f / MathF.PI) * GyroRawUnitsPerDegPerSecond);
        WriteS16(report[16..18], s.GyroZ * (180f / MathF.PI) * GyroRawUnitsPerDegPerSecond);
        WriteS16(report[18..20], s.AccelX * AccelRawUnitsPerG);
        WriteS16(report[20..22], s.AccelY * AccelRawUnitsPerG);
        WriteS16(report[22..24], s.AccelZ * AccelRawUnitsPerG);
        // Bytes 24-62 (unknown/reserved, secondary battery, touchpad packets) intentionally left
        // zeroed - no Switch-side equivalent data exists for the touchpad, and zero is what an
        // idle/untouched touchpad reports on real hardware.

        pad.SubmitRawReport(report.ToArray());
    }

    private static void WriteS16(Span<byte> dest, float value)
    {
        var clamped = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(dest, clamped);
    }

    // DS4's Y axes report 0=up/255=down on real hardware (inverted relative to the signed
    // convention ConvertAnalog/the Xbox360 path already use) - X axes don't need this.
    private static byte ToDs4AxisByte(double normalized, bool invert)
    {
        // Clamp the normalized input explicitly (it is already in [-1,1], but this keeps the byte
        // mapping well-defined if a caller ever hands in an out-of-range value), then round instead
        // of truncating. (n+1)/2*255 puts exact centre at 127.5, which rounds to 128 - symmetric
        // 0..255 with the neutral position at 128, matching real DS4 hardware.
        var n = Math.Clamp(invert ? -normalized : normalized, -1.0, 1.0);
        return (byte)Math.Round((n + 1) / 2 * 255, MidpointRounding.AwayFromZero);
    }

    // Standard HID hat-switch encoding: 0=N,1=NE,2=E,3=SE,4=S,5=SW,6=W,7=NW,8=neutral - matches
    // ViGEm's own DualShock4DPadDirection values, replicated here since the raw-report path builds
    // wButtons by hand rather than going through that convenience enum.
    private static int ToDs4DPadHat(bool up, bool down, bool left, bool right)
    {
        if (up && right) return 1;
        if (down && right) return 3;
        if (down && left) return 5;
        if (up && left) return 7;
        if (up) return 0;
        if (right) return 2;
        if (down) return 4;
        if (left) return 6;
        return 8;
    }

    // Mirrors main.js's convertAnalog: normalizes the raw wire int32 into [-1, 1]. The old
    // "if (na > 1) fold back" branch was dead for any axis the wire actually sends (values stay
    // within ±32767), so this is now an explicit clamp. Dividing by 32767 (not 32767.5) makes the
    // extreme ±32767 map exactly to ±1 instead of leaving a sliver of range unreachable.
    private static double ConvertAnalog(int axis) => Math.Clamp(axis / 32767.0, -1.0, 1.0);

    // Round (not truncate) so the centre really lands on 0 and the extremes reach ±32767 - the old
    // *32766 truncation made the stick slightly asymmetric and cost a step at each end. Dead zones
    // are deliberately not added here: games apply their own, and stacking a second one breaks
    // small movements.
    private static short ToShortAxis(double normalized)
    {
        var scaled = Math.Round(Math.Clamp(normalized, -1.0, 1.0) * 32767.0, MidpointRounding.AwayFromZero);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    public void DisconnectAll()
    {
        // Public entry point (session teardown); serialize against Apply on the HID read thread.
        lock (_gate) DisconnectAllLocked();
    }

    // Caller must hold _gate (or be the only thread touching the pads, e.g. from Mode's setter).
    private void DisconnectAllLocked()
    {
        for (var id = 1; id <= 4; id++)
        {
            if (_xbox360Controllers[id] is not null) UnplugXbox360At(id);
            if (_ds4Controllers[id] is not null) UnplugDs4At(id);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            DisconnectAllLocked();
            // Belt-and-suspenders: UnplugDs4At already cancels/disposes each drain CTS, but make
            // sure nothing is left behind if a slot was somehow skipped.
            for (var id = 0; id < _ds4DrainCts.Length; id++)
            {
                try { _ds4DrainCts[id]?.Dispose(); } catch { /* best-effort teardown */ }
                _ds4DrainCts[id] = null;
            }
            // Best-effort and null-safe: a hub that never got as far as creating the client (no
            // ViGEmBus) must still dispose cleanly, and ViGEmClient.Dispose itself must not be able
            // to take the process down on the way out.
            try { _client?.Dispose(); } catch (Exception ex) { Logger.Log("VirtualGamepad", $"ViGEm client dispose failed: {ex.Message}"); }
            _client = null;
        }
    }
}
