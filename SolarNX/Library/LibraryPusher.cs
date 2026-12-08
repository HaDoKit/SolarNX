using System.Net.Sockets;

namespace SolarNX.Library;

/// <summary>
/// Keeps the Switch's copy of the library current. While armed it dials ClientIp:LibraryPort every
/// few seconds (the Switch listens from app start, so the list is there even on the very first menu,
/// before any HID session exists), offers the current content hash, and sends the payload only if
/// the Switch asks for it - see LibraryWire for the exchange. Separate from the HID connection on
/// purpose: HID only exists during a session, and the menu needs the list before one starts.
///
/// The payload (covers re-encoded as Switch-sized JPEGs) is built lazily and cached until the
/// library changes, so an idle armed host costs one connect + 32 bytes per interval.
/// </summary>
public sealed class LibraryPusher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    // A 0.2.4 Switch (library version 2) drops a version-3 header without answering; it then gets
    // version 2. Version 3 is tried again now and then - the Switch app may have been updated since.
    private static readonly TimeSpan LegacyRecheck = TimeSpan.FromSeconds(30);
    private bool _legacySwitch;
    private DateTime _nextVersionCheckUtc;

    private readonly Config _config;
    private readonly GameLibrary _library;
    private readonly Action<bool, uint> _onSwitchButtonLayout;
    private readonly Func<Session.InternetSession?> _internetSession;
    private readonly Func<Session.ConnectionMode> _effectiveMode;
    private readonly Session.SwitchCompatibility _compatibility;
    private readonly object _payloadLock = new();
    private (byte[] Payload, ulong Hash)? _cached;

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private bool? _lastAttemptOk; // only log on transitions - the Switch being off is the normal case

    // Heartbeat for a channel that never comes up (Switch off / wrong IP / port blocked): the
    // transition logs ("channel is up" / "channel unavailable") only fire on changes, so a channel
    // that is simply dead for hours would otherwise go completely quiet in SolarNX.log and be easy
    // to mistake for a channel that stopped being attempted. One line per
    // DeadChannelLogInterval while it stays down: how long it has been dead and the last reason.
    private static readonly TimeSpan DeadChannelLogInterval = TimeSpan.FromSeconds(60);
    private DateTime _downSinceUtc = DateTime.MinValue; // when the channel last went down (MinValue = not down)
    private DateTime _lastDownLogUtc = DateTime.MinValue;
    private string? _lastDownReason;

    // Backing for LastContactUtc, as a single atomic word. History: this used to be a plain
    // DateTimeOffset? property - but DateTimeOffset is a 12-byte struct with no atomic reads, and
    // it was written here (the pusher's exchange thread) while AppOrchestrator's
    // ClientAliveViaLibrary read it from the HID reader's pre-session hold logic: a reader could
    // catch the ticks half-updated mid-write. A long written with Interlocked.Exchange and read
    // with Volatile.Read keeps every exchange on one word; 0 means "never contacted".
    private long _lastContactTicks;

    /// <summary>When this host last successfully exchanged with the Switch on the library channel
    /// (a connect whose reply was read, TCP or UDP), or null if it never has. Consumed by
    /// AppOrchestrator as a liveness signal for the HID connection's pre-session idle timeout: while
    /// the Switch sits in its own menu it doesn't accept HID traffic, but the library channel keeps
    /// proving it is there - see SessionController's hold-open logic.</summary>
    public DateTimeOffset? LastContactUtc
    {
        get
        {
            var ticks = Volatile.Read(ref _lastContactTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    // The only writer of _lastContactTicks - called by whichever exchange just succeeded.
    private void MarkContact() => Interlocked.Exchange(ref _lastContactTicks, DateTimeOffset.UtcNow.UtcTicks);

    /// <param name="onSwitchButtonLayout">Called (on the thread pool) with the Switch's button layout
    /// and its revision after every exchange - the owner adopts it if it is newer.</param>
    /// <param name="internetSession">The current Internet session (null in Wi-Fi mode).</param>
    /// <param name="effectiveMode">When it says Internet, the library goes over that session's UDP
    /// channel to wherever the Switch is, not over TCP.</param>
    /// <param name="compatibility">Gets the Switch's version from every version-3 reply.</param>
    public LibraryPusher(Config config, GameLibrary library, Action<bool, uint> onSwitchButtonLayout, Func<Session.InternetSession?> internetSession, Func<Session.ConnectionMode> effectiveMode, Session.SwitchCompatibility compatibility)
    {
        _config = config;
        _library = library;
        _onSwitchButtonLayout = onSwitchButtonLayout;
        _internetSession = internetSession;
        _effectiveMode = effectiveMode;
        _compatibility = compatibility;
        _library.Changed += () => { lock (_payloadLock) _cached = null; };
    }

    public void Start()
    {
        Stop();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(ct));
    }

    /// <summary>Cancel -> bounded await of the loop -> dispose. Engineering diary: the old version
    /// cancelled and immediately disposed the CTS while RunAsync could still be inside a socket
    /// call using its token - a registration on a disposed CTS throws ObjectDisposedException. The
    /// loop exits promptly on cancellation (every wait is cancellable), so a 2s bound is enough;
    /// if it somehow does not, the CTS is still disposed and the task is left to unwind on its own.
    /// Never throws.</summary>
    public void Stop()
    {
        var cts = _runCts;
        _runCts = null;
        if (cts is null) return;

        var task = _runTask;
        _runTask = null;

        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
        try { task?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* RunAsync catches its own failures */ }
        catch (ObjectDisposedException) { /* shutdown race */ }
        try { cts.Dispose(); } catch (ObjectDisposedException) { /* already gone */ }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_config.IsValid())
            {
                try
                {
                    var attempted = await PushOnceAsync(ct);
                    if (!attempted)
                    {
                        // Internet mode and no Switch has said hello yet: a quiet idle, not a broken
                        // channel. Never log "unavailable" for this (the peer simply isn't there).
                        _lastAttemptOk = null;
                        _downSinceUtc = DateTime.MinValue;
                    }
                    else
                    {
                        if (_lastAttemptOk != true) Logger.Log("LibraryPusher", $"library channel to {Target} is up");
                        _lastAttemptOk = true;
                        _downSinceUtc = DateTime.MinValue;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (_lastAttemptOk != false)
                    {
                        Logger.Log("LibraryPusher", $"library channel to {Target} unavailable: {ex.Message}");
                        // The transition line above says why; the heartbeat below (if this keeps
                        // failing) adds "how long" - anchored from the moment the channel went down.
                        _downSinceUtc = DateTime.UtcNow;
                        _lastDownLogUtc = DateTime.UtcNow;
                    }
                    _lastDownReason = ex.Message;
                    _lastAttemptOk = false;
                    if (_downSinceUtc != DateTime.MinValue && DateTime.UtcNow - _lastDownLogUtc >= DeadChannelLogInterval)
                    {
                        Logger.Log("LibraryPusher", $"library channel still down for {(DateTime.UtcNow - _downSinceUtc).TotalSeconds:0}s - last reason: {_lastDownReason}");
                        _lastDownLogUtc = DateTime.UtcNow;
                    }
                }
            }

            try { await Task.Delay(Interval, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private string Target => _effectiveMode() == Session.ConnectionMode.Internet
        ? $"the Switch over UDP {Session.InternetSession.Port}"
        : $"{_config.ClientIp}:{_config.LibraryPort}";

    /// <returns>False only when there was nothing to try (Internet mode, no peer yet) - the caller
    /// treats that as idle rather than as a failed channel.</returns>
    private async Task<bool> PushOnceAsync(CancellationToken ct)
    {
        var (payload, hash) = GetPayload();

        if (_effectiveMode() == Session.ConnectionMode.Internet)
        {
            var session = _internetSession();
            if (session?.Peer is null) return false; // no Switch has said hello yet - nothing to push to
            var offer = await session.OfferLibraryAsync(hash, _config.SwitchButtonLayout, _config.ButtonLayoutRevision, ct)
                ?? throw new IOException("the Switch did not answer the library offer");
            // The Switch answered the offer - the channel made contact, same as a TCP reply would.
            MarkContact();
            _onSwitchButtonLayout(offer.SwapAbxy, offer.LayoutRevision);
            if (!offer.NeedsPayload) return true;
            await session.SendLibraryAsync(hash, payload, ct);
            Logger.Log("LibraryPusher", $"sent library to the Switch over UDP: {payload.Length / 1024}KB, hash {hash:X16}");
            return true;
        }

        // Auto mode with no Switch address yet: nothing to dial.
        if (string.IsNullOrWhiteSpace(_config.ClientIp)) return false;

        var legacy = _legacySwitch && DateTime.UtcNow < _nextVersionCheckUtc;
        try
        {
            await ExchangeAsync(payload, hash, legacy, ct);
        }
        catch (Exception ex) when (!legacy && ex is EndOfStreamException or IOException && !ct.IsCancellationRequested)
        {
            // The connection was taken and then dropped (closed or reset - it leaves the rest of our
            // header unread) without a reply: a Switch that only knows version 2. Ask it that way.
            if (!_legacySwitch) Logger.Log("LibraryPusher", "the Switch dropped the version-3 header - an older Switch app, retrying with version 2");
            _legacySwitch = true;
            _nextVersionCheckUtc = DateTime.UtcNow + LegacyRecheck;
            _compatibility.Report(Session.PeerVersion.Legacy);
            await ExchangeAsync(payload, hash, legacy: true, ct);
        }
        return true;
    }

    private async Task ExchangeAsync(byte[] payload, ulong hash, bool legacy, CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(_config.ClientIp, _config.LibraryPort, connectCts.Token);
        }

        var stream = client.GetStream();
        using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        replyCts.CancelAfter(ReplyTimeout);

        await stream.WriteAsync(LibraryWire.BuildHeader(hash, _config.SwitchButtonLayout, _config.ButtonLayoutRevision, legacy), replyCts.Token);

        var replyBytes = new byte[legacy ? LibraryWire.LegacyReplySize : LibraryWire.ReplySize];
        await stream.ReadExactlyAsync(replyBytes, replyCts.Token);
        // The reply has fully arrived - this channel just proved the Switch app is alive.
        MarkContact();
        if (!legacy)
        {
            _legacySwitch = false;
            var (version, extra) = LibraryWire.ParseReplyVersion(replyBytes);
            _compatibility.Report(version);
            if (!version.Compatible) return; // the Switch skips the payload too - nothing more to say
            // Drain the reply's extra bytes completely before touching anything else on the stream.
            // History: this used to be a single ReadExactlyAsync(new byte[Math.Min(extra, 4096u)]) -
            // it silently threw away everything past 4096. Harmless with today's protocol (extra is
            // always 0), but a future minor that appends more than 4096 bytes would have left those
            // unread on the stream instead of being skipped - so this reads exactly `extra` bytes,
            // in 4096-byte chunks from one reused buffer.
            if (extra > 0)
            {
                var drain = new byte[4096];
                while (extra > 0)
                {
                    var chunk = (int)Math.Min(extra, (uint)drain.Length);
                    await stream.ReadExactlyAsync(drain.AsMemory(0, chunk), replyCts.Token);
                    extra -= (uint)chunk;
                }
            }
        }
        var reply = LibraryWire.ParseReply(replyBytes);
        _onSwitchButtonLayout(reply.SwapAbxy, reply.LayoutRevision);

        if (!reply.NeedsPayload) return; // already has this exact library

        replyCts.CancelAfter(TimeSpan.FromSeconds(30)); // the payload itself can be a few MB with many covers
        await stream.WriteAsync(payload, replyCts.Token);
        Logger.Log("LibraryPusher", $"sent library to the Switch: {payload.Length / 1024}KB, hash {hash:X16}");
    }

    private (byte[] Payload, ulong Hash) GetPayload()
    {
        lock (_payloadLock)
        {
            _cached ??= LibraryWire.BuildPayload(_library.Snapshot());
            return _cached.Value;
        }
    }

    public void Dispose() => Stop();
}
