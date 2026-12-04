using System.Net.Sockets;
using System.Text;

namespace SolarNX.Update;

/// <summary>
/// Minimal FTP client for the console's own FTP server (port 5000, user/pass ftp/ftp): control
/// channel only, no data transfer. It exists for one job - applying a staged .nro while the Switch
/// app is closed (see SwitchUpdater.TryApplyOverFtpAsync): SIZE/DELE/RNFR/RNTO.
///
/// Every public method is best-effort: a console that is off, a refused login, a timeout or a
/// malformed reply is logged once (prefix "SwitchFtp") and reported as false/-1, never thrown at
/// the caller. Paths are sent verbatim (the Switch server expects /switch/SolarNX/...).
/// </summary>
public static class SwitchFtp
{
    private const int Port = 5000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>True when SIZE reports the file (213).</summary>
    public static async Task<bool> FileExistsAsync(string host, string path, CancellationToken ct)
        => await SizeAsync(host, path, ct) >= 0;

    /// <summary>The file's size, or -1 when it does not exist / cannot be queried.</summary>
    public static async Task<long> SizeAsync(string host, string path, CancellationToken ct)
    {
        var reply = await ExecuteAsync(host, "SIZE " + path, ct);
        if (reply is { Code: 213 })
        {
            var payload = FirstPayloadLine(reply.Value);
            if (long.TryParse(payload, out var size) && size >= 0)
            {
                Logger.Log("SwitchFtp", $"SIZE {path} -> {size} bytes");
                return size;
            }
        }

        var detail = reply is { } r ? r.Code.ToString() : "no reply";
        Logger.Log("SwitchFtp", $"SIZE {path} -> {detail}");
        return -1;
    }

    /// <summary>True when DELE succeeded (250).</summary>
    public static async Task<bool> DeleteAsync(string host, string path, CancellationToken ct)
    {
        var reply = await ExecuteAsync(host, "DELE " + path, ct);
        var ok = reply is { Code: 250 };
        var detail = ok ? "ok" : reply is { } r ? r.Code.ToString() : "no reply";
        Logger.Log("SwitchFtp", $"DELE {path} -> {detail}");
        return ok;
    }

    /// <summary>True when RNFR (350) and RNTO (250) both succeeded.</summary>
    public static async Task<bool> RenameAsync(string host, string from, string to, CancellationToken ct)
    {
        Session? session = null;
        try
        {
            session = await Session.OpenAsync(host, ct);
            if (session is null)
            {
                Logger.Log("SwitchFtp", $"RNFR {from}: cannot connect to {host}:{Port}");
                return false;
            }

            var rnfr = await session.CommandAsync("RNFR " + from, ct);
            if (rnfr.Code != 350)
            {
                Logger.Log("SwitchFtp", $"RNFR {from} -> {rnfr.Code}");
                return false;
            }

            var rnto = await session.CommandAsync("RNTO " + to, ct);
            var ok = rnto.Code == 250;
            Logger.Log("SwitchFtp", $"RNFR {from} -> RNTO {to}: {(ok ? "ok" : rnto.Code.ToString())}");
            return ok;
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchFtp", $"RNFR {from} -> RNTO {to}: {ex.Message}");
            return false;
        }
        finally
        {
            session?.Dispose();
        }
    }

    // One connect/login/command/disconnect cycle. Never throws; null means "no reply".
    private static async Task<Reply?> ExecuteAsync(string host, string command, CancellationToken ct)
    {
        Session? session = null;
        try
        {
            session = await Session.OpenAsync(host, ct);
            if (session is null)
            {
                Logger.Log("SwitchFtp", $"{Verb(command)}: cannot connect to {host}:{Port}");
                return null;
            }

            return await session.CommandAsync(command, ct);
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchFtp", $"{Verb(command)}: {ex.Message}");
            return null;
        }
        finally
        {
            session?.Dispose();
        }
    }

    private static string Verb(string command)
    {
        var space = command.IndexOf(' ');
        return space < 0 ? command : command[..space];
    }

    // The payload of a reply line ("213 12345" -> "12345"), ignoring the multi-line framing.
    private static string FirstPayloadLine(Reply reply)
    {
        var prefix = reply.Code + " ";
        foreach (var line in reply.Text.Split('\n'))
            if (line.StartsWith(prefix, StringComparison.Ordinal))
                return line[prefix.Length..].Trim();
        return "";
    }

    private readonly record struct Reply(int Code, string Text);

    private sealed class Session : IDisposable
    {
        private readonly TcpClient _client;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private Session(TcpClient client, StreamReader reader, StreamWriter writer)
        {
            _client = client;
            _reader = reader;
            _writer = writer;
        }

        public static async Task<Session?> OpenAsync(string host, CancellationToken ct)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                using (var timeout = LinkTimeout(ct))
                    await client.ConnectAsync(host, Port, timeout.Token);

                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                var session = new Session(client, reader, writer);

                var greeting = await session.ReadReplyAsync(ct);
                if (greeting.Code != 220) { session.Dispose(); return null; }

                var user = await session.CommandAsync("USER ftp", ct);
                if (user.Code == 331)
                {
                    var pass = await session.CommandAsync("PASS ftp", ct);
                    if (pass.Code is not (230 or 202)) { session.Dispose(); return null; }
                }
                else if (user.Code is not (230 or 202))
                {
                    session.Dispose();
                    return null;
                }

                return session;
            }
            catch
            {
                try { client.Dispose(); } catch { /* best-effort */ }
                return null;
            }
        }

        public async Task<Reply> CommandAsync(string command, CancellationToken ct)
        {
            using var timeout = LinkTimeout(ct);
            await _writer.WriteLineAsync(command.AsMemory(), timeout.Token);
            return await ReadReplyAsync(ct);
        }

        public async Task<Reply> ReadReplyAsync(CancellationToken ct)
        {
            using var timeout = LinkTimeout(ct);
            var first = await _reader.ReadLineAsync(timeout.Token);
            if (string.IsNullOrEmpty(first)) return new Reply(-1, "");
            if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), out var code))
                return new Reply(-1, first);

            var text = new StringBuilder(first);
            if (first.Length > 3 && first[3] == '-')
            {
                // Multi-line reply: "NNN-..." lines until the closing "NNN ..." line.
                var terminator = code + " ";
                while (true)
                {
                    var line = await _reader.ReadLineAsync(timeout.Token);
                    if (line is null) break;
                    text.Append('\n').Append(line);
                    if (line.StartsWith(terminator, StringComparison.Ordinal)) break;
                }
            }

            return new Reply(code, text.ToString());
        }

        public void Dispose()
        {
            try { _writer.Dispose(); } catch { /* best-effort */ }
            try { _reader.Dispose(); } catch { /* best-effort */ }
            try { _client.Dispose(); } catch { /* best-effort */ }
        }

        private static CancellationTokenSource LinkTimeout(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            return cts;
        }
    }
}
