using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace SolarNX.Session;

/// <summary>Writes the Switch's forwarded client log (<see cref="ControlWire.ClientMessage.Log"/>) to
/// logs\switch-YYYY-MM-DD.log next to SolarNX.log. The callers only enqueue; one background task owns
/// the file and everything else here.</summary>
internal sealed class SwitchLog
{
    private const long MaxFileBytes = 20 * 1024 * 1024; // then it becomes .1.log, replacing the older one

    // A sequence number this far behind is a restarted Switch app, not a late datagram.
    private const uint LateWindow = 64;

    // (null, "") = a new session: the separator goes before the next chunk.
    private readonly Channel<(byte[]? Payload, string Device)> _queue =
        Channel.CreateBounded<(byte[]?, string)>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });

    private bool _separatorDue = true;
    private string _device = "";
    private uint? _nextSeq;
    private bool _atLineStart = true;

    public SwitchLog() => _ = Task.Run(WriteLoopAsync);

    public void NewSession() => _queue.Writer.TryWrite((null, ""));

    /// <param name="payload">u32 chunk sequence, then raw UTF-8 log bytes (lines may be split).</param>
    public void Write(byte[] payload, string device)
    {
        if (payload.Length > 4) _queue.Writer.TryWrite((payload, device));
    }

    private async Task WriteLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            try
            {
                using var file = Open();
                while (_queue.Reader.TryRead(out var item)) Append(file, item.Payload, item.Device);
            }
            catch (Exception ex)
            {
                Logger.Log("SwitchLog", $"write failed: {ex.Message}");
                await Task.Delay(5000).ConfigureAwait(false);
            }
        }
    }

    private static FileStream Open()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "logs");
        try { Directory.CreateDirectory(directory); }
        catch { directory = AppContext.BaseDirectory; } // where SolarNX.log goes

        var name = $"switch-{DateTime.Now:yyyy-MM-dd}";
        var path = Path.Combine(directory, name + ".log");
        if (File.Exists(path) && new FileInfo(path).Length >= MaxFileBytes)
            File.Move(path, Path.Combine(directory, name + ".1.log"), overwrite: true);
        return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    private void Append(FileStream file, byte[]? payload, string device)
    {
        if (payload is null)
        {
            _separatorDue = true;
            return;
        }

        var seq = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        // Chunk 0 is a freshly started app: no gap to report against the previous run.
        if (seq == 0 || device != _device || (_nextSeq is { } n && seq < n && n - seq > LateWindow)) _nextSeq = null;

        if (_separatorDue || device != _device)
        {
            WriteLine(file, $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} session, Switch {device} =====");
            _separatorDue = false;
            _device = device;
        }
        if (_nextSeq is { } expected && seq > expected) WriteLine(file, $"[gap: {seq - expected} chunks lost]");
        if (_nextSeq is null || seq >= _nextSeq) _nextSeq = seq + 1;

        file.Write(payload, 4, payload.Length - 4);
        _atLineStart = payload[^1] == (byte)'\n';
    }

    private void WriteLine(FileStream file, string text)
    {
        file.Write(Encoding.UTF8.GetBytes((_atLineStart ? "" : "\n") + text + "\n"));
        _atLineStart = true;
    }
}
