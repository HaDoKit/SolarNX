#include "discovery.h"

#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <arpa/inet.h>
#include <unistd.h>

#include "../common/appstate/appstate.h"
#include "../common/logger/logger.h"
#include "../control/control.h"
#include "../network/network.h"
#include "../settings/settings.h"

#define DISCOVERY_MAGIC   0x44584E53u // "SNXD"
#define DISCOVERY_VERSION 1
#define DISCOVERY_HEADER  8
#define DEVICE_ID_SIZE    16
#define NAME_SIZE         32
#define PROBE_SIZE        (DISCOVERY_HEADER + DEVICE_ID_SIZE + CONTROL_VERSION_WIRE_SIZE)
#define ANNOUNCE_SIZE     (DISCOVERY_HEADER + SETTINGS_HOST_ID_SIZE + NAME_SIZE + 4 + CONTROL_VERSION_WIRE_SIZE)

_Static_assert(PROBE_SIZE == 52, "Probe and Claim are 52 bytes on the wire");
_Static_assert(ANNOUNCE_SIZE == 80, "Announce is 80 bytes on the wire");

enum { TYPE_PROBE = 1, TYPE_ANNOUNCE = 2, TYPE_CLAIM = 3 };

#define LIST_TTL_NS 60000000000ULL
#define LIST_MAX_MISSES 3    // probes in a row without a reply before a PC leaves the list
#define AUTO_CHOOSE_PROBES 3 // probes in a row with the same single PC before it is chosen

// Lower priority than the streaming threads (0x2C); the stack has to cover two PC lists and logWrite().
#define THREAD_STACK_SIZE   0x4000
#define THREAD_PRIORITY     0x30
#define THREAD_CORE         0
#define PROBE_INTERVAL_NS   2000000000ULL
#define CLAIM_CONNECTED_NS  30000000000ULL

// The list is the only shared state (a zeroed Mutex is unlocked).
static Mutex s_mutex;
typedef struct {
    DiscoveredPc pc;
    u64 seenTick;
    int misses;
} ListEntry;
static ListEntry s_list[DISCOVERY_MAX_PCS];
static int s_listCount = 0;

static Thread s_thread;
static bool s_started = false;
static bool s_wifiBeacon = false; // set before the thread starts
static atomic_bool s_stop = false;
static atomic_bool s_browsing = false;

static void writePacket(uint8_t packet[PROBE_SIZE], uint8_t type)
{
    memset(packet, 0, PROBE_SIZE);
    uint32_t magic = DISCOVERY_MAGIC;
    memcpy(packet, &magic, 4);
    packet[4] = type;
    packet[5] = DISCOVERY_VERSION;
    settingsGetDeviceId(packet + DISCOVERY_HEADER);
    controlWriteOwnVersion(packet + DISCOVERY_HEADER + DEVICE_ID_SIZE);
}

static bool parseAnnounce(const uint8_t *data, size_t length, const struct sockaddr_in *from, DiscoveredPc *out)
{
    uint32_t magic;
    if (length != ANNOUNCE_SIZE)
        return false;
    memcpy(&magic, data, 4);
    if (magic != DISCOVERY_MAGIC || data[4] != TYPE_ANNOUNCE || data[5] != DISCOVERY_VERSION)
        return false;

    const uint8_t *p = data + DISCOVERY_HEADER;
    memset(out, 0, sizeof(*out));
    memcpy(out->hostId, p, SETTINGS_HOST_ID_SIZE);
    p += SETTINGS_HOST_ID_SIZE;
    memcpy(out->name, p, NAME_SIZE);
    p += NAME_SIZE;
    // Host text goes to the log, the menu and the line-based settings file: keep it printable.
    if (out->hostId[0] == '\0')
        return false;
    for (char *c = out->hostId; *c; c++)
        if ((unsigned char)*c < 0x20)
            return false;
    for (char *c = out->name; *c; c++)
        if ((unsigned char)*c < 0x20)
            *c = '?';
    out->mode = p[0];
    out->flags = p[1];
    uint16_t port;
    memcpy(&port, p + 2, 2);

    out->addr.sin_family = AF_INET;
    out->addr.sin_addr = from->sin_addr;
    out->addr.sin_port = htons(port);
    return true;
}

// One broadcast Probe, then Announces into out[] (one per host id, the latest wins) until the timeout,
// or until wantHostId answers - then it is the only entry returned.
static int collect(const char *wantHostId, bool firstOnly, DiscoveredPc *out, int max, u32 timeoutMs)
{
    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock < 0)
        return 0;

    int broadcast = 1;
    setsockopt(sock, SOL_SOCKET, SO_BROADCAST, &broadcast, sizeof(broadcast));
    struct timeval timeout = {.tv_sec = 0, .tv_usec = 50000};
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));

    uint8_t probe[PROBE_SIZE];
    writePacket(probe, TYPE_PROBE);

    struct sockaddr_in to;
    memset(&to, 0, sizeof(to));
    to.sin_family = AF_INET;
    to.sin_addr.s_addr = htonl(INADDR_BROADCAST);
    to.sin_port = htons(SOLARNX_DISCOVERY_PORT);

    int count = 0;
    if (sendto(sock, probe, sizeof(probe), 0, (struct sockaddr *)&to, sizeof(to)) == (ssize_t)sizeof(probe))
    {
        u64 start = armGetSystemTick();
        while (armTicksToNs(armGetSystemTick() - start) < (u64)timeoutMs * 1000000ULL)
        {
            uint8_t reply[ANNOUNCE_SIZE + 1]; // one spare byte, so an oversized datagram is seen as such
            struct sockaddr_in from;
            socklen_t fromLength = sizeof(from);
            ssize_t n = recvfrom(sock, reply, sizeof(reply), 0, (struct sockaddr *)&from, &fromLength);
            DiscoveredPc pc;
            if (n <= 0 || !parseAnnounce(reply, (size_t)n, &from, &pc) ||
                (wantHostId != NULL && strcasecmp(pc.hostId, wantHostId) != 0))
                continue;
            int i = 0;
            while (i < count && strcasecmp(out[i].hostId, pc.hostId) != 0)
                i++;
            if (i == max)
                continue;
            out[i] = pc;
            if (i == count)
                count++;
            if (firstOnly)
                break;
        }
    }
    close(sock);
    return count;
}

// A stable order: replies arrive in any, and the menu's rows must not jump around.
static int compareByName(const void *a, const void *b)
{
    const DiscoveredPc *x = a, *y = b; // also the first member of ListEntry
    int order = strcasecmp(x->name, y->name);
    return order != 0 ? order : strcasecmp(x->hostId, y->hostId);
}

static bool contains(const DiscoveredPc *list, int count, const char *hostId)
{
    for (int i = 0; i < count; i++)
        if (strcasecmp(list[i].hostId, hostId) == 0)
            return true;
    return false;
}

// This probe's replies first, then the entries that missed it but are not given up yet.
static void mergeList(const DiscoveredPc *found, int count)
{
    ListEntry merged[DISCOVERY_MAX_PCS];
    int total = 0;

    mutexLock(&s_mutex);
    u64 now = armGetSystemTick();
    for (int i = 0; i < count && total < DISCOVERY_MAX_PCS; i++)
        merged[total++] = (ListEntry){.pc = found[i], .seenTick = now, .misses = 0};
    for (int i = 0; i < s_listCount && total < DISCOVERY_MAX_PCS; i++)
    {
        ListEntry entry = s_list[i];
        if (!contains(found, count, entry.pc.hostId) && ++entry.misses < LIST_MAX_MISSES &&
            armTicksToNs(now - entry.seenTick) < LIST_TTL_NS)
            merged[total++] = entry;
    }
    qsort(merged, (size_t)total, sizeof(*merged), compareByName);
    memcpy(s_list, merged, (size_t)total * sizeof(*merged));
    s_listCount = total;
    mutexUnlock(&s_mutex);
}

int discoveryFindAll(DiscoveredPc *out, int max, u32 timeoutMs)
{
    int count = collect(NULL, false, out, max, timeoutMs);
    qsort(out, (size_t)count, sizeof(*out), compareByName);
    mergeList(out, count);
    return count;
}

bool discoveryFind(const char *wantHostId, u32 timeoutMs, DiscoveredPc *out)
{
    return collect(wantHostId, true, out, 1, timeoutMs) > 0;
}

int discoveryGetList(DiscoveredPc *out, int max)
{
    mutexLock(&s_mutex);
    int count = 0;
    u64 now = armGetSystemTick();
    for (int i = 0; i < s_listCount && count < max; i++)
        if (armTicksToNs(now - s_list[i].seenTick) < LIST_TTL_NS)
            out[count++] = s_list[i].pc;
    mutexUnlock(&s_mutex);
    return count;
}

bool discoverySendClaim(const DiscoveredPc *pc)
{
    int sock = socket(AF_INET, SOCK_DGRAM, 0);
    if (sock < 0)
        return false;
    uint8_t claim[PROBE_SIZE];
    writePacket(claim, TYPE_CLAIM);
    struct sockaddr_in to = pc->addr;
    to.sin_port = htons(SOLARNX_DISCOVERY_PORT);
    bool sent = sendto(sock, claim, sizeof(claim), 0, (struct sockaddr *)&to, sizeof(to)) == (ssize_t)sizeof(claim);
    close(sock);
    return sent;
}

static void claim(const DiscoveredPc *pc)
{
    static struct in_addr lastClaimed; // this thread only
    if (discoverySendClaim(pc) && pc->addr.sin_addr.s_addr != lastClaimed.s_addr)
    {
        lastClaimed = pc->addr.sin_addr;
        logWrite("discovery", "claimed PC %s on the LAN at %s", pc->name, inet_ntoa(lastClaimed));
    }
}

static void threadFunc(void *arg)
{
    (void)arg;
    u64 lastProbe = 0;
    bool wasBrowsing = false;
    DiscoveredPc chosen = {0}; // where the chosen PC last answered from
    bool autoMode = settingsGetStartupMode() == SettingsConnection_Auto;
    char single[SETTINGS_HOST_ID_SIZE + 1] = ""; // the only PC that answered, and how many times in a row
    int singleProbes = 0;
    while (appIsRunning() && !atomic_load(&s_stop))
    {
        bool browsing = atomic_load(&s_browsing);
        if (browsing && !wasBrowsing)
            lastProbe = 0; // a screen with the list just opened
        wasBrowsing = browsing;

        bool connected = s_wifiBeacon && networkHidConnected();
        // A claim would make the PC dial over Wi-Fi in the middle of an Internet session.
        bool internetSession = networkInternetSessionActive();
        u64 interval = (connected || internetSession) && !browsing ? CLAIM_CONNECTED_NS : PROBE_INTERVAL_NS;
        if ((s_wifiBeacon || browsing) && (lastProbe == 0 || armTicksToNs(armGetSystemTick() - lastProbe) >= interval))
        {
            char id[SETTINGS_HOST_ID_SIZE + 1], name[SETTINGS_PC_NAME_SIZE + 1];
            settingsGetLanPc(id, name);

            DiscoveredPc list[DISCOVERY_MAX_PCS];
            int count = 0;
            bool probed = (!connected && !internetSession) || browsing;
            if (probed)
                count = discoveryFindAll(list, DISCOVERY_MAX_PCS, 500);

            if (probed && !connected && count == 1)
            {
                singleProbes = strcasecmp(single, list[0].hostId) == 0 ? singleProbes + 1 : 1;
                snprintf(single, sizeof(single), "%s", list[0].hostId);
            }
            else
            {
                singleProbes = 0;
                single[0] = '\0';
            }

            if (s_wifiBeacon && !internetSession)
            {
                if (id[0] == '\0' && singleProbes >= AUTO_CHOOSE_PROBES)
                {
                    settingsSetLanPc(list[0].hostId, list[0].name);
                    settingsGetLanPc(id, name);
                    logWrite("discovery", "only one PC on the LAN - chose %s", list[0].name);
                }
                uint8_t key[32];
                char hostId[SETTINGS_HOST_ID_SIZE + 1];
                if (autoMode && id[0] == '\0' && settingsGetPairing(key, hostId))
                    snprintf(id, sizeof(id), "%s", hostId);
                bool found = false;
                for (int i = 0; i < count && !found; i++)
                    if (strcasecmp(list[i].hostId, id) == 0)
                    {
                        chosen = list[i];
                        found = true;
                    }
                if (connected && id[0] != '\0')
                {
                    // No list refresh during a session: claim where it last answered from.
                    if (found || strcasecmp(chosen.hostId, id) == 0 || discoveryFind(id, 500, &chosen))
                        claim(&chosen);
                }
                else if (found)
                {
                    claim(&chosen);
                }
            }
            lastProbe = armGetSystemTick();
        }
        svcSleepThread(200000000ULL); // 200ms - notice a dropped session or the exit soon
    }
}

void discoveryStart(bool wifiBeacon)
{
    if (s_started)
        return;
    s_wifiBeacon = wifiBeacon;
    if (R_FAILED(threadCreate(&s_thread, threadFunc, NULL, NULL, THREAD_STACK_SIZE, THREAD_PRIORITY, THREAD_CORE)))
    {
        logWrite("discovery", "failed to create the LAN discovery thread");
        return;
    }
    if (R_FAILED(threadStart(&s_thread)))
    {
        threadClose(&s_thread);
        logWrite("discovery", "failed to start the LAN discovery thread");
        return;
    }
    s_started = true;
}

void discoverySetBrowsing(bool browsing)
{
    atomic_store(&s_browsing, browsing);
}

void discoveryStop(void)
{
    if (!s_started)
        return;
    atomic_store(&s_stop, true);
    threadWaitForExit(&s_thread);
    threadClose(&s_thread);
    s_started = false;
}
