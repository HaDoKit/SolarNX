#include "logger.h"

#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <switch.h>

#include <libavutil/log.h>

#ifdef DEBUG
#include <unistd.h>
#endif

#if defined(SOLARNX_TEST_AUTOPICK)
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#endif

#define LOG_DIR  "sdmc:/switch/SolarNX"
#define LOG_PATH LOG_DIR "/orbitnx.log"

static Mutex s_logMutex;

// On-SD log file, kept open for the whole session. NULL when the open failed (no SD, read-only,
// etc.) - every use is best-effort and guarded by this check, so a missing file never stops the
// app. Shared by DEBUG and release builds: a release build has no nxlink console, so this is the
// only way to diagnose it remotely (pull the file over FTP with sys-ftpd).
static FILE *s_logFile = NULL;

// In-memory ring of the most recent log bytes. LOGTAIL reads back from here instead of re-opening
// the SD file: logger.c holds the file open for writing for the whole session, and FatFs refuses a
// second open for reading of a file that is already open. The ring is the read side; the SD file
// keeps behaving exactly as before.
#define LOG_RING_SIZE 16384
static char s_ring[LOG_RING_SIZE];
static size_t s_ringLen = 0;

#ifdef DEBUG
static int s_nxlinkFd = -1;
#endif

// The PC-bound copy (see logger.h). Its own mutex: the sender must never wait on an SD card flush.
#define UPLOAD_RING_SIZE (64 * 1024)
#define PREVIOUS_TAIL_SIZE (16 * 1024)
static Mutex s_uploadMutex;
static char s_upload[UPLOAD_RING_SIZE];
static size_t s_uploadHead = 0; // oldest byte
static size_t s_uploadLen = 0;
static size_t s_uploadDropped = 0;
static __thread bool s_uploadSuppressed = false;

static void uploadAppend(const char *s, size_t n)
{
    if (s_uploadSuppressed)
        return;
    mutexLock(&s_uploadMutex);
    for (size_t i = 0; i < n; i++)
    {
        s_upload[(s_uploadHead + s_uploadLen) % UPLOAD_RING_SIZE] = s[i];
        if (s_uploadLen < UPLOAD_RING_SIZE)
            s_uploadLen++;
        else
        {
            s_uploadHead = (s_uploadHead + 1) % UPLOAD_RING_SIZE;
            s_uploadDropped++;
        }
    }
    mutexUnlock(&s_uploadMutex);
}

size_t logUploadPending(void)
{
    mutexLock(&s_uploadMutex);
    size_t pending = s_uploadLen;
    mutexUnlock(&s_uploadMutex);
    return pending;
}

size_t logTakeUpload(char *out, size_t outCap)
{
    size_t n = 0;
    mutexLock(&s_uploadMutex);
    if (s_uploadDropped > 0)
    {
        n = (size_t)snprintf(out, outCap, "\n[log: %zu bytes dropped]\n", s_uploadDropped);
        s_uploadDropped = 0;
    }
    while (n < outCap && s_uploadLen > 0)
    {
        out[n++] = s_upload[s_uploadHead];
        s_uploadHead = (s_uploadHead + 1) % UPLOAD_RING_SIZE;
        s_uploadLen--;
    }
    mutexUnlock(&s_uploadMutex);
    return n;
}

void logUploadSuppress(bool on)
{
    s_uploadSuppressed = on;
}

// Queues the end of the log as the last run left it, so a crash shows up on the PC. Before
// openLogFile(): FatFs refuses to read a file that is already open for writing.
static void queuePreviousTail(void)
{
    FILE *file = fopen(LOG_PATH, "rb");
    if (file == NULL)
        return;

    static char tail[PREVIOUS_TAIL_SIZE];
    size_t n = 0, start = 0;
    if (fseek(file, 0, SEEK_END) == 0)
    {
        long size = ftell(file);
        long from = size > PREVIOUS_TAIL_SIZE ? size - PREVIOUS_TAIL_SIZE : 0;
        if (size > 0 && fseek(file, from, SEEK_SET) == 0)
            n = fread(tail, 1, sizeof(tail), file);
        if (from > 0) // starts mid-line
        {
            while (start < n && tail[start] != '\n')
                start++;
            if (start < n)
                start++;
        }
    }
    fclose(file);
    if (n <= start)
        return;

    static const char head[] = "--- previous session tail ---\n";
    static const char foot[] = "\n--- end of previous session tail ---\n";
    uploadAppend(head, sizeof(head) - 1);
    uploadAppend(tail + start, n - start);
    uploadAppend(foot, sizeof(foot) - 1);
}

// Opens the on-SD log for append and writes the session header. sdmc is mounted by the libnx
// runtime before main(), so it is already usable here - logInit() runs from initNetwork(), which
// is after settingsInit() has already read sdmc:/switch/SolarNX/settings.cfg. mkdir() is a
// harmless no-op error if the directory already exists (it does, next to the .nro).
static void openLogFile(void)
{
    mkdir(LOG_DIR, 0777);
    s_logFile = fopen(LOG_PATH, "a");
    if (s_logFile == NULL)
        return;

    time_t now = time(NULL);
    struct tm tm;
    char stamp[32] = "unknown time";
    if (localtime_r(&now, &tm) != NULL)
        strftime(stamp, sizeof(stamp), "%Y-%m-%d %H:%M:%S", &tm);

    char header[160];
    snprintf(header, sizeof(header), "=== SolarNX client log, session start, %s, version %s, protocol %d.%d ===\n",
             stamp, SOLARNX_VERSION, SOLARNX_PROTOCOL_MAJOR, SOLARNX_PROTOCOL_MINOR);
    uploadAppend(header, strlen(header));
    fputs(header, s_logFile);
    fflush(s_logFile);
}

bool logInit(void)
{
    mutexInit(&s_logMutex);

    // File log first, so even the nxlink connection line below lands on the SD card too.
    queuePreviousTail();
    openLogFile();

#ifdef DEBUG
    // Requires the BSD socket service to already be up - see network.h's networkInit().
    int fd = nxlinkStdio();
#if defined(SOLARNX_TEST_AUTOPICK)
    // Testing build only (Makefile TEST_AUTOPICK=1): in the Ryubing emulator the .nro is launched from
    // a file, so there is no hbloader nxlink host for nxlinkStdio() to connect back to - the log
    // stream would be silently lost. Fall back to a plain TCP connect to the PC's loopback nxlink log
    // port (the guest's sockets are proxied onto the host stack), so the emulator run can be
    // diagnosed from the same nxlink-log listener the real console uses.
    if (fd < 0)
    {
        int sock = socket(AF_INET, SOCK_STREAM, 0);
        if (sock >= 0)
        {
            struct sockaddr_in addr;
            memset(&addr, 0, sizeof(addr));
            addr.sin_family = AF_INET;
            addr.sin_port = htons(28771);
            addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);

            // nxlinkStdio() also dup2()s the socket onto stdout/stderr; do the same here, otherwise
            // logWrite()'s printf() output would never reach the socket.
            if (connect(sock, (struct sockaddr *)&addr, sizeof(addr)) == 0 &&
                dup2(sock, STDOUT_FILENO) >= 0 && dup2(sock, STDERR_FILENO) >= 0)
            {
                fd = sock;
                logWrite("logger", "nxlink fallback to 127.0.0.1:28771");
            }
            else
            {
                close(sock);
            }
        }
    }
#endif
    if (fd < 0)
        return false;

    s_nxlinkFd = fd;
    logWrite("logger", "nxlink debug console connected");
#endif

    return true;
}

static void ringAppend(const char *s, size_t n)
{
    if (n == 0) return;
    if (n >= LOG_RING_SIZE) { s += n - LOG_RING_SIZE; n = LOG_RING_SIZE; }
    if (s_ringLen + n > LOG_RING_SIZE)
    {
        size_t drop = s_ringLen + n - LOG_RING_SIZE;
        memmove(s_ring, s_ring + drop, s_ringLen - drop);
        s_ringLen -= drop;
    }
    memcpy(s_ring + s_ringLen, s, n);
    s_ringLen += n;
}

void logWrite(const char *category, const char *fmt, ...)
{
    mutexLock(&s_logMutex);

    printf("[%s] ", category);

    va_list args;
    va_start(args, fmt);
    va_list fileArgs;
    va_copy(fileArgs, args);
    vprintf(fmt, args);
    va_end(args);

    printf("\n");

    // Format the line once, then mirror it into the in-memory ring (read back by LOGTAIL) and, if
    // open, to the SD file. The ring exists because the SD file is held open for writing for the
    // whole session, so a second open for reading is blocked by FatFs.
    char line[1024];
    vsnprintf(line, sizeof(line), fmt, fileArgs);

    char prefix[64];
    int pn = snprintf(prefix, sizeof(prefix), "[%s] ", category);
    if (pn > 0) ringAppend(prefix, (size_t)pn < sizeof(prefix) ? (size_t)pn : sizeof(prefix) - 1);
    ringAppend(line, strlen(line));
    ringAppend("\n", 1);

    if (pn > 0) uploadAppend(prefix, (size_t)pn < sizeof(prefix) ? (size_t)pn : sizeof(prefix) - 1);
    uploadAppend(line, strlen(line));
    uploadAppend("\n", 1);

    // Mirror the same line to the SD file, if open. fflush() after every line so it is readable
    // over FTP immediately; the existing per-call mutex serializes writers, so no extra throttle
    // is added here. On a write failure (card pulled/full) drop the file log and report once
    // through the normal path instead of taking the app down.
    if (s_logFile != NULL)
    {
        bool failed = fputs(prefix, s_logFile) == EOF;
        if (!failed)
            failed = fputs(line, s_logFile) == EOF;
        if (!failed)
            failed = fputc('\n', s_logFile) == EOF;
        if (!failed)
            failed = fflush(s_logFile) != 0;

        if (failed)
        {
            fclose(s_logFile);
            s_logFile = NULL;
            printf("[logger] SD log write failed - file logging disabled\n");
        }
    }
    va_end(fileArgs);

    mutexUnlock(&s_logMutex);
}

static void ffmpegLogCallback(void *avcl, int level, const char *fmt, va_list args)
{
    // Exception to the ERROR-only filter below: libavformat's UDP "Circular buffer overrun"
    // is logged at WARNING, and it's the one direct on-device proof that video datagrams were
    // dropped on this side (rather than lost over Wi-Fi). Checked on the raw format string, so
    // every other warning still costs nothing beyond this strstr.
    bool isUdpOverrun = level == AV_LOG_WARNING && strstr(fmt, "overrun") != NULL;
    if (level > av_log_get_level() && !isUdpOverrun)
        return;

    char message[256];
    vsnprintf(message, sizeof(message), fmt, args);

    // av_log messages conventionally end with their own '\n' - strip it, logWrite() adds one.
    size_t len = strlen(message);
    while (len > 0 && (message[len - 1] == '\n' || message[len - 1] == '\r'))
        message[--len] = '\0';

    (void)avcl;
    logWrite("ffmpeg", "%s", message);
}

void logInstallFfmpegCallback(void)
{
    av_log_set_callback(ffmpegLogCallback);

    // Confirmed live: at the default level (INFO), NVTEGRA's decode path logs an "alignment,
    // falling back to cpu transfer" line on nearly every frame - tens of times a second, each one
    // going through logWrite()'s mutex and (in a DEBUG build) the nxlink socket. That overhead was
    // itself observed contributing to audio glitches (audio.c's raw socket has no large buffer of
    // its own, so brief CPU starvation drops packets instead of just adding latency). ERROR keeps
    // genuine failures visible without the per-frame noise.
    av_log_set_level(AV_LOG_ERROR);
}

void logExit(void)
{
    if (s_logFile != NULL)
    {
        fclose(s_logFile);
        s_logFile = NULL;
    }

#ifdef DEBUG
    if (s_nxlinkFd >= 0)
    {
        close(s_nxlinkFd);
        s_nxlinkFd = -1;
    }
#endif
}

// Copies the newest maxLines lines (at most outCap bytes) of the in-memory ring into out. Reads a
// snapshot under the mutex, then trims to a line boundary - the same shape the old SD-file reader
// used, just sourced from memory instead of re-opening the open-for-write log file.
size_t logReadTail(char *out, size_t outCap, unsigned maxLines)
{
    if (out == NULL || outCap == 0 || maxLines == 0)
        return 0;

    static char tmp[LOG_RING_SIZE];
    size_t len;

    mutexLock(&s_logMutex);
    len = s_ringLen;
    memcpy(tmp, s_ring, len);
    mutexUnlock(&s_logMutex);

    if (len == 0)
        return 0;

    // Trim trailing newlines so they don't count as an extra empty line.
    while (len > 0 && (tmp[len - 1] == '\n' || tmp[len - 1] == '\r'))
        len--;
    if (len == 0)
        return 0;

    // Walk backwards until maxLines newlines have been seen - that line is the first one to keep.
    size_t first = 0;
    size_t seen = 0;
    for (size_t i = len; i > 0; )
    {
        i--;
        if (tmp[i] == '\n')
        {
            seen++;
            if (seen >= maxLines)
            {
                first = i + 1;
                break;
            }
        }
    }

    // Enforce the message byte cap, keeping the newest bytes and starting on a line boundary.
    if (len - first > outCap)
    {
        size_t cut = first + (len - first - outCap);
        while (cut < len && tmp[cut] != '\n')
            cut++;
        if (cut < len)
            cut++;
        first = cut;
    }
    if (len - first > outCap)
        first = len - outCap; // pathological: one line longer than the cap

    size_t outLen = len - first;
    memcpy(out, tmp + first, outLen);
    return outLen;
}
