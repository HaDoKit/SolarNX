#include "network.h"

#include <stdio.h>
#include <string.h>
#include <errno.h>
#include <stdatomic.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <arpa/inet.h>
#include <unistd.h>
#include <poll.h>

#include "../common/logger/logger.h"
#include "../common/appstate/appstate.h"
#include "../settings/settings.h"
#include "../transport/transport.h"
#include "../control/control.h"

_Static_assert(sizeof(SolarNxHidPacket) == SOLARNX_HID_PAYLOAD_SIZE,
    "SolarNxHidPacket must stay exactly SOLARNX_HID_PAYLOAD_SIZE bytes - see network.h");
_Static_assert(sizeof(SolarNxSessionConfig) == SOLARNX_SESSION_CONFIG_SIZE,
    "SolarNxSessionConfig must stay exactly SOLARNX_SESSION_CONFIG_SIZE bytes - see network.h");

static const uint8_t s_hidMarker[SOLARNX_HID_MARKER_SIZE] = {
    0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
};

// Control messages to the PC (control/control.h) - same size, other bytes.
static const uint8_t s_controlMarker[SOLARNX_HID_MARKER_SIZE] = {
    0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE, 0xFE,
};

// Control messages from the PC, as they trickle in after the SessionConfig (u16 length, u8 type,
// payload). HID thread only.
static uint8_t s_hostStream[2 + CONTROL_MAX_PAYLOAD + 1];
static size_t s_hostStreamLength = 0;

// The IP_TOS currently set on the HID socket - follows the PC's traffic-priority option.
static int s_hidTos = 0;
#define HID_TOS_PRIORITY 0xB8 // DSCP EF (46) << 2: WMM voice/video on most routers

static int s_listenSock = -1;
static int s_clientSock = -1;
static atomic_bool s_hidConnected = false; // s_clientSock >= 0, for other threads

// The startup mode (settings.h) and the path of the current session: with s_sessionInternet the HID
// calls below go to transport.c's UDP session instead of the TCP socket. Fixed in Wi-Fi and Internet
// mode, chosen per connection in Auto.
static SettingsConnectionMode s_mode = SettingsConnection_Wifi;
static atomic_bool s_sessionInternet = false;
static atomic_bool s_internetActive = false; // between the Internet accept and the close

// Guards the two fields below - written by networkAcceptHid() (network thread), read by
// networkWaitForSessionConfig() (called from video.c on the main thread, and potentially audio.c
// on its own thread).
static Mutex s_sessionConfigMutex;
static SolarNxSessionConfig s_sessionConfig;
static bool s_sessionConfigReady = false;

// Sends exactly len bytes without ever entering a blocking send(): on the Ryubing emulator
// blocking socket operations hang (its own log warns "Blocking socket operations are not yet
// working properly"), and SO_SNDTIMEO is not honored there either - the old blocking send() could
// sit inside the syscall forever and take the HID thread with it (confirmed live: the first HID
// send after the SessionConfig read never returned on that emulator). Same shape as
// readSessionConfigPoll(): poll() for writability in 50ms slices, send(MSG_DONTWAIT) to move the
// bytes. The 3s budget is the one SO_SNDTIMEO used to give this path - once it runs out (or on any
// real error) the caller's existing "send failed" path takes over and reconnects instead of
// hanging.
static bool sendAllPoll(int sock, const void *data, size_t len)
{
    const uint8_t *p = (const uint8_t *)data;
    size_t sent = 0;
    uint64_t deadline = armTicksToNs(armGetSystemTick()) + 3000000000ULL; // 3s, as the old SO_SNDTIMEO
    while (sent < len)
    {
        uint64_t now = armTicksToNs(armGetSystemTick());
        if (now >= deadline)
        {
            errno = EAGAIN; // a budget timeout, the same contract readSessionConfigPoll() uses
            return false;
        }
        // Poll in at most 50ms slices, so the deadline is enforced by our own clock check above,
        // not by any single long syscall that an emulator might mishandle.
        uint64_t remaining = deadline - now;
        if (remaining > 50000000ULL)
            remaining = 50000000ULL;
        int waitMs = (int)((remaining + 999999ULL) / 1000000ULL);

        struct pollfd pfd = {.fd = sock, .events = POLLOUT};
        if (poll(&pfd, 1, waitMs) <= 0)
            continue; // not writable yet (or poll failed) - the deadline check above ends this

        ssize_t n = send(sock, p + sent, len - sent, MSG_DONTWAIT);
        if (n < 0)
        {
            if (errno == EAGAIN || errno == EWOULDBLOCK)
                continue; // the send buffer filled between poll and send - keep polling
            return false; // peer gone / hard error - the caller reconnects
        }
        if (n == 0)
            return false; // no progress; a live send() never returns 0 for len > 0
        sent += (size_t)n;
    }
    return true;
}

static char s_initError[64] = "";

static bool initFailed(const char *step, unsigned code)
{
    snprintf(s_initError, sizeof(s_initError), "%s failed (0x%x)", step, code);
    return false;
}

const char *networkInitError(void)
{
    return s_initError;
}

bool networkInit(void)
{
    SocketInitConfig cfg = *socketGetDefaultInitConfig();
    // Concurrently open once HID/video/audio are all running: HID's listen socket + its accepted
    // client socket (2), video's UDP socket (1), audio's UDP socket (1), and - in a DEBUG build -
    // logger.c's nxlink debug connection (1) = 5 persistent sockets across 3 threads, previously
    // undercounted as "one per stream" (6 covered only 3). Confirmed live: running HID+video+audio
    // together crashed after ~2s under real concurrent load (not immediately at socket-open time),
    // consistent with transient bsd:u session pressure from overlapping blocking calls across
    // threads, not just the static socket count - raised well past the known persistent-socket
    // count to leave headroom for that concurrency, not just the minimum that fits today.
    //
    // 16 now (was 12): the remote-control listener (control/remote.c, TCP 19004) is one more listen
    // socket plus, while the PC is attached, one accepted client - its own thread, same shape as
    // HID/library. Still headroom, not a tight count: HID listen+client, library listen+client,
    // remote listen+client, video UDP, audio UDP, and DEBUG's nxlink socket.
    //
    // 16 is libnx's hard maximum (NX_SESSION_MGR_MAX_SESSIONS, switch/sf/sessionmgr.h): anything higher
    // makes socketInitialize() fail and the app exit at start. The discovery probe's socket and Auto
    // mode (Wi-Fi listeners and transport.c at once) share these sessions: a bsd session is only held
    // for the duration of a call, so they are a concurrency pool, not a per-socket count.
    cfg.num_bsd_sessions = 16;

    // libnx's default UDP receive buffer is 0xA500 (~42KB, ~32 of the host's 1316-byte datagrams).
    // The host sends an H.264 keyframe every ~0.5s (VideoEncoder.cs's -g) and at this bitrate a
    // keyframe is often 60-150KB, pushed out as one burst at wired-LAN speed. Whatever doesn't fit
    // in the socket buffer before libavformat's UDP thread drains it is silently dropped - and a
    // keyframe missing its tail corrupts every frame predicted from it until the next keyframe,
    // which is exactly the reported "water running down glass for up to a second, then clean"
    // artifact. 256KB holds a worst-case keyframe burst with room to spare (~0.5s of stream at
    // 4Mbps). Only memory cost: the BSD transfer memory libnx allocates grows by about 0.85MB
    // (udp_rx_buf_size x sb_efficiency). video.c's URL also asks for a matching SO_RCVBUF
    // (buffer_size) - libavformat otherwise sets its own, smaller, default on the socket.
    cfg.udp_rx_buf_size = 0x40000;

    Result rc = socketInitialize(&cfg);
    if (R_FAILED(rc))
        return initFailed("socketInitialize", rc);

    mutexInit(&s_sessionConfigMutex);
    s_mode = settingsGetStartupMode();
    atomic_store(&s_sessionInternet, s_mode == SettingsConnection_Internet);

    // Internet mode: no HID TCP listener at all - the same call libraryStart() makes about its
    // own listener (library/library.c). The HID thread never runs this module's accept loop in
    // Internet mode (networkAcceptHid below routes to transport.c before ever looking at
    // s_listenSock), so a listener here would only serve to complete the PC's connects into the
    // kernel backlog and leave them hanging until the host gives up - the source of a connect/
    // reconnect loop on the PC side. Gating accept() on transportGetStatus() instead would be
    // dead code: nothing ever calls accept() on this socket in Internet mode, for as long as the
    // process lives - the mode is read once at startup and never changes, so there is no
    // "session ended, listener comes back" moment to re-create it for either; re-creating it
    // after a transport session would just re-open the hang window above. Without the listener a
    // mismatched PC dial (a PC still set to Wi-Fi mode while the Switch is in Internet mode)
    // gets a clean RST and fails fast on its own side, instead of a silent black hole.
    if (s_mode != SettingsConnection_Internet)
    {
        s_listenSock = socket(AF_INET, SOCK_STREAM, 0);
        if (s_listenSock < 0)
            return initFailed("HID socket(), errno", (unsigned)errno);

        int reuse = 1;
        setsockopt(s_listenSock, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));

        struct sockaddr_in addr;
        memset(&addr, 0, sizeof(addr));
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = INADDR_ANY;
        addr.sin_port = htons(SOLARNX_HID_PORT);

        if (bind(s_listenSock, (struct sockaddr *)&addr, sizeof(addr)) != 0)
            return initFailed("HID bind(), errno", (unsigned)errno);

        if (listen(s_listenSock, 1) != 0)
            return initFailed("HID listen(), errno", (unsigned)errno);
    }

    return true;
}

// True if the peer already closed/reset this connection. A non-blocking peek that reports EOF (0)
// or a hard error means it's gone; EAGAIN ("open, nothing to read") or data (the host's control
// messages that follow the SessionConfig) means a live session.
static bool connectionAlreadyClosed(int sock)
{
    uint8_t probe;
    ssize_t n = recv(sock, &probe, 1, MSG_PEEK | MSG_DONTWAIT);
    if (n == 0)
        return true;
    return n < 0 && errno != EAGAIN && errno != EWOULDBLOCK;
}

void networkSetSessionConfig(const SolarNxSessionConfig *config)
{
    mutexLock(&s_sessionConfigMutex);
    s_sessionConfig = *config;
    s_sessionConfigReady = true;
    mutexUnlock(&s_sessionConfigMutex);
}

// Reads the 28-byte SessionConfig off a freshly accepted socket without ever making a blocking
// syscall: on the Ryubing emulator (Ryujinx 1.4.0) blocking socket operations hang - its own log
// warns "Blocking socket operations are not yet working properly. Expect network errors." - and
// the old blocking recvAll() here could sit inside recv() until the config arrived, so no HID
// packet ever went out on that emulator at all. Same shape as networkWaitForHost(): poll() for
// readability (proven working there), recv(MSG_DONTWAIT) to drain. The budget is the same 5s the
// old SO_RCVTIMEO gave this read - the host writes the config immediately after connecting
// (SessionController.cs), so a longer silence is not a session.
static bool readSessionConfigPoll(int sock, SolarNxSessionConfig *out)
{
    uint8_t *p = (uint8_t *)out;
    size_t received = 0;
    uint64_t deadline = armTicksToNs(armGetSystemTick()) + 5000000000ULL; // 5s, as before
    while (received < sizeof(SolarNxSessionConfig))
    {
        uint64_t now = armTicksToNs(armGetSystemTick());
        if (now >= deadline)
        {
            errno = EAGAIN; // the caller logs a budget timeout as EAGAIN/EWOULDBLOCK - keep that contract
            return false;
        }
        // Poll in at most 50ms slices, so the deadline is enforced by our own clock check above,
        // not by any single long syscall that an emulator might mishandle.
        uint64_t remaining = deadline - now;
        if (remaining > 50000000ULL)
            remaining = 50000000ULL;
        int waitMs = (int)((remaining + 999999ULL) / 1000000ULL);

        struct pollfd pfd = {.fd = sock, .events = POLLIN};
        if (poll(&pfd, 1, waitMs) <= 0)
            continue; // nothing readable yet (or poll failed) - the deadline check above ends this

        ssize_t n = recv(sock, p + received, sizeof(SolarNxSessionConfig) - received, MSG_DONTWAIT);
        if (n == 0)
            return false; // peer closed mid-handshake
        if (n < 0)
        {
            if (errno != EAGAIN && errno != EWOULDBLOCK)
                return false;
            continue; // spurious wakeup, nothing actually readable - keep polling
        }
        received += (size_t)n;
    }
    return true;
}

static void beginInternetSession(void)
{
    // The Welcome already told us the PC's version (control.c), so there's no Hello to wait for.
    controlSessionReset();
    controlAssumePeerReady();
    atomic_store(&s_sessionInternet, true);
    atomic_store(&s_internetActive, true);
}

static int acceptWifi(void);

bool networkAcceptHid(void)
{
    // Every accept attempt is a fresh handshake: drop the previous session's config first, so
    // networkWaitForSessionConfig() (video.c) can't start a new stream off the old session's
    // values while this session's SessionConfig is still in flight. Used to stay true from the
    // previous session forever, which only ever worked because video.c happened to re-read it
    // in time.
    mutexLock(&s_sessionConfigMutex);
    s_sessionConfigReady = false;
    mutexUnlock(&s_sessionConfigMutex);

    if (s_mode == SettingsConnection_Internet)
    {
        transportBeginSession();
        SolarNxSessionConfig config;
        if (!transportWaitWelcome(&config))
            return false;
        // The Welcome usually arrived while the menu was open, before the reset above: without
        // publishing it again video.c waits for the config forever (sound, but no picture).
        networkSetSessionConfig(&config);
        beginInternetSession();
        return true;
    }

    if (s_listenSock < 0)
        return false;

    // Loops only to skip stale connections (acceptWifi returns 0 for those).
    if (s_mode == SettingsConnection_Wifi)
    {
        int result;
        while ((result = acceptWifi()) == 0)
            ;
        return result > 0;
    }

    // Auto: whichever comes first - a Wi-Fi dial (it wins a tie) or the Internet transport's session.
    while (appIsRunning())
    {
        struct pollfd pfd = {.fd = s_listenSock, .events = POLLIN};
        int ready = poll(&pfd, 1, 50);
        if (ready > 0)
        {
            int result = acceptWifi();
            if (result != 0)
                return result > 0;
            continue;
        }
        if (ready < 0)
            svcSleepThread(50000000ULL); // 50ms - don't spin

        SolarNxSessionConfig config;
        if (transportClaimSession(&config))
        {
            networkSetSessionConfig(&config); // the Welcome may predate the reset above
            beginInternetSession();
            logWrite("network", "session over the Internet transport");
            return true;
        }
    }
    return false;
}

// One accept + handshake on the listen socket: 1 = a session is up, 0 = a dead connection was skipped,
// -1 = accept() itself failed.
static int acceptWifi(void)
{
    struct sockaddr_in clientAddr;
    socklen_t addrLen = sizeof(clientAddr);
    memset(&clientAddr, 0, sizeof(clientAddr));

    int sock = accept(s_listenSock, (struct sockaddr *)&clientAddr, &addrLen);
    if (sock < 0)
    {
        logWrite("network", "accept() failed (errno %d)", errno);
        return -1;
    }

    // Without this, Nagle's algorithm can batch/delay these small (208-byte), frequent (~43Hz)
    // sends waiting for an ACK - a well-known source of exactly the kind of several-hundred-ms
    // input lag confirmed live here, even though the host already sets NoDelay on its end
    // (SessionController.cs) - that only affects the host's own socket, not this one, and this
    // side is the one actually producing the small frequent sends.
    int noDelay = 1;
    setsockopt(sock, IPPROTO_TCP, TCP_NODELAY, &noDelay, sizeof(noDelay));

    // While the app-selection menu is up nothing calls accept(), but the kernel still completes
    // the host's connects into the listen backlog; the host gives up on each after 3s of no HID data
    // and closes it. Confirmed live: right after a library game was picked, the first accept()
    // returned such a dead connection, its SessionConfig was still buffered, the first send failed -
    // and main.c read that as "the host ended the library session" and went straight back to the
    // menu, so the pick never reached the host at all. Runs here, before anything blocking on the
    // socket (it used to run only after the SessionConfig read below): skip anything already
    // closed and wait for a live connect (the host retries every ~1s).
    if (connectionAlreadyClosed(sock))
    {
        logWrite("network", "skipping a stale HID connection (host already closed it while we weren't accepting)");
        close(sock);
        return 0;
    }

    // sendAllPoll() now enforces its own 3s budget with poll() + MSG_DONTWAIT (see there), so
    // this is no longer load-bearing for the HID send path. Kept as a bound for any future
    // blocking send on this socket: if the host ever stops draining it (confirmed live: HID
    // silently stopped responding after several minutes, no error logged anywhere, consistent
    // with the send thread being stuck inside a blocking send() forever once the TCP send buffer
    // filled), a blocking send would otherwise hang forever with nothing to log.
    struct timeval sendTimeout;
    sendTimeout.tv_sec = 3;
    sendTimeout.tv_usec = 0;
    setsockopt(sock, SOL_SOCKET, SO_SNDTIMEO, &sendTimeout, sizeof(sendTimeout));

    // Kept from when the SessionConfig read below was a blocking recvAll() bounded by exactly
    // this timeout (a peer that connects but never sends anything - a stray port scan, a wedged
    // host - used to block this thread forever). Nothing on this socket sits in a blocking recv
    // anymore: the config read is polled (readSessionConfigPoll) and networkWaitForHost reads
    // with poll/MSG_DONTWAIT - so this never fires in practice, but if a future path ever does
    // block on recv it still gets the same 5s bound instead of hanging forever.
    struct timeval recvTimeout;
    recvTimeout.tv_sec = 5;
    recvTimeout.tv_usec = 0;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &recvTimeout, sizeof(recvTimeout));

    // The host (SessionController.cs) writes this immediately after connecting, before any
    // SolarNxHidPacket traffic starts the other way - read it now (non-blocking, polled - see
    // readSessionConfigPoll for why) before this accept is considered successful. A failure
    // here (connection dropped mid-handshake, etc.) is treated exactly like a failed accept -
    // the caller goes back to waiting for a fresh connection. A connection that drops
    // mid-handshake is skipped, not fatal: this used to return false, and the caller then
    // ended the HID thread for good - confirmed live: one failed handshake right after a
    // library game was picked left no HID session at all (black screen, and the hold-Minus
    // menu gesture - detected in the HID loop - dead too).
    SolarNxSessionConfig config;
    if (!readSessionConfigPoll(sock, &config))
    {
        // readSessionConfigPoll() reports the 5s budget running out as EAGAIN and leaves every
        // other failure's errno alone - distinguish the two for the log; both paths close the
        // socket and go back around to accept().
        if (errno == EAGAIN || errno == EWOULDBLOCK)
            logWrite("network", "no SessionConfig within 5s of the accept - skipping this connection");
        else
            logWrite("network", "HID handshake failed (errno %d) - waiting for the next connection", errno);
        close(sock);
        return 0;
    }

    mutexLock(&s_sessionConfigMutex);
    s_sessionConfig = config;
    s_sessionConfigReady = true;
    mutexUnlock(&s_sessionConfigMutex);

    s_hostStreamLength = 0;
    s_hidTos = 0;
    controlSessionReset();
    s_clientSock = sock;
    atomic_store(&s_sessionInternet, false);
    atomic_store(&s_hidConnected, true);
    return 1;
}

bool networkWaitForSessionConfig(SolarNxSessionConfig *out)
{
    while (appMainLoop()) // main thread only - see network.h
    {
        mutexLock(&s_sessionConfigMutex);
        bool ready = s_sessionConfigReady;
        if (ready)
            *out = s_sessionConfig;
        mutexUnlock(&s_sessionConfigMutex);

        if (ready)
            return true;

        svcSleepThread(50000000ULL); // 50ms - only actually waited on before the first session ever connects
    }

    return false;
}

bool networkSendHid(const SolarNxHidPacket *pkt)
{
    if (atomic_load(&s_sessionInternet))
        return transportSendInput(pkt);

    if (s_clientSock < 0)
        return false;

    // One send for marker + packet (audit L4): the two separate sendAll() calls used to go out as
    // two TCP segments. The wire bytes are identical - the same 8 marker bytes, then the same
    // 224-byte packet, same order - just handed to the kernel in one 232-byte buffer so they can
    // share a segment.
    uint8_t frame[SOLARNX_HID_MARKER_SIZE + SOLARNX_HID_PAYLOAD_SIZE];
    memcpy(frame, s_hidMarker, SOLARNX_HID_MARKER_SIZE);
    memcpy(frame + SOLARNX_HID_MARKER_SIZE, pkt, sizeof(*pkt));
    return sendAllPoll(s_clientSock, frame, sizeof(frame));
}

// One control frame on the HID TCP connection: marker, u16 length, u8 type, payload.
static bool sendControlFrame(uint8_t type, const uint8_t *payload, size_t length)
{
    uint8_t head[SOLARNX_HID_MARKER_SIZE + 3];
    memcpy(head, s_controlMarker, SOLARNX_HID_MARKER_SIZE);
    uint16_t frameLength = (uint16_t)(1 + length);
    memcpy(head + SOLARNX_HID_MARKER_SIZE, &frameLength, 2);
    head[SOLARNX_HID_MARKER_SIZE + 2] = type;
    return sendAllPoll(s_clientSock, head, sizeof(head)) && (length == 0 || sendAllPoll(s_clientSock, payload, length));
}

// Forwards the client log (common/logger) to the PC: starts every 1.5s or at 4KB pending, then one
// chunk per 25ms until the buffer is empty. Lowest priority - after input and control. Logs nothing.
#define LOG_CHUNK_PAYLOAD 1000
static bool flushLog(bool internet)
{
    static uint8_t chunk[LOG_CHUNK_PAYLOAD];
    static uint32_t seq = 0;
    static uint64_t lastFlush = 0, lastChunk = 0;
    static bool draining = false;

    if (!controlPeerReady()) // a PC without control messages would not understand it
        return true;
    uint64_t now = armTicksToNs(armGetSystemTick());
    if (!draining)
    {
        size_t pending = logUploadPending();
        if (pending == 0 || (pending < 4096 && now - lastFlush < 1500000000ULL))
            return true;
        draining = true;
    }
    if (now - lastChunk < 25000000ULL)
        return true;

    size_t n = logTakeUpload((char *)chunk + 4, sizeof(chunk) - 4);
    if (logUploadPending() == 0)
    {
        draining = false;
        lastFlush = now;
    }
    if (n == 0)
        return true;
    memcpy(chunk, &seq, 4);
    seq++;
    lastChunk = now;

    logUploadSuppress(true);
    bool ok = true;
    if (internet)
        transportSendLog(chunk, 4 + n); // a lost chunk shows up on the PC as a gap
    else if (s_clientSock >= 0)
        ok = sendControlFrame(ClientMessage_Log, chunk, 4 + n);
    logUploadSuppress(false);
    return ok;
}

bool networkFlushControl(void)
{
    // The PC's traffic-priority option (Options message) decides the mark on our input packets.
    bool internet = atomic_load(&s_sessionInternet);
    if (!internet && s_clientSock >= 0)
    {
        int tos = (controlOptions() & CONTROL_OPTION_TRAFFIC_PRIORITY) ? HID_TOS_PRIORITY : 0;
        if (tos != s_hidTos)
        {
            if (setsockopt(s_clientSock, IPPROTO_IP, IP_TOS, &tos, sizeof(tos)) == 0)
                logWrite("network", "HID packets now marked TOS 0x%02x", tos);
            else
                logWrite("network", "IP_TOS 0x%02x refused (errno %d)", tos, errno);
            s_hidTos = tos; // either way - don't retry every packet
        }
    }

    uint8_t type;
    static uint8_t payload[CONTROL_MAX_PAYLOAD];
    size_t length;
    while (controlTakeClientMessage(&type, payload, &length))
    {
        if (internet)
        {
            transportSendControl(type, payload, length);
            continue;
        }
        if (s_clientSock < 0 || !sendControlFrame(type, payload, length))
            return false;
    }
    return flushLog(internet);
}

// Hands every complete frame in s_hostStream to control.c and keeps the incomplete tail.
static bool parseHostStream(void)
{
    size_t pos = 0;
    while (s_hostStreamLength - pos >= 2)
    {
        uint16_t frameLength;
        memcpy(&frameLength, s_hostStream + pos, 2);
        if (frameLength < 1 || frameLength > CONTROL_MAX_PAYLOAD + 1)
        {
            logWrite("network", "bad control frame from the PC (length %u) - closing", frameLength);
            return false; // the stream can't be resynced: no marker on this direction
        }
        if (s_hostStreamLength - pos < 2u + frameLength)
            break;
        controlHandleHostMessage(s_hostStream[pos + 2], s_hostStream + pos + 3, frameLength - 1u);
        pos += 2u + frameLength;
    }
    memmove(s_hostStream, s_hostStream + pos, s_hostStreamLength - pos);
    s_hostStreamLength -= pos;
    return true;
}

bool networkWaitForHost(uint64_t timeoutNs)
{
    if (atomic_load(&s_sessionInternet) || s_clientSock < 0)
    {
        // Internet: transport.c's own thread receives (and hands control messages over).
        svcSleepThread(timeoutNs);
        return true;
    }

    uint64_t deadline = armTicksToNs(armGetSystemTick()) + timeoutNs;
    while (1)
    {
        uint64_t now = armTicksToNs(armGetSystemTick());
        if (now >= deadline)
            return true;
        int waitMs = (int)((deadline - now + 999999ULL) / 1000000ULL);

        struct pollfd pfd = {.fd = s_clientSock, .events = POLLIN};
        int ready = poll(&pfd, 1, waitMs);
        if (ready <= 0)
        {
            // Nothing to read, or poll itself failed - just pace like the plain sleep used to.
            if (ready < 0)
                svcSleepThread(deadline - now);
            return true;
        }

        ssize_t n = recv(s_clientSock, s_hostStream + s_hostStreamLength, sizeof(s_hostStream) - s_hostStreamLength, MSG_DONTWAIT);
        if (n == 0)
            return false; // the PC closed the connection
        if (n < 0)
        {
            if (errno == EAGAIN || errno == EWOULDBLOCK)
                continue;
            return false;
        }
        s_hostStreamLength += (size_t)n;
        if (!parseHostStream())
            return false;
    }
}

void networkCloseHidClient(void)
{
    if (s_mode == SettingsConnection_Internet || atomic_load(&s_internetActive))
    {
        transportEndSession();
        atomic_store(&s_internetActive, false);
        return;
    }

    if (s_clientSock >= 0)
    {
        close(s_clientSock);
        s_clientSock = -1;
    }
    atomic_store(&s_hidConnected, false);
}

bool networkHidConnected(void)
{
    return atomic_load(&s_hidConnected);
}

bool networkSessionIsInternet(void)
{
    return atomic_load(&s_sessionInternet);
}

bool networkInternetSessionActive(void)
{
    return atomic_load(&s_internetActive);
}

void networkExit(void)
{
    networkCloseHidClient();

    if (s_listenSock >= 0)
    {
        close(s_listenSock);
        s_listenSock = -1;
    }

    socketExit();
}
