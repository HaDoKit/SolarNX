using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SolarNX.Session;

/// <summary>What a PING/PONG exchange says about the Switch app.</summary>
public sealed record SwitchInfo(ushort ProtocolMajor, ushort ProtocolMinor, string Version, uint UptimeSeconds, uint FreeHeap);

/// <summary>The Switch's own streaming counters (STATS, 0x82).</summary>
public sealed record SwitchStats(
    uint Fps,
    uint AudioInflight,
    uint AudioDroppedLate,
    uint AudioDroppedBacklog,
    uint AudioConcealed,
    uint DriftDropped,
    uint VideoReconnects,
    uint AudioReconnects);

/// <summary>
/// The PC side of the Switch's management/update channel (TCP 19004), separate from the HID
/// session and the library channel: every call dials <see cref="Config.ClientIp"/>:19004, does one
/// short exchange and closes. Wi-Fi only - the Internet-mode session has no such listener.
///
/// Frame (both directions): u16 length (LE, the bytes after it: one type byte + payload), u8 type,
/// payload - payload at most <see cref="MaxPayload"/> bytes. Mirrored by the Switch app's control
/// channel; change both sides together. Every public method is best-effort: a Switch that is off,
/// a timeout or a protocol error is logged (PING failures throttled) and reported as null/false,
/// never thrown at the caller.
/// </summary>
public sealed class SwitchConsole : IDisposable
{
    public const int Port = 19004;
    public const int MaxPayload = 4096;

    // UPDATE_CHUNK's payload starts with the u32 offset, so the data has to stay inside the same
    // 4096-byte payload budget (4096 - 4 = 4092). The Switch's receive buffer is sized for
    // MaxPayload, so a larger payload would overrun it.
    private const int ChunkDataSize = MaxPayload - sizeof(uint);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TotalPushTimeout = TimeSpan.FromSeconds(60);

    // PING failures are the normal "Switch is off" case for the auto-updater: one line per interval,
    // with the suppressed repeats folded into the next line, instead of one per attempt.
    private static readonly TimeSpan PingErrorLogInterval = TimeSpan.FromSeconds(30);
    private readonly object _logLock = new();
    private DateTime _lastPingErrorLogUtc = DateTime.MinValue;
    private string? _lastPingError;
    private int _suppressedPingErrors;

    // A log tail is split into 4096-byte LOG frames; this caps how much of a broken/huge one we
    // assemble before giving up rather than growing the StringBuilder without bound.
    private const uint MaxLogBytes = 1u << 20;

    private readonly Config _config;
    private readonly CancellationTokenSource _lifetime = new();
    private volatile bool _disposed;

    private readonly Func<ConnectionMode> _effectiveMode;

    public SwitchConsole(Config config, Func<ConnectionMode> effectiveMode)
    {
        _config = config;
        _effectiveMode = effectiveMode;
    }

    private bool Ready => !_disposed && !string.IsNullOrWhiteSpace(_config.ClientIp) && _effectiveMode() == ConnectionMode.Wifi;

    private enum HostType : byte
    {
        Ping = 0x01,
        Stats = 0x02,
        LogTail = 0x03,
        LogClear = 0x04,
        UpdateBegin = 0x05,
        UpdateChunk = 0x06,
        UpdateEnd = 0x07,
        Restart = 0x08,
        GetVersion = 0x09,
    }

    private enum SwitchType : byte
    {
        Pong = 0x81,
        Stats = 0x82,
        Log = 0x83,
        Ok = 0x84,
        Error = 0x85,
        Version = 0x86,
    }

    /// <summary>PING -> PONG: the Switch's protocol, app version, uptime and free heap. Null when
    /// the Switch is not reachable or answered with something else.</summary>
    public async Task<SwitchInfo?> PingAsync(CancellationToken ct = default)
    {
        if (!Ready) return null;
        using var op = LinkLifetime(ct);
        if (op is null) return null;
        try
        {
            using var client = await ConnectAsync(op.Token);
            var stream = client.GetStream();
            await WriteAsync(stream, HostType.Ping, ReadOnlyMemory<byte>.Empty, op.Token);
            var (type, payload) = await ReadMessageAsync(stream, ReplyTimeout, op.Token);
            if (type == (byte)SwitchType.Error)
            {
                LogError(payload);
                return null;
            }
            if (type != (byte)SwitchType.Pong)
                throw new InvalidDataException($"expected PONG, got 0x{type:X2}");
            if (payload.Length < 36)
                throw new InvalidDataException($"PONG is {payload.Length} bytes, expected 36");

            var info = new SwitchInfo(
                BinaryPrimitives.ReadUInt16LittleEndian(payload),
                BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2)),
                ReadVersion(payload.AsSpan(4, 24)),
                BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(28)),
                BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(32)));
            ResetPingErrorThrottle();
            return info;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogPingError(ex);
            return null;
        }
    }

    /// <summary>STATS: the Switch's fps/audio/video counters. Null when it did not answer.</summary>
    public async Task<SwitchStats?> StatsAsync(CancellationToken ct = default)
    {
        if (!Ready) return null;
        using var op = LinkLifetime(ct);
        if (op is null) return null;
        try
        {
            using var client = await ConnectAsync(op.Token);
            var stream = client.GetStream();
            await WriteAsync(stream, HostType.Stats, ReadOnlyMemory<byte>.Empty, op.Token);
            var (type, payload) = await ReadMessageAsync(stream, ReplyTimeout, op.Token);
            if (type == (byte)SwitchType.Error)
            {
                LogError(payload);
                return null;
            }
            if (type != (byte)SwitchType.Stats)
                throw new InvalidDataException($"expected STATS, got 0x{type:X2}");
            if (payload.Length < 32)
                throw new InvalidDataException($"STATS is {payload.Length} bytes, expected 32");

            return new SwitchStats(
                ReadU32(payload, 0), ReadU32(payload, 4), ReadU32(payload, 8), ReadU32(payload, 12),
                ReadU32(payload, 16), ReadU32(payload, 20), ReadU32(payload, 24), ReadU32(payload, 28));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchConsole", $"stats failed: {Describe(ex)}");
            return null;
        }
    }

    /// <summary>LOGTAIL: the last <paramref name="lines"/> log lines (UTF-8). Null when it did not
    /// answer. A reply larger than one frame arrives as several LOG frames and is assembled here.</summary>
    public async Task<string?> LogTailAsync(int lines, CancellationToken ct = default)
    {
        if (!Ready) return null;
        using var op = LinkLifetime(ct);
        if (op is null) return null;
        try
        {
            using var client = await ConnectAsync(op.Token);
            var stream = client.GetStream();
            var request = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(request, (ushort)Math.Clamp(lines, 0, ushort.MaxValue));
            await WriteAsync(stream, HostType.LogTail, request, op.Token);

            var text = new StringBuilder();
            uint received = 0;
            uint total = 0;
            while (true)
            {
                var (type, payload) = await ReadMessageAsync(stream, ReplyTimeout, op.Token);
                if (type == (byte)SwitchType.Error)
                {
                    LogError(payload);
                    return null;
                }
                if (type != (byte)SwitchType.Log)
                    throw new InvalidDataException($"expected LOG, got 0x{type:X2}");
                if (payload.Length < 4)
                    throw new InvalidDataException($"LOG is {payload.Length} bytes, expected at least 4");

                total = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                var chunk = payload.Length - 4;
                text.Append(Encoding.UTF8.GetString(payload, 4, chunk));
                received += (uint)chunk;
                if (total == 0 || received >= total || received >= MaxLogBytes) break;
            }
            if (total > received)
                Logger.Log("SwitchConsole", $"log tail truncated at {received} of {total} bytes");
            return text.ToString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchConsole", $"log tail failed: {Describe(ex)}");
            return null;
        }
    }

    /// <summary>RESTART: asks the Switch app to restart. The Switch may close the connection to
    /// reboot before acknowledging, so a missing reply is not treated as a failure.</summary>
    public async Task RestartAsync(CancellationToken ct = default)
    {
        if (!Ready) return;
        using var op = LinkLifetime(ct);
        if (op is null) return;
        try
        {
            using var client = await ConnectAsync(op.Token);
            var stream = client.GetStream();
            await WriteAsync(stream, HostType.Restart, ReadOnlyMemory<byte>.Empty, op.Token);
            Logger.Log("SwitchConsole", "restart requested");
            try
            {
                var (type, payload) = await ReadMessageAsync(stream, ReplyTimeout, op.Token);
                if (type == (byte)SwitchType.Error) LogError(payload);
                else if (type != (byte)SwitchType.Ok) Logger.Log("SwitchConsole", $"restart: unexpected reply 0x{type:X2}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
            {
                // Caller gave up - the request was already written.
            }
            catch (Exception ex)
            {
                // Rebooting before answering closes the socket - expected, not a failure.
                Logger.Log("SwitchConsole", $"restart: no acknowledgement ({Describe(ex)})");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            // Cancelled before the request went out.
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchConsole", $"restart failed: {Describe(ex)}");
        }
    }

    /// <summary>Pushes an NRO: UPDATE_BEGIN (size + SHA-256), UPDATE_CHUNK frames with an OK after
    /// each, then UPDATE_END and its OK. The Switch restarts itself into the new build afterwards.
    /// Returns false (after logging) on any timeout/rejection; never throws.</summary>
    public async Task<bool> PushUpdateAsync(string nroPath, IProgress<int>? progress, CancellationToken ct = default)
    {
        if (!Ready) return false;
        using var op = LinkLifetime(ct);
        if (op is null) return false;
        using var pushCts = CancellationTokenSource.CreateLinkedTokenSource(op.Token);
        pushCts.CancelAfter(TotalPushTimeout);
        var token = pushCts.Token;
        try
        {
            var data = await File.ReadAllBytesAsync(nroPath, token);
            if (data.LongLength > uint.MaxValue)
            {
                Logger.Log("SwitchConsole", $"update file is too large for u32 total_size: {data.LongLength} bytes");
                return false;
            }
            var hash = SHA256.HashData(data);

            using var client = await ConnectAsync(token);
            var stream = client.GetStream();

            var begin = new byte[4 + 32];
            BinaryPrimitives.WriteUInt32LittleEndian(begin, (uint)data.Length);
            hash.AsSpan().CopyTo(begin.AsSpan(4));
            await WriteAsync(stream, HostType.UpdateBegin, begin, token);
            var ack = await ReadAckAsync(stream, token);
            if (!ack.Ok)
            {
                Logger.Log("SwitchConsole", $"update begin rejected: {ack.Error}");
                return false;
            }

            var offset = 0;
            var nextLog = 10;
            while (offset < data.Length)
            {
                var count = Math.Min(ChunkDataSize, data.Length - offset);
                var chunk = new byte[4 + count];
                BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)offset);
                data.AsSpan(offset, count).CopyTo(chunk.AsSpan(4));
                await WriteAsync(stream, HostType.UpdateChunk, chunk, token);
                ack = await ReadAckAsync(stream, token);
                if (!ack.Ok)
                {
                    Logger.Log("SwitchConsole", $"update chunk at {offset} rejected: {ack.Error}");
                    return false;
                }
                offset += count;

                var percent = (int)(100L * offset / data.Length);
                progress?.Report(percent);
                if (percent >= nextLog)
                {
                    Logger.Log("SwitchConsole", $"update {percent}% ({offset}/{data.Length} bytes)");
                    while (nextLog <= percent) nextLog += 10;
                }
            }
            progress?.Report(100);

            await WriteAsync(stream, HostType.UpdateEnd, ReadOnlyMemory<byte>.Empty, token);
            ack = await ReadAckAsync(stream, token);
            if (!ack.Ok)
            {
                Logger.Log("SwitchConsole", $"update end rejected: {ack.Error}");
                return false;
            }

            Logger.Log("SwitchConsole", $"update sent: {data.Length} bytes, sha256 {Convert.ToHexString(hash)}");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            Logger.Log("SwitchConsole", $"update timed out after {TotalPushTimeout.TotalSeconds:0}s");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchConsole", $"update failed: {ex.Message}");
            return false;
        }
    }

    private static uint ReadU32(byte[] payload, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(offset));

    private static string ReadVersion(ReadOnlySpan<byte> wire)
    {
        var end = wire.IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(end < 0 ? wire : wire[..end]).Trim();
        return text.Length == 0 ? "?" : text;
    }

    private static string Describe(Exception ex) => ex is OperationCanceledException ? "timed out" : ex.Message;

    private static void LogError(byte[] payload)
    {
        var code = payload.Length > 0 ? payload[0] : (byte)0;
        var text = payload.Length > 1 ? Encoding.UTF8.GetString(payload, 1, payload.Length - 1) : "";
        Logger.Log("SwitchConsole", $"Switch ERROR {code}: {text}");
    }

    private void LogPingError(Exception ex)
    {
        var message = Describe(ex);
        int suppressed;
        lock (_logLock)
        {
            var now = DateTime.UtcNow;
            if (message == _lastPingError && now - _lastPingErrorLogUtc < PingErrorLogInterval)
            {
                _suppressedPingErrors++;
                return;
            }
            suppressed = _suppressedPingErrors;
            _suppressedPingErrors = 0;
            _lastPingError = message;
            _lastPingErrorLogUtc = now;
        }
        Logger.Log("SwitchConsole", suppressed > 0
            ? $"ping failed: {message} ({suppressed} more suppressed)"
            : $"ping failed: {message}");
    }

    private void ResetPingErrorThrottle()
    {
        lock (_logLock)
        {
            _lastPingError = null;
            _suppressedPingErrors = 0;
            _lastPingErrorLogUtc = DateTime.MinValue;
        }
    }

    private CancellationTokenSource? LinkLifetime(CancellationToken ct)
    {
        try { return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token); }
        catch (ObjectDisposedException) { return null; }
    }

    private async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(_config.ClientIp, Port, connectCts.Token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task WriteAsync(NetworkStream stream, HostType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, $"payload exceeds {MaxPayload}");

        var frame = new byte[3 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(1 + payload.Length));
        frame[2] = (byte)type;
        payload.Span.CopyTo(frame.AsSpan(3));

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(ReplyTimeout);
        await stream.WriteAsync(frame, writeCts.Token);
    }

    private static async Task<(byte Type, byte[] Payload)> ReadMessageAsync(NetworkStream stream, TimeSpan timeout, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(timeout);

        var header = new byte[2];
        await stream.ReadExactlyAsync(header, readCts.Token);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(header);
        if (length < 1 || length > 1 + MaxPayload)
            throw new InvalidDataException($"frame length {length} out of range");

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, readCts.Token);
        return (body[0], body[1..]);
    }

    private static async Task<(bool Ok, string? Error)> ReadAckAsync(NetworkStream stream, CancellationToken ct)
    {
        var (type, payload) = await ReadMessageAsync(stream, ReplyTimeout, ct);
        if (type == (byte)SwitchType.Ok)
        {
            if (payload.Length > 0 && payload[0] != 0)
                Logger.Log("SwitchConsole", $"Switch OK with code {payload[0]}");
            return (true, null);
        }
        if (type == (byte)SwitchType.Error)
        {
            var code = payload.Length > 0 ? payload[0] : (byte)0;
            var text = payload.Length > 1 ? Encoding.UTF8.GetString(payload, 1, payload.Length - 1) : "";
            return (false, $"ERROR {code}: {text}");
        }
        return (false, $"unexpected reply 0x{type:X2}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { /* best-effort */ }
        try { _lifetime.Dispose(); } catch { /* best-effort */ }
    }
}
