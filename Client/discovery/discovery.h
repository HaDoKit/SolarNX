#pragma once

#include <stdbool.h>
#include <netinet/in.h>

#include <switch.h>

// Finding the PCs on the local network: a UDP broadcast Probe, answered by each PC's Announce. Wire
// format (little-endian) mirrors the PC side; change both together.
//   header: u32 magic "SNXD", u8 type, u8 version = 1, u16 0
//   Probe (1):    header, deviceId[16], this app's version[28] (controlWriteOwnVersion) - 52 bytes
//   Announce (2): header, hostId[8], name[32], u8 mode, u8 flags, u16 internetPort, version[28] - 80 bytes
//   Claim (3):    same layout as Probe, unicast to the chosen PC, which answers with an Announce
// In Wi-Fi mode a Claim is what makes the chosen PC take this console's address; in Internet mode the
// Announce gives transport.c a direct endpoint at home, with no address or server typed in.

#define SOLARNX_DISCOVERY_PORT 19005
#define DISCOVERY_MAX_PCS 8

#define DISCOVERY_MODE_WIFI     0
#define DISCOVERY_MODE_INTERNET 1
#define DISCOVERY_MODE_AUTO     2

#define DISCOVERY_FLAG_ARMED             0x01
#define DISCOVERY_FLAG_INTERNET_LISTENER 0x02
#define DISCOVERY_FLAG_SERVER            0x04

typedef struct {
    struct sockaddr_in addr; // the PC's IP, port = its Internet port
    char hostId[9];
    char name[33];
    u8 mode;
    u8 flags;
} DiscoveredPc;

// Sends one Probe and collects the Announces for timeoutMs, one per host id, sorted by name. Returns
// how many answered this time (<= max) and merges them into the list below. Blocking, any thread.
int discoveryFindAll(DiscoveredPc *out, int max, u32 timeoutMs);

// Like discoveryFindAll, but returns as soon as the PC with wantHostId answers (any PC if NULL), and
// leaves the list alone.
bool discoveryFind(const char *wantHostId, u32 timeoutMs, DiscoveredPc *out);

// The PCs seen by discoveryFindAll: one stays until it missed 3 probes in a row or was last heard a
// minute ago, so a single lost reply changes nothing. Sorted by name. Any thread.
int discoveryGetList(DiscoveredPc *out, int max);

// Tells this PC it is the chosen one. Any thread.
bool discoverySendClaim(const DiscoveredPc *pc);

// The background thread; call after networkInit(). With wifiBeacon (Wi-Fi and Auto mode) it looks
// every 2s while no HID session is up and claims the chosen PC (choosing it by itself if it was the
// only one in 3 probes in a row; Auto also claims the paired PC while none is chosen), and claims it
// every 30s during a Wi-Fi session. Nothing is claimed during an Internet session. In any mode it
// keeps the list fresh while browsing.
void discoveryStart(bool wifiBeacon);
// A screen showing the list is open: refresh it every 2s. Any thread.
void discoverySetBrowsing(bool browsing);
// Stops and joins the thread (no-op if it never started) - before the socket service goes away.
void discoveryStop(void);
