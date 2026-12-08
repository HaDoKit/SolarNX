using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SolarNX.Session;

/// <summary>
/// LAN discovery: the Switch broadcasts a probe to UDP <see cref="Port"/>, this PC answers it, the
/// Switch lists the PCs that did and sends a claim to the one picked (by itself when only one
/// answered), so neither side needs the other's address typed in. Its own magic, independent of InternetWire,
/// little-endian, and nothing here is secret or trusted - it only says who is where. Mirrored by hand
/// on the Switch - change both sides together.
///
/// Header (8 bytes): u32 magic "SNXD", u8 type, u8 version (1), u16 zero.
///   Switch → broadcast  Probe (1)     device id[16], version[28] (<see cref="PeerVersion"/>)
///   PC → Switch         Announce (2)  host id[8], name[32] (UTF-8, zero-padded), u8 mode (0 Wi-Fi,
///                                     1 Internet, 2 Auto), u8 flags, u16 Internet port, version[28]
///   Switch → PC         Claim (3)     same layout as Probe, unicast: "this PC was picked".
///                                     Answered with an Announce, which serves as the acknowledgement.
/// Announce flags: bit0 streaming turned on, bit1 Internet listener up, bit2 rendezvous server set.
/// </summary>
public sealed class LanDiscovery : IDisposable
{
    public const int Port = 19005;

    private const uint Magic = 0x44584E53; // "SNXD"
    private const byte Version = 1;
    private const byte TypeProbe = 1;
    private const byte TypeAnnounce = 2;
    private const byte TypeClaim = 3;
    private const int HeaderSize = 8;
    private const int DeviceIdSize = 16;
    private const int HostIdSize = 8;
    private const int NameSize = 32;
    private const int ProbeSize = HeaderSize + DeviceIdSize + PeerVersion.WireSize;
    private const int AnnounceSize = HeaderSize + HostIdSize + NameSize + 4 + PeerVersion.WireSize;

    // A Claim has the Probe's layout, so ProbeSize covers both.
    // Anyone on the network can send probes: the answers are capped per source address, and the
    // bookkeeping is capped too so spoofed sources can't grow it without bound.
    private const int MaxAnswersPerSecond = 4;
    private const int MaxTracked = 256;

    private readonly Config _config;
    private readonly Func<bool> _isArmed;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<IPAddress, (long WindowStartMs, int Count)> _rate = new(); // receive loop only
    private readonly HashSet<string> _seen = new(); // receive loop only
    private UdpClient? _socket;
    private bool _disposed;

    /// <summary>A Switch asked who is here: its address and device id (hex). Raised on the thread
    /// pool, after the Announce was sent.</summary>
    public event Action<IPAddress, string>? ProbeReceived;

    /// <summary>The user picked this PC on a Switch: its address and device id (hex). Raised like
    /// <see cref="ProbeReceived"/>.</summary>
    public event Action<IPAddress, string>? ClaimReceived;

    public LanDiscovery(Config config, Func<bool> isArmed)
    {
        _config = config;
        _isArmed = isArmed;
    }

    /// <summary>Opens the port and starts answering. Never throws: without the port the app works as
    /// before, with the Switch's address typed in by hand.</summary>
    public void Start()
    {
        if (_disposed || _socket is not null) return;
        try
        {
            _socket = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            // An Announce the Switch no longer listens for (ICMP port unreachable) must not surface
            // as a ConnectionReset on the next receive - same as InternetSession's socket.
            const int SioUdpConnReset = -1744830452;
            _socket.Client.IOControl(SioUdpConnReset, new byte[] { 0 }, null);
        }
        catch (SocketException ex)
        {
            Logger.Log("LanDiscovery", $"cannot open UDP port {Port}, discovery is off: {ex.Message}");
            _socket?.Dispose();
            _socket = null;
            return;
        }
        var socket = _socket;
        var ct = _cts.Token;
        _ = Task.Run(() => ReceiveLoopAsync(socket, ct));
    }

    private async Task ReceiveLoopAsync(UdpClient socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveAsync(ct);
                Handle(socket, result.Buffer, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                Logger.Log("LanDiscovery", $"receive failed: {ex.Message}");
                // A socket that keeps failing (network stack reset) must not spin the CPU and the log.
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private void Handle(UdpClient socket, byte[] data, IPEndPoint from)
    {
        if (data.Length != ProbeSize || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic
            || data[4] is not (TypeProbe or TypeClaim) || data[5] != Version) return;
        if (!AllowAnswer(from.Address)) return;

        var announce = BuildAnnounce();
        try { socket.Send(announce, announce.Length, from); }
        catch (SocketException) { /* lost like any datagram - the Switch probes again */ }

        var deviceId = Convert.ToHexString(data, HeaderSize, DeviceIdSize);
        if (_seen.Count >= MaxTracked) _seen.Clear();
        if (_seen.Add(deviceId)) Logger.Log("LanDiscovery", $"Switch {deviceId[..8]} at {from.Address}");
        (data[4] == TypeClaim ? ClaimReceived : ProbeReceived)?.Invoke(from.Address, deviceId);
    }

    private bool AllowAnswer(IPAddress source)
    {
        var now = Environment.TickCount64;
        if (!_rate.TryGetValue(source, out var entry) || now - entry.WindowStartMs >= 1000)
        {
            if (_rate.Count >= MaxTracked) _rate.Clear();
            _rate[source] = (now, 1);
            return true;
        }
        if (entry.Count >= MaxAnswersPerSecond) return false;
        _rate[source] = (entry.WindowStartMs, entry.Count + 1);
        return true;
    }

    private byte[] BuildAnnounce()
    {
        var packet = new byte[AnnounceSize];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, Magic);
        packet[4] = TypeAnnounce;
        packet[5] = Version;

        var body = packet.AsSpan(HeaderSize);
        var hostId = Encoding.ASCII.GetBytes(_config.HostId);
        hostId.AsSpan(0, Math.Min(hostId.Length, HostIdSize)).CopyTo(body);
        // Encoder.Convert stops before a character that no longer fits, so the name is never cut
        // in the middle of a UTF-8 sequence.
        Encoding.UTF8.GetEncoder().Convert(Environment.MachineName, body.Slice(HostIdSize, NameSize), flush: true, out _, out _, out _);

        var mode = _config.ConnectionMode;
        var armed = _isArmed();
        var flags = 0;
        if (armed) flags |= 1;
        if (armed && mode != ConnectionMode.Wifi) flags |= 2;
        if (!string.IsNullOrWhiteSpace(_config.RendezvousServer)) flags |= 4;

        var tail = body[(HostIdSize + NameSize)..];
        tail[0] = mode switch { ConnectionMode.Internet => (byte)1, ConnectionMode.Auto => (byte)2, _ => (byte)0 };
        tail[1] = (byte)flags;
        BinaryPrimitives.WriteUInt16LittleEndian(tail[2..], InternetSession.Port);
        PeerVersion.Own().CopyTo(tail[4..]);
        return packet;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel(); // not disposed: the receive loop may still be looking at its token
        _socket?.Dispose();
        _socket = null;
    }
}
