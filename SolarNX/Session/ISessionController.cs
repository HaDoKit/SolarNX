using SolarNX.Input;

namespace SolarNX.Session;

/// <summary>The connection to the Switch that drives the app's lifecycle - the Wi-Fi
/// <see cref="SessionController"/> (TCP, the PC dials the Switch) or the experimental
/// <see cref="InternetSession"/> (one UDP port, the Switch dials the PC), or both behind
/// <see cref="AutoSession"/>.</summary>
public interface ISessionController : IAsyncDisposable
{
    /// <summary>The first input packet of a session - its AppTarget picks what to launch.</summary>
    event Action<HidPacket>? SessionStarted;
    event Action? SessionStopped;
    event Action<HidPacket>? PacketReceived;

    /// <summary>Read in a SessionStopped handler: true when the session ended because the link
    /// dropped (the Switch went silent or reconnected), not because the player or the PC ended it.
    /// The Switch is then likely to come straight back for the same game, so a library game is kept
    /// running for a while instead of being closed (AppOrchestrator.OnSessionStopped). Always false
    /// in Wi-Fi mode, which keeps its 0.2.4 behaviour.</summary>
    bool LastStopWasDropout { get; }

    /// <summary>A control message from the Switch (Session/ControlWire.cs), Hello included. Raised
    /// on the network thread.</summary>
    event Action<ControlWire.ClientMessage, byte[]>? ControlReceived;

    /// <summary>The Switch's version as it announced it for the current connection - null until it
    /// did, and for a Switch that never does (0.2.4).</summary>
    PeerVersion? SessionPeer { get; }

    void Start();
    void Stop();

    /// <summary>Ends the current session (if any) without disarming - the controller keeps waiting
    /// for the next one.</summary>
    void ForceDisconnect();

    /// <summary>Sends a control message to the Switch if the current one understands them (it
    /// announced protocol 1.1+); otherwise drops it and returns false. Any thread, never blocks.</summary>
    bool SendControl(ControlWire.HostMessage type, ReadOnlySpan<byte> payload);
}
