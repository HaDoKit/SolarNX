#include "transport.h"
#include "../common/lang/lang.h"

#include <errno.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <netdb.h>
#include <unistd.h>

#include <switch.h>

#include "crypto.h"
#include "../settings/settings.h"
#include "../library/library.h"
#include "../common/logger/logger.h"
#include "../common/appstate/appstate.h"
#include "../control/control.h"
#include "../discovery/discovery.h"

#define WIRE_MAGIC     0x55584E53u // "SNXU"
#define WIRE_VERSION   2
#define WIRE_HEADER    8
#define WIRE_DEVICE_ID 16
#define WIRE_HOST_ID   SETTINGS_HOST_ID_SIZE
#define WIRE_NAME      32

enum {
    TYPE_HELLO = 1,
    TYPE_WELCOME = 2,
    TYPE_REJECT = 3,
    TYPE_INPUT = 4,
    TYPE_BYE = 5,
    TYPE_END = 6,
    TYPE_VIDEO = 7,
    TYPE_AUDIO = 8,
    TYPE_LIB_OFFER = 9,
    TYPE_LIB_REPLY = 10,
    TYPE_LIB_CHUNK = 11,
    TYPE_LIB_ACK = 12,
    TYPE_PAIR_START = 13,
    TYPE_PAIR_KEY = 14,
    TYPE_PAIR_NONCE_S = 15,
    TYPE_PAIR_NONCE_P = 16,
    TYPE_PAIR_RESULT = 17,
    TYPE_KEEPALIVE = 18,
    TYPE_KEEPALIVE_ACK = 19,
    TYPE_PUNCH = 20,          // PC -> PC's own NAT only; never handled here
    TYPE_CONTROL = 21,        // protocol 1.1: PC -> here, u8 type + payload (control/control.h)
    TYPE_CLIENT_CONTROL = 22, // protocol 1.1: here -> PC
    TYPE_PROFILE = 23,        // protocol 1.3: PC -> here, the rendezvous server, key and PC id
    TYPE_CLIENT_LOG = 24,     // here -> PC: u32 chunk seq, log bytes
};

enum {
    REJECT_NOT_PAIRED = 1,
    REJECT_BUSY = 2,
    REJECT_WRONG_VERSION = 3,
    REJECT_PAIRING_CLOSED = 4,
};

// Rendezvous server protocol - mirrors Server/RendezvousWire.cs.
#define RV_MAGIC   0x52584E53u // "SNXR"
#define RV_VERSION 1
#define RV_KEY     32
enum {
    RV_LOOKUP = 3,
    RV_PEER = 4,
    RV_RELAY_UP = 6,
    RV_RELAY_FROM = 9,
};

#define TICKS_PER_SECOND 19200000ULL // svcGetSystemTick's frequency
#define SEND_INTERVAL    (TICKS_PER_SECOND)       // Hello / Keepalive / pairing retries
#define PC_SILENT_RESET  (3 * TICKS_PER_SECOND)   // connected, but nothing valid from the PC: start over
#define PC_SILENT_END    (5 * TICKS_PER_SECOND)   // a session ends
#define RESOLVE_RETRY    (10 * TICKS_PER_SECOND)
#define PAIRING_TIMEOUT  (150 * TICKS_PER_SECOND) // the PC keeps pairing open for 2 minutes
#define LOOKUP_REFRESH   (15 * TICKS_PER_SECOND)  // not connected: ask the server again (the PC's address may change)
#define DIRECT_GRACE     (5 * TICKS_PER_SECOND)   // no answer over the direct path this long: try the relay

#define DISCOVERY_INTERVAL   (3 * TICKS_PER_SECOND)  // not connected: look on the local network this often
#define DISCOVERY_TIMEOUT_MS 400
#define AUTO_LAN_MISSES      2 // Auto: looks without an answer before the Internet is tried
#define AUTO_LAN_SEEN        2 // Auto: LAN answers in a row before an idle Internet connection is dropped

// Same core/priority as the HID and library threads it replaces in this mode; idle between
// datagrams. Buffers are static, so a small stack is enough.
#define TRANSPORT_THREAD_STACK_SIZE 0x8000
#define TRANSPORT_THREAD_PRIORITY   0x2C
#define TRANSPORT_THREAD_CORE       0

static int s_sock = -1;
static Thread s_thread;

// Guards everything below that both the transport thread and the HID thread touch: the PC address,
// the session keys and the send counter.
static Mutex s_mutex;
static struct sockaddr_in s_pc;
static bool s_pcValid = false;
static bool s_connected = false;
static SolarNxSessionConfig s_config; // from the Welcome
static CryptoSessionKeys s_keys;
static uint64_t s_sendCounter = 0;
static CryptoReplayWindow s_replay;
static uint8_t s_switchNonce[CRYPTO_NONCE_SIZE];

// The rendezvous server, if one is set (also under s_mutex): its address, whether the PC behind the
// looked-up id is known, and whether we talk through the server's relay instead of directly.
static bool s_useServer = false;
static struct sockaddr_in s_server;
static bool s_serverValid = false;
static bool s_peerKnown = false;
static bool s_relayAllowed = false;
static bool s_relay = false;
static bool s_haveKeys = false;      // a Welcome arrived at some point - s_keys can seal a Bye
static bool s_relayDropped = false;  // disconnect() cleared the route ...
static bool s_droppedViaRelay = false; // ... and this is what it was
static uint64_t s_peerAt = 0;
static uint64_t s_lastLookup = 0;
static int s_unansweredLookups = 0;
static char s_rvPcId[SETTINGS_HOST_ID_SIZE + 1] = "";
static uint8_t s_rvKey[RV_KEY];
static uint8_t s_relayBuffer[2048 + 8 + SETTINGS_HOST_ID_SIZE + RV_KEY];

// The PC found on the local network - transport thread only. While s_lan, s_pc is that endpoint and
// the server is ignored; s_relookup asks the loop to go back to the server / typed address.
static bool s_lan = false;
static bool s_relookup = false;
static uint64_t s_lastDiscovery = 0;

// Auto mode - transport thread only (s_auto is set before it starts). Only ROUTE_INTERNET says Hello.
typedef enum { ROUTE_SEARCHING, ROUTE_LAN, ROUTE_INTERNET } Route;
static bool s_auto = false;
static Route s_route = ROUTE_SEARCHING;
static int s_lanMisses = 0;
static int s_lanSeen = 0;              // connected but idle: LAN answers in a row
static bool s_inSession = false;       // under s_mutex: the HID thread holds this transport for a game
static atomic_bool s_dropped = false;  // Bye/End done elsewhere: the thread has to start over

static _Atomic int s_status = TransportStatus_NoAddress;
static atomic_bool s_ended = false;
static _Atomic uint64_t s_lastValidFromPc = 0;

// Pairing - transport thread only, except the request flags and the code.
typedef enum { PAIR_IDLE, PAIR_START, PAIR_NONCE, PAIR_CODE } PairState;
static PairState s_pairState = PAIR_IDLE;
static atomic_bool s_pairRequested = false;
static atomic_bool s_pairCancelRequested = false;
static _Atomic uint32_t s_pairCode = 0;
static uint8_t s_pairPrivate[32], s_pairPublic[32], s_pcPublic[32], s_pcCommit[32];
static uint8_t s_pairSwitchNonce[CRYPTO_NONCE_SIZE], s_pairKey[32];
static uint64_t s_pairDeadline = 0;

static uint8_t s_rxBuffer[2048];
static atomic_uint s_audioForwarded, s_forwardFailed; // loopback hand-over, see audio.c's heartbeat
static uint8_t s_plain[2048];

static void writeHeader(uint8_t *packet, uint8_t type)
{
    uint32_t magic = WIRE_MAGIC;
    memcpy(packet, &magic, 4);
    packet[4] = type;
    packet[5] = WIRE_VERSION;
    packet[6] = 0;
    packet[7] = 0;
}

static void writeRvHeader(uint8_t *packet, uint8_t type)
{
    uint32_t magic = RV_MAGIC;
    memcpy(packet, &magic, 4);
    packet[4] = type;
    packet[5] = RV_VERSION;
    packet[6] = 0;
    packet[7] = 0;
}

// Caller holds s_mutex. Directly to the PC, or wrapped in RelayUp to the server.
static void sendToPcLocked(const uint8_t *packet, size_t length)
{
    if (s_relay && s_serverValid)
    {
        if (length > 2048)
            return;
        writeRvHeader(s_relayBuffer, RV_RELAY_UP);
        memcpy(s_relayBuffer + 8, s_rvPcId, SETTINGS_HOST_ID_SIZE);
        memcpy(s_relayBuffer + 8 + SETTINGS_HOST_ID_SIZE, s_rvKey, RV_KEY);
        memcpy(s_relayBuffer + 8 + SETTINGS_HOST_ID_SIZE + RV_KEY, packet, length);
        sendto(s_sock, s_relayBuffer, 8 + SETTINGS_HOST_ID_SIZE + RV_KEY + length, 0, (struct sockaddr *)&s_server, sizeof(s_server));
    }
    else if (s_pcValid)
    {
        sendto(s_sock, packet, length, 0, (struct sockaddr *)&s_pc, sizeof(s_pc));
    }
}

static bool sendPlain(uint8_t type, const void *payload, size_t length)
{
    uint8_t packet[WIRE_HEADER + 128];
    if (length > sizeof(packet) - WIRE_HEADER)
        return false;
    writeHeader(packet, type);
    memcpy(packet + WIRE_HEADER, payload, length);
    mutexLock(&s_mutex);
    sendToPcLocked(packet, WIRE_HEADER + length);
    mutexUnlock(&s_mutex);
    return true;
}

// Sealed with this session's Switch->PC keys; false if there is no session.
static bool sendSealed(uint8_t type, const void *payload, size_t length)
{
    uint8_t header[WIRE_HEADER];
    uint8_t packet[WIRE_HEADER + 1 + CONTROL_MAX_PAYLOAD + CRYPTO_OVERHEAD];
    if (length > 1 + CONTROL_MAX_PAYLOAD)
        return false;
    writeHeader(header, type);
    mutexLock(&s_mutex);
    bool ok = s_connected;
    if (ok)
    {
        size_t size = cryptoSeal(packet, s_keys.encSwitchToPc, s_keys.macSwitchToPc, ++s_sendCounter,
            header, sizeof(header), payload, length);
        sendToPcLocked(packet, size);
    }
    mutexUnlock(&s_mutex);
    return ok;
}

// Auto: Bye and "disconnected" in one step, so no path choice sees a session that is on its way out.
// Returns -1 (nothing done) if onlyIfIdle and a game holds the transport, else whether it was connected.
static int byeAndDrop(bool onlyIfIdle)
{
    uint8_t header[WIRE_HEADER];
    uint8_t packet[WIRE_HEADER + CRYPTO_OVERHEAD];
    writeHeader(header, TYPE_BYE);
    mutexLock(&s_mutex);
    if (onlyIfIdle && s_inSession)
    {
        mutexUnlock(&s_mutex);
        return -1;
    }
    bool was = s_connected;
    for (int i = 0; was && i < 3; i++) // a lost Bye would leave the PC waiting for its input timeout
    {
        size_t size = cryptoSeal(packet, s_keys.encSwitchToPc, s_keys.macSwitchToPc, ++s_sendCounter,
            header, sizeof(header), "", 0);
        sendToPcLocked(packet, size);
    }
    s_connected = false;
    s_inSession = false;
    mutexUnlock(&s_mutex);
    atomic_store(&s_dropped, true);
    return was;
}

// "host" or "host:port" -> *out. getaddrinfo goes through the console's DNS, so a domain works too.
static bool resolveAddress(const char *address, int defaultPort, struct sockaddr_in *out)
{
    char host[SETTINGS_ADDRESS_MAX];
    snprintf(host, sizeof(host), "%s", address);
    int port = defaultPort;
    char *colon = strrchr(host, ':');
    if (colon != NULL)
    {
        *colon = '\0';
        port = atoi(colon + 1);
        if (port <= 0 || port > 65535)
            port = defaultPort;
    }

    struct addrinfo hints;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_DGRAM;
    struct addrinfo *result = NULL;
    bool ok = host[0] != '\0' && getaddrinfo(host, NULL, &hints, &result) == 0 && result != NULL;
    memset(out, 0, sizeof(*out));
    if (ok)
    {
        *out = *(struct sockaddr_in *)result->ai_addr;
        out->sin_port = htons((uint16_t)port);
    }
    if (result != NULL)
        freeaddrinfo(result);
    return ok;
}

static void resolvePc(const char *address)
{
    int port = SOLARNX_INTERNET_PORT;
    struct sockaddr_in resolved;
    bool ok = resolveAddress(address, port, &resolved);
    port = ntohs(resolved.sin_port);
    const char *host = address;

    mutexLock(&s_mutex);
    s_pcValid = ok;
    s_pc = resolved;
    s_connected = false;
    mutexUnlock(&s_mutex);

    if (ok)
        logWrite("transport", "PC address %s -> %s:%d", address, inet_ntoa(resolved.sin_addr), port);
    else
        logWrite("transport", "cannot resolve PC address '%s'", address);
    atomic_store(&s_status, ok ? TransportStatus_Waiting : (host[0] == '\0' ? TransportStatus_Searching : TransportStatus_BadAddress));
}

static void disconnect(TransportStatus status)
{
    mutexLock(&s_mutex);
    bool was = s_connected;
    s_connected = false;
    if (s_useServer)
    {
        if (was)
        {
            s_relayDropped = true;
            s_droppedViaRelay = s_relay;
        }
        s_peerKnown = false; // ask the server again - the PC's public address may have changed
        s_relay = false;
    }
    mutexUnlock(&s_mutex);
    cryptoRandom(s_switchNonce, sizeof(s_switchNonce)); // the next Hello starts a new session
    if (was)
        logWrite("transport", "lost the PC - starting over");
    atomic_store(&s_status, status);
}

// Transport thread: finishes what byeAndDrop() started - new nonce, and a fresh look at the LAN
// before the next Hello.
static void finishDrop(void)
{
    if (!atomic_exchange(&s_dropped, false))
        return;
    int status = atomic_load(&s_status);
    disconnect(status == TransportStatus_Connected ? TransportStatus_Waiting : (TransportStatus)status);
    s_lastDiscovery = 0;
}

// --- Pairing ---

static void pairingFail(TransportStatus status, const char *why)
{
    logWrite("transport", "pairing: %s", why);
    s_pairState = PAIR_IDLE;
    atomic_store(&s_status, status);
}

static void sendPairStart(void)
{
    uint8_t payload[WIRE_DEVICE_ID + 32 + WIRE_NAME];
    memset(payload, 0, sizeof(payload));
    settingsGetDeviceId(payload);
    memcpy(payload + WIRE_DEVICE_ID, s_pairPublic, 32);

    // The console's own nickname, so the PC can show which Switch asks.
    SetSysDeviceNickName nickname;
    memset(&nickname, 0, sizeof(nickname));
    if (R_SUCCEEDED(setsysInitialize()))
    {
        setsysGetDeviceNickname(&nickname);
        setsysExit();
    }
    const char *name = nickname.nickname[0] != '\0' ? nickname.nickname : "Nintendo Switch";
    memcpy(payload + WIRE_DEVICE_ID + 32, name, strnlen(name, WIRE_NAME));
    sendPlain(TYPE_PAIR_START, payload, sizeof(payload));
}

static void sendPairNonce(void)
{
    uint8_t payload[WIRE_DEVICE_ID + CRYPTO_NONCE_SIZE];
    settingsGetDeviceId(payload);
    memcpy(payload + WIRE_DEVICE_ID, s_pairSwitchNonce, CRYPTO_NONCE_SIZE);
    sendPlain(TYPE_PAIR_NONCE_S, payload, sizeof(payload));
}

static void handlePairKey(const uint8_t *payload, size_t length)
{
    if (s_pairState != PAIR_START || length < 64)
        return;
    memcpy(s_pcPublic, payload, 32);
    memcpy(s_pcCommit, payload + 32, 32);
    cryptoRandom(s_pairSwitchNonce, sizeof(s_pairSwitchNonce)); // only now - after the PC committed
    s_pairState = PAIR_NONCE;
    atomic_store(&s_status, TransportStatus_Pairing);
    sendPairNonce();
}

static void handlePairNonceP(const uint8_t *payload, size_t length)
{
    if (s_pairState != PAIR_NONCE || length < CRYPTO_NONCE_SIZE)
        return;
    uint8_t commit[32];
    cryptoPairCommit(commit, s_pcPublic, s_pairPublic, payload);
    if (memcmp(commit, s_pcCommit, 32) != 0)
    {
        pairingFail(TransportStatus_PairingFailed, "the PC's nonce doesn't match its commitment");
        return;
    }
    uint8_t shared[32];
    cryptoScalarMult(shared, s_pairPrivate, s_pcPublic);
    cryptoPairKey(s_pairKey, shared, s_pairSwitchNonce, payload);
    atomic_store(&s_pairCode, cryptoPairCode(s_pairPublic, s_pcPublic, s_pairSwitchNonce, payload));
    s_pairState = PAIR_CODE;
    atomic_store(&s_status, TransportStatus_PairingCode);
    logWrite("transport", "pairing: code %06u - waiting for the PC to confirm", (unsigned)atomic_load(&s_pairCode));
}

static void handlePairResult(const uint8_t *payload, size_t length)
{
    if (s_pairState != PAIR_CODE || length < 1)
        return;
    if (payload[0] != 1)
    {
        pairingFail(TransportStatus_PairingRefused, "refused on the PC");
        return;
    }
    if (length < 1 + WIRE_HOST_ID + 32)
        return;
    uint8_t deviceId[WIRE_DEVICE_ID], proof[32];
    settingsGetDeviceId(deviceId);
    cryptoPairProof(proof, s_pairKey, deviceId, payload + 1);
    if (memcmp(proof, payload + 1 + WIRE_HOST_ID, 32) != 0)
    {
        pairingFail(TransportStatus_PairingFailed, "the PC's confirmation doesn't check out");
        return;
    }
    char hostId[WIRE_HOST_ID + 1];
    memcpy(hostId, payload + 1, WIRE_HOST_ID);
    hostId[WIRE_HOST_ID] = '\0';
    settingsSetPairing(s_pairKey, hostId);
    s_pairState = PAIR_IDLE;
    if (s_auto)
        s_lastDiscovery = svcGetSystemTick(); // let "paired" show before the next look replaces it
    disconnect(TransportStatus_Paired);
    logWrite("transport", "paired with PC %s", hostId);
}

// --- Session ---

static void sendHello(void)
{
    // Protocol 1.1 appends this side's version; a 0.2.4 PC reads the first 32 bytes and ignores it.
    uint8_t payload[WIRE_DEVICE_ID + CRYPTO_NONCE_SIZE + CONTROL_VERSION_WIRE_SIZE];
    settingsGetDeviceId(payload);
    memcpy(payload + WIRE_DEVICE_ID, s_switchNonce, CRYPTO_NONCE_SIZE);
    controlWriteOwnVersion(payload + WIRE_DEVICE_ID + CRYPTO_NONCE_SIZE);
    sendPlain(TYPE_HELLO, payload, sizeof(payload));
}

static void handleWelcome(const uint8_t *packet, size_t length)
{
    const size_t aadSize = WIRE_HEADER + CRYPTO_NONCE_SIZE + WIRE_HOST_ID;
    uint8_t pairKey[32];
    char hostId[WIRE_HOST_ID + 1];
    if (length < aadSize + CRYPTO_OVERHEAD || !settingsGetPairing(pairKey, hostId))
        return;

    finishDrop(); // a Welcome for the session just ended must not bring it back
    mutexLock(&s_mutex);
    bool already = s_connected;
    mutexUnlock(&s_mutex);
    if (already)
        return; // a Welcome for a Hello we repeated - this session is up

    CryptoSessionKeys keys;
    cryptoSessionKeys(&keys, pairKey, s_switchNonce, packet + WIRE_HEADER);
    uint64_t counter;
    long size = cryptoOpen(s_plain, keys.encPcToSwitch, keys.macPcToSwitch, packet, length, aadSize, &counter);
    if (size < (long)sizeof(SolarNxSessionConfig))
        return; // not from our PC (or for an older Hello) - keep saying hello

    // The session config, then (1.1) the PC's version; a 0.2.4 PC's Welcome ends after the config.
    PcVersion pc = {.known = true, .legacy = true, .major = 1, .minor = 0};
    strcpy(pc.appVersion, "?");
    if (size >= (long)(sizeof(SolarNxSessionConfig) + CONTROL_VERSION_WIRE_SIZE))
        controlReadVersion(s_plain + sizeof(SolarNxSessionConfig), &pc);
    controlSetPcVersion(&pc);
    if (controlPcIncompatible())
    {
        // Another major protocol: streaming would show nothing. Stay unconnected - the menu says
        // which side to update.
        atomic_store(&s_status, TransportStatus_WrongVersion);
        return;
    }

    SolarNxSessionConfig config;
    memcpy(&config, s_plain, sizeof(config));
    // Auto: network.c publishes it when it picks this path - until then the config may be a Wi-Fi session's.
    if (!s_auto || networkInternetSessionActive())
        networkSetSessionConfig(&config);

    mutexLock(&s_mutex);
    s_keys = keys;
    s_haveKeys = true;
    s_relayDropped = false;
    s_config = config;
    s_sendCounter = 0;
    memset(&s_replay, 0, sizeof(s_replay));
    cryptoReplayAccept(&s_replay, counter);
    s_connected = true;
    mutexUnlock(&s_mutex);
    atomic_store(&s_lastValidFromPc, svcGetSystemTick());
    atomic_store(&s_status, TransportStatus_Connected);
    logWrite("transport", "connected to the PC (encrypted session)");
}

static bool printable(const uint8_t *text, size_t length)
{
    for (size_t i = 0; i < length; i++)
        if (text[i] < 0x20)
            return false; // the settings file is line-based
    return true;
}

// u8 serverLen, server, u8 keyLen, key, hostId[8].
static void handleProfile(const uint8_t *payload, size_t length)
{
    if (length < 1)
        return;
    size_t serverLength = payload[0];
    // No server on the PC: ignore the whole profile, never wipe what was typed here. At most 127 bytes -
    // the settings keep the terminating NUL within SETTINGS_ADDRESS_MAX. An empty key is valid (open server).
    if (serverLength == 0 || serverLength >= SETTINGS_ADDRESS_MAX || length < 1 + serverLength + 1)
        return;
    const uint8_t *serverBytes = payload + 1;
    size_t keyLength = payload[1 + serverLength];
    if (keyLength > RV_KEY || length < 1 + serverLength + 1 + keyLength + WIRE_HOST_ID)
        return;
    const uint8_t *keyBytes = serverBytes + serverLength + 1;
    const uint8_t *idBytes = keyBytes + keyLength;
    if (!printable(serverBytes, serverLength) || !printable(keyBytes, keyLength) || !printable(idBytes, WIRE_HOST_ID))
        return;

    char server[SETTINGS_ADDRESS_MAX], key[RV_KEY + 1], hostId[WIRE_HOST_ID + 1];
    memcpy(server, serverBytes, serverLength);
    server[serverLength] = '\0';
    memcpy(key, keyBytes, keyLength);
    key[keyLength] = '\0';
    memcpy(hostId, idBytes, WIRE_HOST_ID);
    hostId[WIRE_HOST_ID] = '\0';

    char oldServer[SETTINGS_ADDRESS_MAX], oldKey[RV_KEY + 1], oldId[WIRE_HOST_ID + 1];
    settingsGetServer(oldServer, sizeof(oldServer));
    settingsGetServerKey(oldKey, sizeof(oldKey));
    settingsGetPcId(oldId);
    bool serverChanged = strcmp(server, oldServer) != 0;
    bool keyChanged = strcmp(key, oldKey) != 0;
    bool idChanged = strcasecmp(hostId, oldId) != 0; // settingsSetPcId upper-cases
    if (!serverChanged && !keyChanged && !idChanged)
        return;
    if (serverChanged)
        settingsSetServer(server);
    if (keyChanged)
        settingsSetServerKey(key);
    if (idChanged)
        settingsSetPcId(hostId);
    logWrite("transport", "received internet profile from the PC (server %s)", server);
}

static void handleSealed(uint8_t type, const uint8_t *packet, size_t length)
{
    mutexLock(&s_mutex);
    bool connected = s_connected;
    CryptoSessionKeys keys = s_keys;
    mutexUnlock(&s_mutex);
    if (!connected)
        return;

    uint64_t counter;
    long size = cryptoOpen(s_plain, keys.encPcToSwitch, keys.macPcToSwitch, packet, length, WIRE_HEADER, &counter);
    if (size < 0)
        return; // forged or damaged
    mutexLock(&s_mutex);
    bool fresh = cryptoReplayAccept(&s_replay, counter);
    mutexUnlock(&s_mutex);
    if (!fresh)
        return;
    atomic_store(&s_lastValidFromPc, svcGetSystemTick());

    const uint8_t *payload = s_plain;
    switch (type)
    {
    case TYPE_END:
        atomic_store(&s_ended, true);
        // Auto, no game holding the transport: disconnected at once (else the HID thread's close does it).
        if (s_auto)
            byeAndDrop(true);
        break;
    case TYPE_VIDEO:
    case TYPE_AUDIO:
    {
        struct sockaddr_in local;
        memset(&local, 0, sizeof(local));
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        local.sin_port = htons(type == TYPE_VIDEO ? SOLARNX_VIDEO_PORT : SOLARNX_AUDIO_PORT);
        if (sendto(s_sock, payload, (size_t)size, 0, (struct sockaddr *)&local, sizeof(local)) < 0)
            atomic_fetch_add(&s_forwardFailed, 1);
        else if (type == TYPE_AUDIO)
            atomic_fetch_add(&s_audioForwarded, 1);
        break;
    }
    case TYPE_LIB_OFFER:
        if (size >= 20)
        {
            uint32_t offerId, hostRevision;
            uint64_t hash;
            memcpy(&offerId, payload, 4);
            memcpy(&hash, payload + 4, 8);
            memcpy(&hostRevision, payload + 16, 4);
            settingsSyncButtonLayout(payload[12] != 0, hostRevision);
            bool swapAbxy;
            uint32_t revision;
            settingsGetButtonLayout(&swapAbxy, &revision);

            uint8_t reply[12] = {0};
            memcpy(reply, &offerId, 4);
            reply[4] = libraryUdpOffer(hash) ? 1 : 0;
            reply[5] = swapAbxy ? 1 : 0;
            memcpy(reply + 8, &revision, 4);
            sendSealed(TYPE_LIB_REPLY, reply, sizeof(reply));
        }
        break;
    case TYPE_PROFILE:
        handleProfile(payload, (size_t)size);
        break;
    case TYPE_CONTROL:
        if (size >= 1)
            controlHandleHostMessage(payload[0], payload + 1, (size_t)size - 1);
        break;
    case TYPE_LIB_CHUNK:
        if (size >= 16)
        {
            uint64_t hash;
            uint32_t total, offset;
            memcpy(&hash, payload, 8);
            memcpy(&total, payload + 8, 4);
            memcpy(&offset, payload + 12, 4);
            uint32_t received = libraryUdpChunk(hash, total, offset, payload + 16, (uint32_t)(size - 16));

            uint8_t ack[12];
            memcpy(ack, &hash, 8);
            memcpy(ack + 8, &received, 4);
            sendSealed(TYPE_LIB_ACK, ack, sizeof(ack));
        }
        break;
    default: // KeepaliveAck - its arrival is all that matters
        break;
    }
}

static void handleDatagram(const uint8_t *data, size_t length)
{
    uint32_t magic;
    if (length < WIRE_HEADER)
        return;
    memcpy(&magic, data, 4);
    if (magic != WIRE_MAGIC)
        return;
    uint8_t type = data[4];
    const uint8_t *payload = data + WIRE_HEADER;
    size_t payloadLength = length - WIRE_HEADER;

    // Pairing replies and Reject come in clear but show the direct path works - otherwise serverStep
    // would switch to the relay in the middle of pairing.
    if (type == TYPE_REJECT || (type >= TYPE_PAIR_KEY && type <= TYPE_PAIR_RESULT))
        atomic_store(&s_lastValidFromPc, svcGetSystemTick());

    switch (type)
    {
    case TYPE_REJECT:
        if (payloadLength >= 1)
        {
            // 1.1: a WrongVersion carries the PC's version - the menu can then say which side to update.
            if (payload[0] == REJECT_WRONG_VERSION && payloadLength >= 1 + CONTROL_VERSION_WIRE_SIZE)
            {
                PcVersion pc;
                controlReadVersion(payload + 1, &pc);
                controlSetPcVersion(&pc);
            }
            int status = payload[0] == REJECT_NOT_PAIRED ? TransportStatus_NotPaired
                : payload[0] == REJECT_BUSY ? TransportStatus_Busy
                : payload[0] == REJECT_PAIRING_CLOSED ? TransportStatus_PairingClosed
                : TransportStatus_WrongVersion;
            if (atomic_load(&s_status) != status)
                logWrite("transport", "the PC refused: %s", transportStatusText(status));
            atomic_store(&s_status, status);
        }
        break;
    case TYPE_PAIR_KEY:
        handlePairKey(payload, payloadLength);
        break;
    case TYPE_PAIR_NONCE_P:
        handlePairNonceP(payload, payloadLength);
        break;
    case TYPE_PAIR_RESULT:
        handlePairResult(payload, payloadLength);
        break;
    case TYPE_WELCOME:
        handleWelcome(data, length);
        break;
    default:
        handleSealed(type, data, length);
        break;
    }
}

// --- Rendezvous server ---

static void resolveServer(const char *address)
{
    struct sockaddr_in resolved;
    bool ok = address[0] != '\0' && resolveAddress(address, SOLARNX_RENDEZVOUS_PORT, &resolved);
    mutexLock(&s_mutex);
    s_useServer = address[0] != '\0';
    s_serverValid = ok;
    if (ok)
        s_server = resolved;
    s_peerKnown = false;
    s_relay = false;
    s_pcValid = false;
    s_connected = false;
    mutexUnlock(&s_mutex);
    s_unansweredLookups = 0;
    if (address[0] != '\0')
    {
        if (ok)
            logWrite("transport", "rendezvous server %s -> %s:%d", address, inet_ntoa(resolved.sin_addr), ntohs(resolved.sin_port));
        else
            logWrite("transport", "cannot resolve the rendezvous server '%s'", address);
        atomic_store(&s_status, ok ? TransportStatus_Waiting : TransportStatus_ServerNotFound);
    }
}

static void sendLookup(void)
{
    char key[RV_KEY + 1];
    settingsGetPcId(s_rvPcId);
    settingsGetServerKey(key, sizeof(key));
    memset(s_rvKey, 0, sizeof(s_rvKey));
    memcpy(s_rvKey, key, strnlen(key, RV_KEY));

    uint8_t packet[8 + SETTINGS_HOST_ID_SIZE + RV_KEY];
    writeRvHeader(packet, RV_LOOKUP);
    memset(packet + 8, 0, SETTINGS_HOST_ID_SIZE);
    memcpy(packet + 8, s_rvPcId, strnlen(s_rvPcId, SETTINGS_HOST_ID_SIZE));
    memcpy(packet + 8 + SETTINGS_HOST_ID_SIZE, s_rvKey, RV_KEY);
    mutexLock(&s_mutex);
    if (s_serverValid)
        sendto(s_sock, packet, sizeof(packet), 0, (struct sockaddr *)&s_server, sizeof(s_server));
    mutexUnlock(&s_mutex);
    if (++s_unansweredLookups > 3)
        atomic_store(&s_status, TransportStatus_ServerNoAnswer);
}

// Peer: u8 status, the PC's IPv4[4], u16 port (LE), u8 relay allowed.
static void handlePeer(const uint8_t *payload, size_t length)
{
    if (length < 8)
        return;
    s_unansweredLookups = 0;
    if (payload[0] != 0)
    {
        atomic_store(&s_status, payload[0] == 2 ? TransportStatus_ServerBadKey : TransportStatus_ServerNoPc);
        return;
    }
    uint16_t port;
    memcpy(&port, payload + 5, 2);
    mutexLock(&s_mutex);
    bool changed = !s_peerKnown || memcmp(&s_pc.sin_addr, payload + 1, 4) != 0 || s_pc.sin_port != htons(port);
    memset(&s_pc, 0, sizeof(s_pc));
    s_pc.sin_family = AF_INET;
    memcpy(&s_pc.sin_addr, payload + 1, 4);
    s_pc.sin_port = htons(port);
    s_pcValid = true;
    s_relayAllowed = payload[7] != 0;
    s_peerKnown = true;
    s_peerAt = svcGetSystemTick();
    mutexUnlock(&s_mutex);
    if (changed)
        logWrite("transport", "server: PC %s is at %s:%u (relay %s)", s_rvPcId, inet_ntoa(s_pc.sin_addr), port, payload[7] ? "allowed" : "off");
    int status = atomic_load(&s_status);
    bool pairing = status >= TransportStatus_Pairing && status <= TransportStatus_PairingFailed;
    if (status != TransportStatus_Connected && !pairing)
        atomic_store(&s_status, TransportStatus_Waiting);
}

static bool fromServer(const struct sockaddr_in *from)
{
    mutexLock(&s_mutex);
    bool ok = s_serverValid && from->sin_addr.s_addr == s_server.sin_addr.s_addr && from->sin_port == s_server.sin_port;
    mutexUnlock(&s_mutex);
    return ok;
}

static void handleServerDatagram(const uint8_t *data, size_t length)
{
    uint32_t magic;
    if (length < 8)
        return;
    memcpy(&magic, data, 4);
    if (magic != RV_MAGIC || data[5] != RV_VERSION)
        return;
    if (data[4] == RV_PEER)
        handlePeer(data + 8, length - 8);
    else if (data[4] == RV_RELAY_FROM)
        handleDatagram(data + 8, length - 8);
}

// With a server: no PC id / no answer / not found yet -> false (nothing else to send this round).
// Also switches to the relay when the direct path stays silent.
static bool serverStep(uint64_t now)
{
    mutexLock(&s_mutex);
    bool useServer = s_useServer, serverValid = s_serverValid, peerKnown = s_peerKnown;
    bool connected = s_connected, relay = s_relay, relayAllowed = s_relayAllowed;
    uint64_t peerAt = s_peerAt;
    mutexUnlock(&s_mutex);
    if (!useServer)
        return true;
    if (!serverValid)
        return false;

    char pcId[SETTINGS_HOST_ID_SIZE + 1];
    settingsGetPcId(pcId);
    if (pcId[0] == '\0')
    {
        atomic_store(&s_status, TransportStatus_NoPcId);
        return false;
    }
    if (!peerKnown || (!connected && now - s_lastLookup > LOOKUP_REFRESH))
    {
        sendLookup();
        s_lastLookup = now;
        if (!peerKnown)
            return false;
    }
    bool silent = now - atomic_load(&s_lastValidFromPc) > DIRECT_GRACE;
    if (!connected && !relay && relayAllowed && silent && now - peerAt > DIRECT_GRACE)
    {
        mutexLock(&s_mutex);
        s_relay = true;
        mutexUnlock(&s_mutex);
        logWrite("transport", "no direct path to the PC - using the server's relay");
    }
    return true;
}

// Only what comes from the PC's address is ours - anything else on this port is dropped.
static bool fromPc(const struct sockaddr_in *from)
{
    mutexLock(&s_mutex);
    bool ok = s_pcValid && from->sin_addr.s_addr == s_pc.sin_addr.s_addr && from->sin_port == s_pc.sin_port;
    mutexUnlock(&s_mutex);
    return ok;
}

// For pairing (or before it): the chosen PC if it is there, else the only one with its Internet
// listener up. *several: more than one has it and none of them is the chosen one.
static bool findPcToPair(DiscoveredPc *out, bool *several)
{
    // The merged list, not this probe alone: one lost reply must not make another PC look like the only one.
    DiscoveredPc list[DISCOVERY_MAX_PCS];
    discoveryFindAll(list, DISCOVERY_MAX_PCS, DISCOVERY_TIMEOUT_MS);
    int count = discoveryGetList(list, DISCOVERY_MAX_PCS);
    char id[SETTINGS_HOST_ID_SIZE + 1], name[SETTINGS_PC_NAME_SIZE + 1];
    settingsGetLanPc(id, name);

    int usable = 0;
    for (int i = 0; i < count; i++)
    {
        if (!(list[i].flags & DISCOVERY_FLAG_INTERNET_LISTENER))
            continue;
        if (strcasecmp(list[i].hostId, id) == 0)
        {
            *out = list[i];
            return true;
        }
        if (usable++ == 0)
            *out = list[i];
    }
    *several = usable > 1;
    return usable == 1;
}

static void useLanEndpoint(const DiscoveredPc *pc)
{
    mutexLock(&s_mutex);
    bool changed = !s_lan || s_pc.sin_addr.s_addr != pc->addr.sin_addr.s_addr || s_pc.sin_port != pc->addr.sin_port;
    s_pc = pc->addr;
    s_pcValid = true;
    s_useServer = false;
    s_relay = false;
    mutexUnlock(&s_mutex);
    s_lan = true;
    if (changed)
        logWrite("transport", "found PC %s on the LAN at %s:%u", pc->name, inet_ntoa(pc->addr.sin_addr), ntohs(pc->addr.sin_port));
}

static bool dropLanEndpoint(void)
{
    if (!s_lan)
        return false;
    mutexLock(&s_mutex);
    s_pcValid = false;
    mutexUnlock(&s_mutex);
    s_lan = false;
    s_relookup = true;
    return true;
}

// A pairing refusal or failure stays on screen until the user does something else.
static void setIdleStatus(TransportStatus status)
{
    int current = atomic_load(&s_status);
    if (current != TransportStatus_PairingRefused && current != TransportStatus_PairingFailed)
        atomic_store(&s_status, status);
}

// Auto: leave the PC to the Wi-Fi path - end whatever Internet session there is and say nothing.
static void yieldToLan(TransportStatus status)
{
    int connected = byeAndDrop(true);
    if (connected < 0)
        return; // a game took the transport meanwhile
    atomic_store(&s_dropped, false); // finished right here
    if (connected || s_route != ROUTE_LAN)
    {
        disconnect(atomic_load(&s_status)); // also a new nonce: a late Welcome must not reconnect
        logWrite("transport", "the PC is on the local network - leaving it to Wi-Fi");
    }
    s_route = ROUTE_LAN;
    s_lanMisses = 0;
    dropLanEndpoint();
    setIdleStatus(status);
}

// The chosen PC, else the paired one; empty with neither.
static void wantedPcId(char id[SETTINGS_HOST_ID_SIZE + 1])
{
    char name[SETTINGS_PC_NAME_SIZE + 1];
    settingsGetLanPc(id, name);
    uint8_t key[32];
    char hostId[WIRE_HOST_ID + 1];
    if (id[0] == '\0' && settingsGetPairing(key, hostId))
        snprintf(id, SETTINGS_HOST_ID_SIZE + 1, "%s", hostId);
}

// Auto mode, outside pairing: which way to the PC. True = the Internet way (server, Hello).
static bool autoStep(uint64_t now)
{
    // Wi-Fi wins over an Internet session that isn't carrying the game.
    if (networkHidConnected())
    {
        yieldToLan(TransportStatus_Lan);
        return false;
    }
    mutexLock(&s_mutex);
    bool connected = s_connected;
    bool inSession = s_inSession;
    mutexUnlock(&s_mutex);
    char id[SETTINGS_HOST_ID_SIZE + 1];
    DiscoveredPc pc;
    if (connected)
    {
        if (inSession)
        {
            s_lanSeen = 0;
            return true; // a game is never given up because the PC shows up on the LAN
        }
        if (s_lastDiscovery != 0 && now - s_lastDiscovery < DISCOVERY_INTERVAL)
            return true;
        s_lastDiscovery = now;
        wantedPcId(id);
        bool onLan = id[0] != '\0' && discoveryFind(id, DISCOVERY_TIMEOUT_MS, &pc) && pc.mode != DISCOVERY_MODE_INTERNET;
        s_lanSeen = onLan ? s_lanSeen + 1 : 0;
        if (s_lanSeen < AUTO_LAN_SEEN)
            return true;
        s_lanSeen = 0;
        yieldToLan(TransportStatus_Lan);
        return false;
    }
    s_lanSeen = 0;
    if (s_lastDiscovery != 0 && now - s_lastDiscovery < DISCOVERY_INTERVAL)
        return s_route == ROUTE_INTERNET;
    s_lastDiscovery = now;

    // The wanted PC; with none, the only one there is.
    wantedPcId(id);
    bool found = false;
    if (id[0] != '\0')
    {
        found = discoveryFind(id, DISCOVERY_TIMEOUT_MS, &pc);
    }
    else
    {
        DiscoveredPc list[DISCOVERY_MAX_PCS];
        discoveryFindAll(list, DISCOVERY_MAX_PCS, DISCOVERY_TIMEOUT_MS);
        int count = discoveryGetList(list, DISCOVERY_MAX_PCS);
        if (count > 1)
        {
            yieldToLan(TransportStatus_ChoosePc);
            return false;
        }
        found = count == 1;
        if (found)
            pc = list[0];
    }

    if (found && pc.mode != DISCOVERY_MODE_INTERNET)
    {
        yieldToLan(TransportStatus_Lan);
        return false;
    }
    if (found && (pc.flags & DISCOVERY_FLAG_INTERNET_LISTENER))
    {
        s_route = ROUTE_INTERNET;
        s_lanMisses = 0;
        useLanEndpoint(&pc);
        int status = atomic_load(&s_status);
        if (status == TransportStatus_Searching || status == TransportStatus_ChoosePc || status == TransportStatus_Lan)
            atomic_store(&s_status, TransportStatus_Waiting);
        return true;
    }

    if (s_lanMisses < AUTO_LAN_MISSES)
        s_lanMisses++;
    if (s_lanMisses < AUTO_LAN_MISSES)
    {
        if (s_route == ROUTE_SEARCHING)
            setIdleStatus(TransportStatus_Searching);
        return s_route == ROUTE_INTERNET;
    }

    char server[SETTINGS_ADDRESS_MAX], address[SETTINGS_ADDRESS_MAX];
    settingsGetServer(server, sizeof(server));
    settingsGetPcAddress(address, sizeof(address));
    bool nowhere = server[0] == '\0' && address[0] == '\0';
    bool dropped = dropLanEndpoint();
    if (s_route != ROUTE_INTERNET)
    {
        s_route = ROUTE_INTERNET;
        s_relookup = true; // possibly another network now - resolve again
        setIdleStatus(nowhere ? TransportStatus_Searching : TransportStatus_Waiting);
        logWrite("transport", "the PC is not on the local network - trying the Internet");
        return false; // the loop resolves first
    }
    if (nowhere)
        setIdleStatus(TransportStatus_Searching);
    return !dropped;
}

// Not connected: look for the PC on the local network first, every DISCOVERY_INTERVAL. Found with
// its Internet listener up, it becomes the endpoint. False if the LAN endpoint was just dropped and
// the loop has to resolve the server / typed address again before anything is sent.
static bool lanStep(uint64_t now)
{
    if (s_auto)
    {
        if (s_pairState == PAIR_IDLE)
            return autoStep(now);
        // Pairing goes over this transport wherever the PC is, with the rules below.
        s_route = ROUTE_SEARCHING;
        s_lanMisses = 0;
    }
    mutexLock(&s_mutex);
    bool connected = s_connected;
    mutexUnlock(&s_mutex);
    // Not in the middle of a pairing exchange: it has to stay with the PC it started with.
    if (connected || s_pairState == PAIR_NONCE || s_pairState == PAIR_CODE)
        return true;
    if (s_lastDiscovery != 0 && now - s_lastDiscovery < DISCOVERY_INTERVAL)
        return true;
    bool firstLook = s_lastDiscovery == 0; // of this connect attempt: before the server is asked
    s_lastDiscovery = now;

    uint8_t key[32];
    char hostId[WIRE_HOST_ID + 1];
    bool paired = settingsGetPairing(key, hostId);
    // Paired: only that PC. While pairing, any - a Switch paired with one PC can then pair with another.
    DiscoveredPc pc;
    bool several = false;
    bool found;
    if (paired && s_pairState == PAIR_IDLE)
    {
        // One lost broadcast must not send a Switch at home to the server: ask twice where it matters.
        found = discoveryFind(hostId, DISCOVERY_TIMEOUT_MS, &pc);
        if (!found && (firstLook || s_lan))
            found = discoveryFind(hostId, DISCOVERY_TIMEOUT_MS, &pc);
        found = found && (pc.flags & DISCOVERY_FLAG_INTERNET_LISTENER);
        if (!found && firstLook)
            logWrite("transport", "no answer from the paired PC on the LAN");
    }
    else
    {
        found = findPcToPair(&pc, &several);
    }
    int status = atomic_load(&s_status);

    if (found)
    {
        useLanEndpoint(&pc);
        if (status == TransportStatus_NoAddress || status == TransportStatus_BadAddress || status >= TransportStatus_ServerNotFound)
            atomic_store(&s_status, s_pairState != PAIR_IDLE ? TransportStatus_Pairing : TransportStatus_Waiting);
        return true;
    }

    if (dropLanEndpoint())
    {
        logWrite("transport", "the PC no longer answers on the LAN");
        return false;
    }

    char server[SETTINGS_ADDRESS_MAX], address[SETTINGS_ADDRESS_MAX];
    settingsGetServer(server, sizeof(server));
    settingsGetPcAddress(address, sizeof(address));
    if (server[0] == '\0' && address[0] == '\0' && status != TransportStatus_Paired &&
        status != TransportStatus_PairingRefused && status != TransportStatus_PairingFailed)
        atomic_store(&s_status, several ? TransportStatus_ChoosePc : TransportStatus_Searching);
    return true;
}

// Once a second: pairing retries, or Hello until connected, then Keepalive.
static void periodic(uint64_t now)
{
    if (atomic_exchange(&s_pairCancelRequested, false) && s_pairState != PAIR_IDLE)
    {
        s_pairState = PAIR_IDLE;
        disconnect(TransportStatus_Waiting);
    }
    if (atomic_exchange(&s_pairRequested, false))
    {
        disconnect(TransportStatus_Pairing);
        cryptoKeyPair(s_pairPrivate, s_pairPublic);
        s_pairState = PAIR_START;
        s_pairDeadline = now + PAIRING_TIMEOUT;
        s_lastDiscovery = 0; // look on the LAN right away
        logWrite("transport", "pairing started");
    }

    if (!lanStep(now))
        return;
    if (!serverStep(now))
        return;

    if (s_pairState != PAIR_IDLE)
    {
        if (now > s_pairDeadline)
            pairingFail(TransportStatus_PairingFailed, "timed out");
        else if (s_pairState == PAIR_START)
            sendPairStart();
        else
            sendPairNonce(); // PAIR_NONCE: fetch the PC's nonce; PAIR_CODE: fetch the result
        return;
    }

    uint8_t key[32];
    char hostId[WIRE_HOST_ID + 1];
    if (!settingsGetPairing(key, hostId))
    {
        int status = atomic_load(&s_status);
        if (status != TransportStatus_NoAddress && status != TransportStatus_BadAddress && status != TransportStatus_PairingRefused && status != TransportStatus_PairingFailed && status < TransportStatus_ServerNotFound)
            atomic_store(&s_status, TransportStatus_NotPaired);
        return;
    }

    mutexLock(&s_mutex);
    bool connected = s_connected;
    mutexUnlock(&s_mutex);
    if (connected && now - atomic_load(&s_lastValidFromPc) > PC_SILENT_RESET)
    {
        disconnect(TransportStatus_Waiting);
        connected = false;
        s_lastDiscovery = 0; // look on the LAN again before anything goes to the server
    }
    if (connected)
        sendSealed(TYPE_KEEPALIVE, "", 0);
    else
        sendHello();
}

static void transportThreadFunc(void *arg)
{
    (void)arg;
    char address[SETTINGS_ADDRESS_MAX] = "";
    char resolvedFor[SETTINGS_ADDRESS_MAX] = "\x01"; // never a real address: forces the first resolve
    char server[SETTINGS_ADDRESS_MAX] = "";
    char serverResolvedFor[SETTINGS_ADDRESS_MAX] = "\x01";
    uint64_t lastResolve = 0, lastServerResolve = 0, lastSend = 0;

    while (appIsRunning())
    {
        uint64_t now = svcGetSystemTick();

        finishDrop();
        if (s_relookup)
        {
            s_relookup = false;
            serverResolvedFor[0] = '\x01';
        }

        settingsGetServer(server, sizeof(server));
        mutexLock(&s_mutex);
        bool serverValid = s_serverValid;
        bool connected = s_connected;
        mutexUnlock(&s_mutex);
        // Resolving replaces the endpoint: never during a session, nor while the LAN one is in use.
        bool mayResolve = !connected && !s_lan && (!s_auto || s_route == ROUTE_INTERNET || s_pairState != PAIR_IDLE);
        if (mayResolve && (strcmp(server, serverResolvedFor) != 0 || (!serverValid && server[0] != '\0' && now - lastServerResolve > RESOLVE_RETRY)))
        {
            snprintf(serverResolvedFor, sizeof(serverResolvedFor), "%s", server);
            resolveServer(server);
            lastServerResolve = now;
            resolvedFor[0] = '\x01'; // back to the plain address if the server was removed
        }

        if (mayResolve && server[0] == '\0')
        {
            settingsGetPcAddress(address, sizeof(address));
            mutexLock(&s_mutex);
            bool pcValid = s_pcValid;
            mutexUnlock(&s_mutex);
            if (strcmp(address, resolvedFor) != 0 || (!pcValid && address[0] != '\0' && now - lastResolve > RESOLVE_RETRY))
            {
                snprintf(resolvedFor, sizeof(resolvedFor), "%s", address);
                resolvePc(address);
                lastResolve = now;
            }
        }

        bool pairingNow = atomic_load(&s_pairRequested) || atomic_load(&s_pairCancelRequested);
        if (now - lastSend >= SEND_INTERVAL || pairingNow)
        {
            periodic(now);
            lastSend = now;
        }

        struct sockaddr_in from;
        socklen_t fromLength = sizeof(from);
        ssize_t n = recvfrom(s_sock, s_rxBuffer, sizeof(s_rxBuffer), 0, (struct sockaddr *)&from, &fromLength);
        if (n > 0 && !s_lan && fromServer(&from)) // a late Peer must not replace the LAN endpoint
            handleServerDatagram(s_rxBuffer, (size_t)n);
        else if (n > 0 && fromPc(&from))
            handleDatagram(s_rxBuffer, (size_t)n);
    }
}

void transportGetForwardStats(uint32_t *audio, uint32_t *failed)
{
    *audio = atomic_load(&s_audioForwarded);
    *failed = atomic_load(&s_forwardFailed);
}

bool transportStart(void)
{
    mutexInit(&s_mutex);
    cryptoRandom(s_switchNonce, sizeof(s_switchNonce));
    s_auto = settingsGetStartupMode() == SettingsConnection_Auto;
    if (s_auto)
        atomic_store(&s_status, TransportStatus_Searching);

    s_sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (s_sock < 0)
        return false;

    // The receive timeout only lets the loop come round for Hello/resolve/exit checks.
    struct timeval timeout = {.tv_sec = 0, .tv_usec = 100000};
    setsockopt(s_sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    // Video keyframes arrive as bursts here first now - same headroom as video.c's own socket.
    int rcvBuf = 0x40000;
    setsockopt(s_sock, SOL_SOCKET, SO_RCVBUF, &rcvBuf, sizeof(rcvBuf));

    if (R_FAILED(threadCreate(&s_thread, transportThreadFunc, NULL, NULL,
            TRANSPORT_THREAD_STACK_SIZE, TRANSPORT_THREAD_PRIORITY, TRANSPORT_THREAD_CORE)) ||
        R_FAILED(threadStart(&s_thread)))
    {
        close(s_sock);
        s_sock = -1;
        return false;
    }
    logWrite("transport", "%s - UDP transport started", s_auto ? "Auto mode" : "Internet mode (experimental)");
    return true;
}

TransportStatus transportGetStatus(void)
{
    return s_sock < 0 ? TransportStatus_Off : (TransportStatus)atomic_load(&s_status);
}

const char *transportStatusText(TransportStatus status)
{
    switch (status)
    {
    case TransportStatus_Off: return tr(Str_StatusOff);
    case TransportStatus_NoAddress: return tr(Str_StatusNoAddress);
    case TransportStatus_BadAddress: return tr(Str_StatusBadAddress);
    case TransportStatus_NotPaired: return tr(Str_StatusNotPaired);
    case TransportStatus_Waiting: return tr(Str_StatusWaiting);
    case TransportStatus_Connected: return tr(Str_StatusConnected);
    case TransportStatus_Busy: return tr(Str_StatusBusy);
    case TransportStatus_WrongVersion: return tr(Str_StatusWrongVersion);
    case TransportStatus_Pairing: return tr(Str_StatusPairing);
    case TransportStatus_PairingClosed: return tr(Str_StatusPairingClosed);
    case TransportStatus_PairingCode: return tr(Str_StatusPairingCode);
    case TransportStatus_Paired: return tr(Str_StatusPaired);
    case TransportStatus_PairingRefused: return tr(Str_StatusPairingRefused);
    case TransportStatus_PairingFailed: return tr(Str_StatusPairingFailed);
    case TransportStatus_ServerNotFound: return tr(Str_StatusServerNotFound);
    case TransportStatus_ServerNoAnswer: return tr(Str_StatusServerNoAnswer);
    case TransportStatus_ServerBadKey: return tr(Str_StatusServerBadKey);
    case TransportStatus_ServerNoPc: return tr(Str_StatusServerNoPc);
    case TransportStatus_NoPcId: return tr(Str_StatusNoPcId);
    case TransportStatus_Searching: return tr(Str_StatusSearching);
    case TransportStatus_ChoosePc: return tr(Str_StatusChoosePc);
    case TransportStatus_Lan: return tr(Str_StatusLan);
    }
    return "";
}

void transportStartPairing(void)
{
    atomic_store(&s_pairRequested, true);
}

void transportCancelPairing(void)
{
    atomic_store(&s_pairCancelRequested, true);
}

uint32_t transportPairingCode(void)
{
    return atomic_load(&s_pairCode);
}

void transportBeginSession(void)
{
    atomic_store(&s_ended, false);
}

bool transportWaitWelcome(SolarNxSessionConfig *config)
{
    while (appIsRunning())
    {
        mutexLock(&s_mutex);
        bool connected = s_connected;
        if (connected)
            *config = s_config;
        mutexUnlock(&s_mutex);
        if (connected)
            return true;
        svcSleepThread(50000000ULL); // 50ms - the next Hello (<=1s) brings a Welcome
    }
    return false;
}

bool transportClaimSession(SolarNxSessionConfig *config)
{
    mutexLock(&s_mutex);
    bool connected = s_connected;
    if (connected)
    {
        *config = s_config;
        s_inSession = true;
        atomic_store(&s_ended, false);
    }
    mutexUnlock(&s_mutex);
    return connected;
}

bool transportSendInput(const SolarNxHidPacket *pkt)
{
    if (atomic_load(&s_ended))
        return false;
    if (svcGetSystemTick() - atomic_load(&s_lastValidFromPc) > PC_SILENT_END)
        return false;
    return sendSealed(TYPE_INPUT, pkt, sizeof(*pkt));
}

bool transportSendControl(uint8_t type, const void *payload, size_t length)
{
    uint8_t data[1 + CONTROL_MAX_PAYLOAD];
    if (length > CONTROL_MAX_PAYLOAD)
        return false;
    data[0] = type;
    if (length > 0)
        memcpy(data + 1, payload, length);
    return sendSealed(TYPE_CLIENT_CONTROL, data, 1 + length);
}

void transportSendExitBye(void)
{
    if (!s_haveKeys)
        return;
    uint8_t header[WIRE_HEADER];
    uint8_t packet[WIRE_HEADER + 1 + CRYPTO_OVERHEAD];
    const uint8_t appClosing = 1;
    writeHeader(header, TYPE_BYE);
    mutexLock(&s_mutex);
    if (s_relayDropped)
        s_relay = s_droppedViaRelay;
    for (int i = 0; i < 3; i++)
    {
        size_t size = cryptoSeal(packet, s_keys.encSwitchToPc, s_keys.macSwitchToPc, ++s_sendCounter,
            header, sizeof(header), &appClosing, 1);
        sendToPcLocked(packet, size);
    }
    s_connected = false;
    mutexUnlock(&s_mutex);
    logWrite("transport", "app closing - told the PC");
}

bool transportSendLog(const void *payload, size_t length)
{
    return sendSealed(TYPE_CLIENT_LOG, payload, length);
}

void transportEndSession(void)
{
    if (s_auto)
    {
        byeAndDrop(false);
        return;
    }
    for (int i = 0; i < 3; i++) // a lost Bye would leave the PC waiting for its input timeout
        sendSealed(TYPE_BYE, "", 0);
}
