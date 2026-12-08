using System.Collections.Concurrent;
using System.Text;

namespace SolarNX;

/// <summary>Minimal file logger for diagnosing ffmpeg/child-process output during development.</summary>
internal static class Logger
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "SolarNX.log");

    // Started afresh once per process start, not appended forever, so the file only ever reflects the
    // build that's actually running right now. The previous run's stays as SolarNX.prev.log.
    private static bool _truncatedThisRun;

    // Why the queue exists: Log() used to do its file I/O synchronously on the CALLING thread under
    // one global lock (File.AppendAllText per line), which put a real disk/syscall round trip
    // inside every log call - including from the realtime paths this app logs the most from (audio
    // capture running at MMCSS "Pro Audio" priority, ffmpeg's stderr progress reader, the ~120Hz
    // HID read loop). Log() now only formats and enqueues (ConcurrentQueue - no lock on the hot
    // path), and one background task drains the queue into the file.
    private static readonly ConcurrentQueue<string> _queue = new();

    // Serialize the drain itself (background task + FlushSync): the file write and the
    // truncate-once flag are only ever touched under this lock. The HOT path (Log) never takes it.
    private static readonly object _drainLock = new();

    private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(250);

    // 0/1 flag: the drain loop is started exactly once, by the first Log call (lazy - nothing in
    // the app logs before then, so there is no point keeping a thread alive beforehand).
    private static int _drainLoopStarted;

    public static void Log(string category, string message)
    {
        // Never throws, ever - the old contract. Formatting itself is inside the try: a custom
        // ToString() in an interpolated message must not take the caller down.
        try
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
            _queue.Enqueue(line);
            StartDrainLoop();
        }
        catch { /* best-effort logging only */ }
    }

    /// <summary>Drains whatever is queued into the file right now, synchronously. Best-effort with
    /// a timeout: if the background drain holds the file lock for longer than <paramref name="timeoutMs"/>,
    /// the flush is simply skipped - that task will get to the lines anyway. Called at shutdown so
    /// the last lines before exit aren't lost to the 250ms drain cadence.</summary>
    public static void FlushSync(int timeoutMs = 500)
    {
        try
        {
            var lockTaken = false;
            try
            {
                Monitor.TryEnter(_drainLock, timeoutMs, ref lockTaken);
                if (!lockTaken || _queue.IsEmpty) return;
                DrainLocked();
            }
            finally
            {
                if (lockTaken) Monitor.Exit(_drainLock);
            }
        }
        catch { /* best-effort logging only */ }
    }

    private static void StartDrainLoop()
    {
        if (Interlocked.Exchange(ref _drainLoopStarted, 1) != 0) return;
        _ = Task.Run(DrainLoopAsync);
    }

    // Runs for the process's lifetime; every piece of per-iteration work is guarded so a single
    // failed write can never end the loop (the queue would just grow until the next success).
    private static async Task DrainLoopAsync()
    {
        while (true)
        {
            await Task.Delay(DrainInterval).ConfigureAwait(false);
            try
            {
                if (_queue.IsEmpty) continue;
                lock (_drainLock)
                {
                    if (_queue.IsEmpty) continue; // FlushSync drained meanwhile
                    DrainLocked();
                }
            }
            catch { /* best-effort logging only - never stop draining */ }
        }
    }

    // Caller holds _drainLock and has already confirmed the queue is non-empty.
    private static void DrainLocked()
    {
        var batch = new StringBuilder();
        while (_queue.TryDequeue(out var line)) batch.AppendLine(line);
        if (batch.Length == 0) return;
        try
        {
            if (!_truncatedThisRun)
            {
                try
                {
                    if (File.Exists(LogPath))
                        File.Move(LogPath, Path.Combine(AppContext.BaseDirectory, "SolarNX.prev.log"), overwrite: true);
                }
                catch { /* held open elsewhere - the new log still starts */ }
                // First write of this process truncates - folded into the first batch write itself
                // (one syscall instead of a WriteAllText + AppendAllText pair).
                File.WriteAllText(LogPath, batch.ToString());
                _truncatedThisRun = true;
            }
            else
            {
                File.AppendAllText(LogPath, batch.ToString());
            }
        }
        catch { /* best-effort logging only - the lines are dropped, the caller is not bothered */ }
    }
}
