#include "remote.h"

#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <sys/stat.h>
#include <unistd.h>
#include <poll.h>
#include <malloc.h>

#include <switch.h>
#include <switch/crypto/sha256.h>
#include <switch/runtime/env.h>

#include "control.h"
#include "../common/logger/logger.h"
#include "../common/appstate/appstate.h"
#include "../settings/settings.h"
#include "../audio/audio.h"
#include "../video/video.h"

// On-SD locations. An update is staged next to the running .nro under a fixed .new name and is never
// applied by this process: the host renames it over the canonical path by FTP while the app is
// closed. The log file is the one logger.c keeps open.
#define REMOTE_DIR       "sdmc:/switch/SolarNX"
#define REMOTE_NRO_PATH  REMOTE_DIR "/SolarNX-Switch.nro"   // canonical (forwarder/hbmenu target)
#define REMOTE_NRO_NEW   REMOTE_DIR "/SolarNX-Switch.nro.new"
#define REMOTE_LOG_PATH  REMOTE_DIR "/orbitnx.log"

// LOGTAIL: at most this many lines, read from the end of the file in blocks. The wire payload cap is
// 4096, so a LOG message can carry 4096 - 4 (the u32 length) = 4092 text bytes; the reader still
// reads up to 8192 from the end and then keeps only the newest 4092, which is what a "tail" wants.
#define REMOTE_LOG_MAX_LINES 200
#define REMOTE_LOG_READ_MAX  8192
#define REMOTE_LOG_MSG_MAX   (REMOTE_MAX_PAYLOAD - 4)

// Refuse absurd UPDATE_BEGIN sizes rather than filling the SD card on a bad/hostile frame. A Switch
// .nro is a few tens of MB; 256MB is comfortably beyond any real build.
#define REMOTE_MAX_UPDATE_BYTES (256u * 1024 * 1024)

// Receiver thread: idle in accept/poll almost all the time, short bursts during an update. Covers a
// 4KB frame plus a 4KB hash read buffer on the heap/statics, so 0x8000 is plenty - same conventions
// as the library thread (core 0, priority 0x2C).
#define REMOTE_THREAD_STACK_SIZE 0x8000
#define REMOTE_THREAD_PRIORITY   0x2C
#define REMOTE_THREAD_CORE       0

static int s_listenSock = -1;
static Thread s_thread;
static u64 s_startTick = 0; // uptime base for PONG

// Only ever touched by the remote thread (one connection at a time), so no lock is needed.
typedef struct {
    FILE *file;
    uint32_t total;
    uint8_t expected[32];
    bool active;
} RemoteUpdate;
static RemoteUpdate s_update;

// Reads exactly len bytes. Idle connections are allowed to stay open: poll() wakes every 100ms so
// appIsRunning() is still noticed, instead of a receive timeout dropping a quiet PC.
static bool recvAll(int sock, void *data, size_t len)
{
    uint8_t *p = (uint8_t *)data;
    size_t got = 0;
    while (got < len)
    {
        if (!appIsRunning())
            return false;

        struct pollfd pfd = {.fd = sock, .events = POLLIN};
        int ready = poll(&pfd, 1, 100);
        if (ready < 0)
            return false;
        if (ready == 0)
            continue;

        ssize_t n = recv(sock, p + got, len - got, MSG_DONTWAIT);
        if (n == 0)
            return false; // peer closed
        if (n < 0)
        {
            if (errno == EAGAIN || errno == EWOULDBLOCK)
                continue;
            return false;
        }
        got += (size_t)n;
    }
    return true;
}

// Sends exactly len bytes with a 5s budget, poll()/MSG_DONTWAIT style - the same shape network.c's
// sendAllPoll() uses so a wedged peer can't park this thread forever.
static bool sendAll(int sock, const void *data, size_t len)
{
    const uint8_t *p = (const uint8_t *)data;
    size_t sent = 0;
    uint64_t deadline = armTicksToNs(armGetSystemTick()) + 5000000000ULL;
    while (sent < len)
    {
        uint64_t now = armTicksToNs(armGetSystemTick());
        if (now >= deadline)
            return false;
        uint64_t remaining = deadline - now;
        if (remaining > 50000000ULL)
            remaining = 50000000ULL;
        int waitMs = (int)((remaining + 999999ULL) / 1000000ULL);

        struct pollfd pfd = {.fd = sock, .events = POLLOUT};
        if (poll(&pfd, 1, waitMs) <= 0)
            continue;

        ssize_t n = send(sock, p + sent, len - sent, MSG_DONTWAIT);
        if (n < 0)
        {
            if (errno == EAGAIN || errno == EWOULDBLOCK)
                continue;
            return false;
        }
        if (n == 0)
            return false;
        sent += (size_t)n;
    }
    return true;
}

static bool sendFrame(int sock, uint8_t type, const void *payload, size_t len)
{
    if (len > REMOTE_MAX_PAYLOAD)
        return false;

    static uint8_t frame[3 + REMOTE_MAX_PAYLOAD];
    uint16_t frameLen = (uint16_t)(1 + len);
    memcpy(frame, &frameLen, 2);
    frame[2] = type;
    if (len > 0)
        memcpy(frame + 3, payload, len);
    return sendAll(sock, frame, 3 + len);
}

static bool sendOk(int sock)
{
    uint8_t code = 0;
    return sendFrame(sock, REMOTE_MSG_OK, &code, 1);
}

// Always reports false: the protocol closes the connection after an ERROR (remote.h).
static bool sendError(int sock, uint8_t code, const char *text)
{
    uint8_t buf[1 + 128];
    size_t n = strlen(text);
    if (n > sizeof(buf) - 1)
        n = sizeof(buf) - 1;
    buf[0] = code;
    memcpy(buf + 1, text, n);
    sendFrame(sock, REMOTE_MSG_ERROR, buf, 1 + n);
    return false;
}

static void abortUpdate(void)
{
    if (s_update.file != NULL)
    {
        fclose(s_update.file);
        s_update.file = NULL;
    }
    if (s_update.active)
    {
        remove(REMOTE_NRO_NEW);
        s_update.active = false;
    }
}

// Streams a file through libnx's hardware SHA-256 (sha256Context*) - sha256CalculateHash() would need
// the whole .nro in memory, which a real build doesn't have room for.
static bool hashFile(const char *path, uint8_t out[32], uint32_t *outSize)
{
    FILE *f = fopen(path, "rb");
    if (f == NULL)
        return false;

    static uint8_t buf[16384];
    Sha256Context ctx;
    sha256ContextCreate(&ctx);
    uint32_t total = 0;
    size_t n;
    while ((n = fread(buf, 1, sizeof(buf), f)) > 0)
    {
        sha256ContextUpdate(&ctx, buf, n);
        total += (uint32_t)n;
    }
    bool ok = !ferror(f);
    fclose(f);
    if (!ok)
        return false;

    sha256ContextGetHash(&ctx, out);
    if (outSize != NULL)
        *outSize = total;
    return true;
}

// Returns the last maxLines lines (at most outCap bytes) of the in-memory log ring. The SD log file
// is held open for writing by logger.c, so it can't be re-opened for reading here (FatFs blocks
// that); logger keeps a ring of recent log bytes specifically for this.
static size_t readLogTail(char *out, size_t outCap, uint16_t maxLines)
{
    return logReadTail(out, outCap, maxLines);
}

static bool handlePing(int sock)
{
    // controlWriteOwnVersion() fills exactly the PONG's first 28 bytes: u16 major, u16 minor,
    // char[24] version (zero-padded).
    uint8_t pong[CONTROL_VERSION_WIRE_SIZE + 4 + 4];
    controlWriteOwnVersion(pong);

    uint32_t uptimeS = (uint32_t)(armTicksToNs(armGetSystemTick() - s_startTick) / 1000000000ULL);
    struct mallinfo mi = mallinfo();
    uint32_t freeHeap = mi.fordblks > 0xFFFFFFFFu ? 0xFFFFFFFFu : (uint32_t)mi.fordblks;

    memcpy(pong + CONTROL_VERSION_WIRE_SIZE, &uptimeS, 4);
    memcpy(pong + CONTROL_VERSION_WIRE_SIZE + 4, &freeHeap, 4);
    return sendFrame(sock, REMOTE_MSG_PONG, pong, sizeof(pong));
}

static bool handleStats(int sock)
{
    uint32_t inflight = 0, late = 0, backlog = 0, concealed = 0, drift = 0, audioReconnects = 0;
    audioGetRemoteStats(&inflight, &late, &backlog, &concealed, &drift, &audioReconnects);

    uint32_t stats[8];
    stats[0] = videoGetFpsForRemote();
    stats[1] = inflight;
    stats[2] = late;
    stats[3] = backlog;
    stats[4] = concealed;
    stats[5] = drift;
    stats[6] = videoGetReconnectCount();
    stats[7] = audioReconnects;
    return sendFrame(sock, REMOTE_MSG_STATS_R, stats, sizeof(stats));
}

static bool handleLogTail(int sock, const uint8_t *payload, size_t len)
{
    if (len < 2)
        return sendError(sock, REMOTE_ERR_GENERIC, "LOGTAIL needs a line count");

    uint16_t lines;
    memcpy(&lines, payload, 2);
    if (lines > REMOTE_LOG_MAX_LINES)
        lines = REMOTE_LOG_MAX_LINES;

    static char text[REMOTE_LOG_MSG_MAX];
    size_t textLen = readLogTail(text, sizeof(text), lines);

    // Temporary diagnostic: an empty ring means nothing has been logged yet (logger not
    // initialized), which would otherwise look like a broken LOGTAIL on the PC side.
    if (textLen == 0)
    {
        static const char emptyMsg[] = "log ring is empty (logger not initialized?)";
        textLen = sizeof(emptyMsg) - 1;
        memcpy(text, emptyMsg, textLen);
    }

    uint8_t out[4 + REMOTE_LOG_MSG_MAX];
    uint32_t total = (uint32_t)textLen;
    memcpy(out, &total, 4);
    memcpy(out + 4, text, textLen);
    return sendFrame(sock, REMOTE_MSG_LOG, out, 4 + textLen);
}

static bool handleLogClear(int sock)
{
    // logger.c keeps the file open for the whole session; removing it underneath the open FILE would
    // leave the logger writing into a deleted inode (or fail on FAT). Refuse instead of half-working.
    return sendError(sock, REMOTE_ERR_UNSUPPORTED, "log file is open; clear not supported");
}

static bool handleUpdateBegin(int sock, const uint8_t *payload, size_t len)
{
    if (len < 4 + 32)
        return sendError(sock, REMOTE_ERR_GENERIC, "UPDATE_BEGIN needs size + sha256");

    uint32_t total;
    memcpy(&total, payload, 4);
    if (total == 0 || total > REMOTE_MAX_UPDATE_BYTES)
        return sendError(sock, REMOTE_ERR_GENERIC, "UPDATE_BEGIN size out of range");

    abortUpdate();
    mkdir(REMOTE_DIR, 0777); // harmless no-op if it already exists

    FILE *f = fopen(REMOTE_NRO_NEW, "wb");
    if (f == NULL)
        return sendError(sock, REMOTE_ERR_IO, "cannot open the update file");

    s_update.file = f;
    s_update.total = total;
    memcpy(s_update.expected, payload + 4, 32);
    s_update.active = true;
    logWrite("remote", "update: receiving %u bytes", (unsigned)total);
    return sendOk(sock);
}

static bool handleUpdateChunk(int sock, const uint8_t *payload, size_t len)
{
    if (!s_update.active)
        return sendError(sock, REMOTE_ERR_NO_UPDATE, "no UPDATE_BEGIN");
    if (len < 4)
        return sendError(sock, REMOTE_ERR_GENERIC, "chunk too short");

    uint32_t offset;
    memcpy(&offset, payload, 4);
    size_t dataLen = len - 4;
    if (offset > s_update.total || dataLen > s_update.total - offset)
        return sendError(sock, REMOTE_ERR_GENERIC, "chunk out of range");

    if (fseek(s_update.file, (long)offset, SEEK_SET) != 0)
        return sendError(sock, REMOTE_ERR_IO, "seek failed");
    if (dataLen > 0 && fwrite(payload + 4, 1, dataLen, s_update.file) != dataLen)
        return sendError(sock, REMOTE_ERR_IO, "write failed");

    return sendOk(sock);
}

static bool handleUpdateEnd(int sock)
{
    if (!s_update.active)
        return sendError(sock, REMOTE_ERR_NO_UPDATE, "no UPDATE_BEGIN");

    FILE *f = s_update.file;
    uint32_t total = s_update.total;
    uint8_t expected[32];
    memcpy(expected, s_update.expected, 32);
    s_update.file = NULL;
    s_update.active = false;

    if (f == NULL || fflush(f) != 0)
    {
        if (f != NULL)
            fclose(f);
        remove(REMOTE_NRO_NEW);
        return sendError(sock, REMOTE_ERR_IO, "flush failed");
    }
    fclose(f);

    struct stat st;
    if (stat(REMOTE_NRO_NEW, &st) != 0 || (uint64_t)st.st_size != total)
    {
        remove(REMOTE_NRO_NEW);
        return sendError(sock, REMOTE_ERR_HASH_MISMATCH, "update size mismatch");
    }

    uint8_t actual[32];
    if (!hashFile(REMOTE_NRO_NEW, actual, NULL) || memcmp(actual, expected, 32) != 0)
    {
        remove(REMOTE_NRO_NEW);
        return sendError(sock, REMOTE_ERR_HASH_MISMATCH, "update hash mismatch");
    }

    logWrite("remote", "update: verified and staged; it is applied when the app is closed");
    return sendOk(sock);
}

static bool handleRestart(int sock)
{
    // A self-restart needs envSetNextLoad, which reboots the console when the app was launched
    // from a forwarder tile - never call it. The host applies updates by FTP while the app is off.
    return sendError(sock, REMOTE_ERR_UNSUPPORTED, "restart not supported");
}

static bool handleGetVersion(int sock)
{
    uint8_t version[CONTROL_APP_VERSION_SIZE];
    memset(version, 0, sizeof(version));
    strncpy((char *)version, SOLARNX_VERSION, sizeof(version) - 1);
    return sendFrame(sock, REMOTE_MSG_VERSION, version, sizeof(version));
}

static bool handleMessage(int sock, uint8_t type, const uint8_t *payload, size_t len)
{
    switch (type)
    {
    case REMOTE_MSG_PING:
        return handlePing(sock);
    case REMOTE_MSG_STATS:
        return handleStats(sock);
    case REMOTE_MSG_LOGTAIL:
        return handleLogTail(sock, payload, len);
    case REMOTE_MSG_LOGCLEAR:
        return handleLogClear(sock);
    case REMOTE_MSG_UPDATE_BEGIN:
        return handleUpdateBegin(sock, payload, len);
    case REMOTE_MSG_UPDATE_CHUNK:
        return handleUpdateChunk(sock, payload, len);
    case REMOTE_MSG_UPDATE_END:
        return handleUpdateEnd(sock);
    case REMOTE_MSG_RESTART:
        return handleRestart(sock);
    case REMOTE_MSG_GET_VERSION:
        return handleGetVersion(sock);
    default:
        return sendError(sock, REMOTE_ERR_UNKNOWN_TYPE, "unknown message type");
    }
}

static void handleConnection(int sock)
{
    // Anything a previous connection left half-written is garbage now.
    abortUpdate();

    while (appIsRunning())
    {
        uint16_t frameLen;
        if (!recvAll(sock, &frameLen, 2))
            break;
        if (frameLen < 1 || frameLen > 1 + REMOTE_MAX_PAYLOAD)
        {
            logWrite("remote", "bad frame length %u - closing", (unsigned)frameLen);
            break;
        }

        uint8_t frame[1 + REMOTE_MAX_PAYLOAD];
        if (!recvAll(sock, frame, frameLen))
            break;

        if (!handleMessage(sock, frame[0], frame + 1, frameLen - 1))
            break;
    }

    abortUpdate();
}

static void remoteThreadFunc(void *arg)
{
    (void)arg;
    // Never joined - like the HID/library threads, it ends with the process (blocked in accept).
    while (appIsRunning())
    {
        int sock = accept(s_listenSock, NULL, NULL);
        if (sock < 0)
        {
            if (!appIsRunning())
                break;
            svcSleepThread(100000000ULL); // 100ms - don't spin if accept keeps failing
            continue;
        }

        logWrite("remote", "control client connected");
        handleConnection(sock);
        close(sock);
        logWrite("remote", "control client disconnected");
    }
}

bool remoteStart(void)
{
    s_startTick = armGetSystemTick();

    // Internet mode: no TCP listener here, the same rule network.c/library.c follow. The PC's LAN
    // dial into 19004 would just hang in the kernel backlog otherwise.
    if (settingsGetConnectionMode() == SettingsConnection_Internet)
        return true;

    s_listenSock = socket(AF_INET, SOCK_STREAM, 0);
    if (s_listenSock < 0)
        return false;

    int reuse = 1;
    setsockopt(s_listenSock, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = INADDR_ANY;
    addr.sin_port = htons(SOLARNX_CONTROL_PORT);

    if (bind(s_listenSock, (struct sockaddr *)&addr, sizeof(addr)) != 0 || listen(s_listenSock, 1) != 0)
    {
        close(s_listenSock);
        s_listenSock = -1;
        return false;
    }

    if (R_FAILED(threadCreate(&s_thread, remoteThreadFunc, NULL, NULL,
            REMOTE_THREAD_STACK_SIZE, REMOTE_THREAD_PRIORITY, REMOTE_THREAD_CORE)) ||
        R_FAILED(threadStart(&s_thread)))
    {
        close(s_listenSock);
        s_listenSock = -1;
        return false;
    }

    logWrite("remote", "control listener up on port %d, next-load %s", 19004, envHasNextLoad() ? "supported" : "unsupported");
    return true;
}

void remoteExit(void)
{
    // Only the listener is closed here: an in-flight connection's file work belongs to the remote
    // thread and the process is about to exit anyway.
    if (s_listenSock >= 0)
    {
        close(s_listenSock);
        s_listenSock = -1;
    }
}
