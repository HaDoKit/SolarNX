using System.Net;
using SolarNX.Input;

namespace SolarNX.Session;

/// <summary>
/// Auto mode: the Wi-Fi <see cref="SessionController"/> and the <see cref="InternetSession"/> run side
/// by side, and the Switch decides which one carries a session - at home it waits for the PC to dial
/// it, away it says Hello to the PC. This side only follows.
///
/// There is never more than one session: a transport must claim <see cref="_owner"/> before it raises
/// SessionStarted, and gives it back once its SessionStopped has been handled.
/// </summary>
public sealed class AutoSession : ISessionController
{
    private readonly Config _config;
    private readonly SessionController _wifi;
    private readonly InternetSession _internet;

    // _lock only guards _owner and is never held while calling into a sub-session: InternetSession
    // claims from inside its own lock.
    private readonly object _lock = new();
    private ISessionController? _owner;
    private volatile bool _lastStopWasDropout;

    public event Action<HidPacket>? SessionStarted;
    public event Action? SessionStopped;
    public event Action<HidPacket>? PacketReceived;
    public event Action<ControlWire.ClientMessage, byte[]>? ControlReceived;

    /// <param name="bindByAddress">Called with every paired Hello's source address and device id,
    /// so an address typed by hand gets its device bound.</param>
    public AutoSession(Config config, SwitchCompatibility compatibility, Func<bool>? clientAliveOverride = null,
        Action<IPAddress, string>? bindByAddress = null)
    {
        _config = config;
        _wifi = new SessionController(config, compatibility, clientAliveOverride)
        {
            HoldDialing = () => IsOwner(_internet!),
            TryBeginSession = () => TryClaim(_wifi!),
            QuietConnectFailures = true, // away from home every dial fails, for hours
        };
        _internet = new InternetSession(config, compatibility)
        {
            // The same Switch saying Hello has left Wi-Fi (PeerConnected below drops that side);
            // another one must wait for the running Wi-Fi session to end.
            IsBusyElsewhere = (deviceId, from) =>
            {
                var id = Convert.ToHexString(deviceId);
                bindByAddress?.Invoke(from, id); // first, so the comparison sees the binding
                return IsOwner(_wifi) && id != _config.ClientDeviceId;
            },
            TryBeginSession = () => TryClaim(_internet!),
        };

        // A Hello means this Switch chose the Internet path: a Wi-Fi connection still open is stale
        // (it left the network without closing it) and would keep routing everything to Wi-Fi.
        _internet.PeerConnected += _wifi.DropForTakeover;

        _wifi.SessionStarted += packet => SessionStarted?.Invoke(packet);
        _internet.SessionStarted += packet =>
        {
            _wifi.ForceDisconnect(); // an idle pre-session connection must not outlive this
            SessionStarted?.Invoke(packet);
        };
        Forward(_wifi);
        Forward(_internet);
    }

    private void Forward(ISessionController source)
    {
        source.SessionStopped += () =>
        {
            _lastStopWasDropout = source.LastStopWasDropout;
            // Released only afterwards, so the next session can't start before this stop was seen.
            try { SessionStopped?.Invoke(); }
            finally
            {
                lock (_lock)
                    if (_owner == source) _owner = null;
            }
        };
        source.PacketReceived += packet => PacketReceived?.Invoke(packet);
        // Replies go to the active transport, so only its messages are taken.
        source.ControlReceived += (type, payload) =>
        {
            if (Active == source) ControlReceived?.Invoke(type, payload);
        };
    }

    private bool TryClaim(ISessionController who)
    {
        lock (_lock)
        {
            if (_owner is not null && _owner != who) return false;
            _owner = who;
            return true;
        }
    }

    private bool IsOwner(ISessionController who)
    {
        lock (_lock) return _owner == who;
    }

    // The running session's transport; without one, whichever the Switch is currently reachable on.
    private ISessionController Active
    {
        get
        {
            lock (_lock)
                if (_owner is not null) return _owner;
            if (_wifi.IsLinkUp) return _wifi;
            return _internet.Peer is not null ? _internet : _wifi;
        }
    }

    /// <summary><see cref="ConnectionMode.Wifi"/> or <see cref="ConnectionMode.Internet"/>: where
    /// video, audio and the library have to go right now.</summary>
    public ConnectionMode ActiveMode => Active == _internet ? ConnectionMode.Internet : ConnectionMode.Wifi;

    /// <summary>The Internet half - for pairing and the library transfer.</summary>
    public InternetSession Internet => _internet;

    /// <summary>The Wi-Fi half.</summary>
    public SessionController Wifi => _wifi;

    public bool LastStopWasDropout => _lastStopWasDropout;
    public PeerVersion? SessionPeer => Active.SessionPeer;
    public bool SendControl(ControlWire.HostMessage type, ReadOnlySpan<byte> payload) => Active.SendControl(type, payload);
    public void ForceDisconnect() => Active.ForceDisconnect();

    public void Start()
    {
        _internet.Start();
        _wifi.Start();
    }

    public void Stop()
    {
        _wifi.Stop();
        _internet.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        await _wifi.DisposeAsync();
        await _internet.DisposeAsync();
    }
}
