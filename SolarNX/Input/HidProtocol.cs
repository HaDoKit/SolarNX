using System.Buffers.Binary;

namespace SolarNX.Input;

/// <summary>
/// One decoded controller's state from the SolarNX HID packet.
/// </summary>
public readonly struct ControllerState
{
    public required ushort HeldKeys { get; init; }
    public required int LJoyX { get; init; }
    public required int LJoyY { get; init; }
    public required int RJoyX { get; init; }
    public required int RJoyY { get; init; }

    /// <summary>Real acceleration (g) and angular velocity (rad/s, NOT an accumulated angle) from
    /// this controller's own motion sensor, per the client's libnx HidSixAxisSensorState. Each
    /// controller now carries its own reading - an earlier protocol version had a single shared
    /// motion block applied to controller index 0 only ("the primary player"); see
    /// VirtualGamepadHub.ApplyDs4State, the only consumer of this today.</summary>
    public required float AccelX { get; init; }
    public required float AccelY { get; init; }
    public required float AccelZ { get; init; }
    public required float GyroX { get; init; }
    public required float GyroY { get; init; }
    public required float GyroZ { get; init; }

    public bool A => IsSet(0);
    public bool B => IsSet(1);
    public bool X => IsSet(2);
    public bool Y => IsSet(3);
    public bool LS => IsSet(4);
    public bool RS => IsSet(5);
    public bool L => IsSet(6);
    public bool R => IsSet(7);
    public bool ZL => IsSet(8);
    public bool ZR => IsSet(9);
    public bool Plus => IsSet(10);
    public bool Minus => IsSet(11);
    public bool Left => IsSet(12);
    public bool Up => IsSet(13);
    public bool Right => IsSet(14);
    public bool Down => IsSet(15);

    private bool IsSet(int bit) => ((HeldKeys >> bit) & 1) != 0;
}

/// <summary>Which app the Switch client wants the PC host to launch/focus, chosen once via the
/// on-screen menu (menu.c) before the input thread starts and sent unchanged on every JoyPkg for
/// the rest of the process's life. Wire value carried in JoyPkg.appTarget (see network.h on the
/// client). Declared as a ulong-backed enum to mirror the wire field's uint64_t type exactly - see
/// network.h's comment on why that field is a uint64_t rather than uint32_t (alignment/padding).</summary>
public enum AppTarget : ulong
{
    BigPicture = 0,
    ShadPs4 = 1,

    /// <summary>A game from the host-side library (Library/GameLibrary) - which one is in
    /// <see cref="HidPacket.LibraryEntryId"/>.</summary>
    Library = 2,
}

/// <summary>
/// Sent once by this host, immediately after the HID TCP connection is accepted and before any
/// HidPacket traffic - lets the client size its video/audio receive buffers (fifo_size, etc.) from
/// this session's real configured values instead of guessing a default or measuring the stream
/// after the fact. Mirrors the client's SolarNxSessionConfig (network.h) field-for-field: 7x
/// uint32 little-endian, 28 bytes total, no framing/marker needed since it's always the first 28
/// bytes written to a freshly-accepted connection.
/// </summary>
public sealed class SessionConfig
{
    public const int WireSize = 28;

    public required uint VideoBitrateKbps { get; init; }
    public required uint VideoWidth { get; init; }
    public required uint VideoHeight { get; init; }
    public required uint VideoFps { get; init; }
    public required uint AudioBitrateKbps { get; init; }
    public required uint AudioSampleRate { get; init; }
    public required uint AudioChannels { get; init; }

    public byte[] ToBytes()
    {
        var buffer = new byte[WireSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), VideoBitrateKbps);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), VideoWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), VideoHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12), VideoFps);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), AudioBitrateKbps);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), AudioSampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), AudioChannels);
        return buffer;
    }
}

public sealed class HidPacket
{
    public const int PayloadSize = 224;

    public required ControllerState[] Controllers { get; init; }
    public required uint TouchX1 { get; init; }
    public required uint TouchY1 { get; init; }
    public required uint ControllerCount { get; init; }
    public required AppTarget AppTarget { get; init; }

    /// <summary>Height of the Switch's own screen output: 720 handheld, 1080 docked (0 from a client
    /// that doesn't say). With automatic resolution the stream follows it. In the upper half of what
    /// used to be the u64 appTarget - the packet size and every other offset are unchanged.</summary>
    public required uint DisplayHeight { get; init; }

    /// <summary>GameEntry.Id picked on the Switch when <see cref="AppTarget"/> is Library (0
    /// otherwise). Carried in the slot that used to be the never-read frameRate field, so the packet
    /// size and every other offset are unchanged.</summary>
    public required uint LibraryEntryId { get; init; }

    /// <summary>Link-quality telemetry, free-running counters/last-known-values from the client -
    /// see the client's network.h doc comment on SolarNxHidPacket's matching fields. Consumed by
    /// <see cref="SolarNX.Session.AdaptiveBitrateController"/>, which diffs successive packets
    /// rather than reading these as absolute values (see that class's doc comment for why).</summary>
    public required uint VideoReconnectCount { get; init; }
    public required uint VideoMeasuredBitrateKbps { get; init; }
    public required uint AudioReconnectCount { get; init; }
    public required uint AudioConcealedFrameCount { get; init; }

    /// <summary>Video frames the Switch could not rebuild from the parity (it then waits for the
    /// next keyframe) and datagrams it did rebuild - free-running counters from the client's video
    /// reassembly (Client/video/reassembly.h). On the wire where touchX2/Y2 used to be.</summary>
    public required uint VideoLostFrameCount { get; init; }
    public required uint VideoRecoveredPacketCount { get; init; }

    /// <summary>
    /// Mirrors the client's SolarNxHidPacket (network.h) field-for-field: 4x controller blocks
    /// (HeldKeys u32, LJoyX/Y i32, RJoyX/Y i32, accelX/Y/Z f32, gyroX/Y/Z f32 - 44 bytes each),
    /// touchX1,Y1 (u32), videoLostFrameCount, videoRecoveredPacketCount (u32, formerly touchX2/Y2),
    /// libraryEntryId (u32, formerly frameRate), controllerCount (u32),
    /// appTarget (u32), displayHeight (u32) - together the former u64 appTarget - then the 4 telemetry
    /// u32 fields above (16 bytes).
    /// </summary>
    public static HidPacket Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PayloadSize)
            throw new ArgumentException($"Expected {PayloadSize} bytes, got {payload.Length}");

        var controllers = new ControllerState[4];
        var offset = 0;
        for (var i = 0; i < 4; i++)
        {
            var heldKeys = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
            var lJoyX = BinaryPrimitives.ReadInt32LittleEndian(payload[(offset + 4)..]);
            var lJoyY = BinaryPrimitives.ReadInt32LittleEndian(payload[(offset + 8)..]);
            var rJoyX = BinaryPrimitives.ReadInt32LittleEndian(payload[(offset + 12)..]);
            var rJoyY = BinaryPrimitives.ReadInt32LittleEndian(payload[(offset + 16)..]);
            var accelX = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 20)..]);
            var accelY = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 24)..]);
            var accelZ = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 28)..]);
            var gyroX = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 32)..]);
            var gyroY = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 36)..]);
            var gyroZ = BinaryPrimitives.ReadSingleLittleEndian(payload[(offset + 40)..]);
            controllers[i] = new ControllerState
            {
                HeldKeys = (ushort)heldKeys,
                LJoyX = lJoyX,
                LJoyY = lJoyY,
                RJoyX = rJoyX,
                RJoyY = rJoyY,
                AccelX = accelX,
                AccelY = accelY,
                AccelZ = accelZ,
                GyroX = gyroX,
                GyroY = gyroY,
                GyroZ = gyroZ,
            };
            offset += 44;
        }

        var touchX1 = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
        var touchY1 = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
        var videoLostFrameCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 8)..]);
        var videoRecoveredPacketCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 12)..]);
        offset += 16;

        var libraryEntryId = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
        var controllerCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
        offset += 8;

        var appTargetRaw = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
        // Defensive default: anything other than a known value (e.g. a mismatched/older client
        // build) falls back to Big Picture rather than an undefined enum value propagating further.
        var appTarget = appTargetRaw is (uint)AppTarget.BigPicture or (uint)AppTarget.ShadPs4 or (uint)AppTarget.Library
            ? (AppTarget)appTargetRaw
            : AppTarget.BigPicture;
        var displayHeight = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
        offset += 8;

        var videoReconnectCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
        var videoMeasuredBitrateKbps = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
        var audioReconnectCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 8)..]);
        var audioConcealedFrameCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 12)..]);

        return new HidPacket
        {
            Controllers = controllers,
            TouchX1 = touchX1,
            TouchY1 = touchY1,
            ControllerCount = controllerCount,
            AppTarget = appTarget,
            DisplayHeight = displayHeight,
            LibraryEntryId = libraryEntryId,
            VideoReconnectCount = videoReconnectCount,
            VideoMeasuredBitrateKbps = videoMeasuredBitrateKbps,
            AudioReconnectCount = audioReconnectCount,
            AudioConcealedFrameCount = audioConcealedFrameCount,
            VideoLostFrameCount = videoLostFrameCount,
            VideoRecoveredPacketCount = videoRecoveredPacketCount,
        };
    }
}

/// <summary>One unit off the Switch's HID stream: a HID packet, or a control message
/// (Session/ControlWire.cs) - exactly one of the two is set.</summary>
public readonly record struct HidFrame(HidPacket? Packet, SolarNX.Session.ControlWire.ClientMessage Message, byte[]? Payload);

/// <summary>
/// Extracts framed units out of the Switch's HID byte stream: 8x0xFF marker + a fixed 224-byte
/// HidPacket, or (protocol 1.1) 8x0xFE marker + u16 length + u8 type + payload, a control message.
/// The original main.js end-marker is a substring match on a hex string, not byte-aligned, so instead
/// of reproducing that exact (ambiguous) pattern we rely on the unambiguous start markers + known
/// lengths and resync on the next start marker for whatever trailing bytes follow.
///
/// Implementation history (why a ring buffer): the first version buffered every byte in a
/// <c>List&lt;byte&gt;</c> and, per incoming chunk, re-ran a hand-written IndexOf over the WHOLE
/// buffer for both markers and parsed packets via GetRange().ToArray() - O(buffered bytes × 8) per
/// chunk plus a fresh 224-byte array per packet, all on the session's read thread at ~120 packets/s
/// (~2 Feed calls per packet at realistic read sizes). The parser is now a fixed ring buffer with
/// monotonic head/tail/scan positions: each candidate byte is tested as a marker start exactly once,
/// no byte is copied out of the ring for scanning, and a packet is parsed from one contiguous
/// 224-byte staging copy (a plain memcpy; the resulting HidPacket object graph is still allocated
/// per packet - it is the public API every consumer holds). Wire sizes are mirrored by hand from
/// Client/network/network.h (SOLARNX_HID_MARKER_SIZE 8, SOLARNX_HID_PAYLOAD_SIZE 224, enforced by
/// _Static_assert there) and Client/control/control.h (CONTROL_MAX_PAYLOAD 1024) - the two repos
/// have no shared build, so those constants are the only cross-check.
///
/// Resync semantics (identical to the old implementation): the earliest of the two markers wins;
/// garbage before any marker is discarded; a marker with an invalid control length is skipped whole
/// (scanning resumes right after its 8 bytes, and candidates starting inside a skipped marker are
/// never tested - 8x0xFF cannot start inside 8x0xFE anyway); a frame that hasn't fully arrived
/// waits, keeping everything from its marker on.
/// </summary>
public sealed class HidFrameReader
{
    private const int MarkerLength = 8;

    // The longest unit that can sit half-received in the buffer: control marker + u16 length +
    // type + the largest payload (a HID packet's 8+224 is shorter).
    private const int MaxPendingUnit = MarkerLength + 2 + 1 + SolarNX.Session.ControlWire.MaxPayload;

    // Power of two, so ring indexing is a plain mask. Sized above the worst realistic combination:
    // a half-received unit (MaxPendingUnit = 1035) plus the largest read chunk the hot path feeds
    // (SessionController reads 4096 at a time) - so on a protocol-respecting Switch the overflow
    // guard below can never fire. It exists purely as a bounded-memory safety net.
    private const int Capacity = 8192;
    private const int Mask = Capacity - 1;

    private readonly byte[] _ring = new byte[Capacity];
    private readonly byte[] _stage = new byte[HidPacket.PayloadSize]; // contiguous copy for HidPacket.Parse

    // Monotonic positions into the (masked) ring - far less bookkeeping than index+count pairs.
    private long _start; // oldest retained byte
    private long _end;   // one past the newest appended byte
    private long _scan;  // next candidate position to test as a marker start

    /// <summary>Feeds a read chunk into the buffer. Hot-path entry, allocation-free; frames are
    /// then drained with <see cref="TryRead"/>.</summary>
    public void Append(byte[] chunk, int length)
    {
        // A chunk at least as large as the whole ring cannot be appended at all: the copy loop
        // below would wrap around and self-erase its own earlier bytes, and _end would advance past
        // what the ring can address consistently - breaking `_end - _start <= Capacity` and every
        // later read. So this case is handled up front: keep only the chunk's LAST Capacity bytes
        // and resync from zero. Everything still buffered is dropped, including any half-received
        // frame - one lost frame beats a corrupted ring; the marker scan then starts clean and the
        // ordinary resync logic finds the next real marker. The only live caller sends at most
        // SessionController's 4096-byte reads, so this guards the public API, not the hot path.
        if (length >= Capacity)
        {
            var skip = length - Capacity;
            _scan = _start = _end;
            for (var i = 0; i < Capacity; i++)
                _ring[(_end + i) & Mask] = chunk[skip + i];
            _end += Capacity;
            return;
        }
        // Overflow policy: never grow without bound the way the old List-based parser would have.
        // Reachable only with a peer flooding garbage (a pending unit can never legitimately
        // exceed MaxPendingUnit, see Capacity above). History: this used to drop just enough of
        // the OLDEST bytes for the chunk to fit and merely clamp _scan rightwards - but a drop
        // that lands between a marker and its payload tail orphans that frame's end, and the next
        // marker further right could then be read with the wrong (older) body: one possible false
        // frame per overflow. So ANY overflow now drops the whole retained span and resyncs the
        // scan with it (_scan = _start = _end): the chunk appended below is scanned from its very
        // first byte. Feed()'s equivalence with the old parser is unchanged on every
        // non-overflowing path - the semantics only change in this overflow scenario.
        if (_end - _start + length > Capacity)
        {
            _scan = _start = _end;
        }
        for (var i = 0; i < length; i++)
            _ring[(_end + i) & Mask] = chunk[i];
        _end += length;
    }

    /// <summary>Drains the next complete frame from the buffer, if one has fully arrived. Returns
    /// false otherwise - the caller just feeds more bytes and calls again. The hot path
    /// (SessionController's read loop) uses Append+TryRead directly; the iterator-based
    /// <see cref="Feed"/> wraps exactly these two.</summary>
    public bool TryRead(out HidFrame frame)
    {
        while (true)
        {
            // Scan for the earliest of the two markers. Each candidate is tested exactly once per
            // its lifetime: a full mismatch advances _scan past it, and the loop below only ever
            // resumes at the last _scan (or further right), so a mismatched byte is never retested.
            var found = -1L;
            var controlAtFound = false;
            var p = _scan;
            while (p + MarkerLength <= _end)
            {
                var isFf = true;
                var isFe = true;
                for (var i = 0; i < MarkerLength; i++)
                {
                    var b = _ring[(p + i) & Mask];
                    isFf &= b == 0xFF;
                    isFe &= b == 0xFE;
                }
                if (isFf || isFe)
                {
                    found = p;
                    controlAtFound = isFe;
                    break;
                }
                p++;
            }

            if (found < 0)
            {
                // Nothing matched anywhere: only bytes that can still turn out to be a split
                // marker (the ones from _end-7 on) are worth keeping - everything before _scan is
                // discarded. Same effect as the old parser's "keep a marker's worth of tail".
                _scan = Math.Max(_scan, _end - (MarkerLength - 1));
                _start = _scan;
                frame = default;
                return false;
            }

            // A marker (complete or not): everything before it is garbage the old parser also
            // discarded when it waited for a frame (`RemoveRange(0, startIdx)`).
            _scan = found;
            _start = found;

            if (!controlAtFound)
            {
                if (_end - found < MarkerLength + HidPacket.PayloadSize) { frame = default; return false; }
                // One contiguous memcpy into the staging buffer - a packet may straddle the ring
                // wrap, and HidPacket.Parse wants a contiguous span. This copy is the only byte
                // movement on the packet path.
                for (var i = 0; i < HidPacket.PayloadSize; i++)
                    _stage[i] = _ring[(found + MarkerLength + i) & Mask];
                _scan = _start = found + MarkerLength + HidPacket.PayloadSize;
                frame = new HidFrame(HidPacket.Parse(_stage), default, null);
                return true;
            }

            var payloadStart = found + MarkerLength;
            if (_end - found < MarkerLength + 2) { frame = default; return false; }
            var frameLength = _ring[payloadStart & Mask] | (_ring[(payloadStart + 1) & Mask] << 8);
            if (frameLength < 1 || frameLength > 1 + SolarNX.Session.ControlWire.MaxPayload)
            {
                // Not a real frame - resync after this marker, exactly like the old parser's
                // RemoveRange(0, payloadStart): the marker itself is consumed, and candidates
                // starting inside it are never retested (8x0xFF cannot begin inside 8x0xFE).
                _scan = _start = payloadStart;
                continue;
            }
            if (_end - found < MarkerLength + 2 + frameLength) { frame = default; return false; }
            var body = new byte[frameLength - 1];
            for (var i = 0; i < body.Length; i++)
                body[i] = _ring[(payloadStart + 3 + i) & Mask];
            var type = (SolarNX.Session.ControlWire.ClientMessage)_ring[(payloadStart + 2) & Mask];
            _scan = _start = payloadStart + 2 + frameLength;
            frame = new HidFrame(null, type, body);
            return true;
        }
    }

    // The original public shape, kept for compatibility: takes a plain array/length (iterator
    // methods cannot use ref struct types like Span<T>, the reason the old signature was chosen)
    // and yields every frame the chunk completes. This iterator allocates once per call, so the
    // hot path should prefer Append + TryRead - the semantics are shared with that pair either way.
    public IEnumerable<HidFrame> Feed(byte[] chunk, int length)
    {
        Append(chunk, length);
        while (TryRead(out var frame)) yield return frame;
    }
}
