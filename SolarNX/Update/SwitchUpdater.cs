using SolarNX.Session;

namespace SolarNX.Update;

/// <summary>
/// Keeps the Switch app current from a drop-in folder next to the exe: update\SolarNX-Switch.nro
/// plus update\client-version.txt (one line - the version that NRO reports). A PING asks the Switch
/// what it runs; a mismatch pushes the NRO over <see cref="SwitchConsole"/> (UPDATE_BEGIN ..
/// UPDATE_END), after which the Switch restarts itself into the new build. Wi-Fi only - the
/// Internet-mode session has no 19004 listener.
///
/// A missing folder/file is the normal "nothing staged" case: no log, no network. Automatic calls
/// happen at start-up and on Arm (AppOrchestrator, gated by Config.AutoUpdateSwitch and once per
/// process); the tray's "Update Switch" calls <see cref="TryUpdateAsync"/> directly and ignores
/// that setting.
/// </summary>
public sealed class SwitchUpdater : IDisposable
{
    private const string UpdateFolder = "update";
    private const string NroFile = "SolarNX-Switch.nro";
    private const string VersionFile = "client-version.txt";

    // Where the Switch app keeps its own NRO. The .new file is the one staged over TCP while the
    // app runs; when it is closed, FTP applies it (SwitchFtp) - see TryApplyOverFtpAsync.
    private const string RemoteDir = "/switch/SolarNX";
    private const string RemoteNro = RemoteDir + "/SolarNX-Switch.nro";
    private const string RemoteNew = RemoteNro + ".new";
    private const string RemoteOld = RemoteNro + ".old";

    private readonly Config _config;
    private readonly SwitchConsole _console;
    private readonly Func<ConnectionMode> _effectiveMode;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private volatile bool _disposed;
    private string? _stagedTarget; // version currently staged on the Switch (already pushed, waiting for the app to close)
    private string? _stagedFrom;   // the Switch version that was running when it was staged

    public SwitchUpdater(Config config, SwitchConsole console, Func<ConnectionMode> effectiveMode)
    {
        _config = config;
        _console = console;
        _effectiveMode = effectiveMode;
    }

    /// <returns>True when the Switch was already up to date or was updated; false when there was
    /// nothing staged, the Switch could not be reached, or the push failed. Never throws.</returns>
    public async Task<bool> TryUpdateAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        if (string.IsNullOrWhiteSpace(_config.ClientIp) || _effectiveMode() != ConnectionMode.Wifi) return false;

        var folder = Path.Combine(AppContext.BaseDirectory, UpdateFolder);
        var nroPath = Path.Combine(folder, NroFile);
        var versionPath = Path.Combine(folder, VersionFile);
        if (!Directory.Exists(folder) || !File.Exists(nroPath) || !File.Exists(versionPath))
            return false; // drop-in folder not staged - nothing to do

        using var linked = LinkLifetime(ct);
        if (linked is null) return false;
        try
        {
            await _gate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            string target;
            try
            {
                target = FirstLine(await File.ReadAllTextAsync(versionPath, linked.Token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Log("SwitchUpdater", $"cannot read {versionPath}: {ex.Message}");
                return false;
            }
            if (target.Length == 0)
            {
                Logger.Log("SwitchUpdater", $"{versionPath} is empty - update skipped");
                return false;
            }

            var info = await _console.PingAsync(linked.Token);
            if (info is null)
            {
                // The app is closed (or the console is unreachable over 19004): a .new staged on
                // the Switch can still be applied over FTP, which takes effect on the next launch.
                // If nothing was staged there, keep the old single "skipped" line.
                if (await TryApplyOverFtpAsync(nroPath, linked.Token))
                {
                    _stagedTarget = null;
                    _stagedFrom = null;
                    return true;
                }
                Logger.Log("SwitchUpdater", "Switch is not reachable - update skipped");
                return false;
            }
            if (string.Equals(info.Version, target, StringComparison.Ordinal))
            {
                _stagedTarget = null;
                _stagedFrom = null;
                Logger.Log("SwitchUpdater", $"Switch is up to date ({target})");
                return true;
            }
            if (string.Equals(_stagedTarget, target, StringComparison.Ordinal)
                && string.Equals(_stagedFrom, info.Version, StringComparison.Ordinal))
            {
                Logger.Log("SwitchUpdater", $"Switch {info.Version} already has {target} staged - waiting for it to be applied");
                return true;
            }

            Logger.Log("SwitchUpdater", $"updating Switch {info.Version} -> {target}");
            var updated = await _console.PushUpdateAsync(nroPath, progress: null, linked.Token);
            if (updated)
            {
                _stagedTarget = target;
                _stagedFrom = info.Version;
                Logger.Log("SwitchUpdater", $"updated Switch to {target}");
            }
            else Logger.Log("SwitchUpdater", $"update to {target} failed");
            return updated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Log("SwitchUpdater", $"update failed: {ex.Message}");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    // The app is closed, so the TCP update channel (19004) is gone - apply a .new staged on the
    // console over its FTP server instead. Two renames keep the canonical name from ever being
    // missing for long, and a failed second rename rolls the previous build back. Best-effort:
    // SwitchFtp never throws; a missing .new returns false, and a mismatched one is also deleted.
    // Only called from TryUpdateAsync, under _gate.
    private async Task<bool> TryApplyOverFtpAsync(string localNroPath, CancellationToken ct)
    {
        var host = _config.ClientIp;
        if (!await SwitchFtp.FileExistsAsync(host, RemoteNew, ct)) return false; // nothing staged on the Switch
        var staged = await SwitchFtp.SizeAsync(host, RemoteNew, ct);
        long local = new FileInfo(localNroPath).Length;
        if (staged < 0) return false; // SIZE failed - says nothing about the file, so leave it
        if (staged != local)
        {
            // A partial upload never completes by itself - seen live, it was "skipped" forever.
            // Forgetting what was staged lets the next run with the app open push it again.
            Logger.Log("SwitchUpdater", $"stale/partial staged update on the Switch ({staged} bytes, expected {local}) - deleting it");
            await SwitchFtp.DeleteAsync(host, RemoteNew, ct);
            _stagedTarget = null;
            _stagedFrom = null;
            return false;
        }
        // Keep the previous build as .old; two renames so the canonical name is never missing for long.
        await SwitchFtp.DeleteAsync(host, RemoteOld, ct);
        await SwitchFtp.RenameAsync(host, RemoteNro, RemoteOld, ct);
        if (!await SwitchFtp.RenameAsync(host, RemoteNew, RemoteNro, ct))
        {
            Logger.Log("SwitchUpdater", "FTP apply failed: cannot rename the staged .nro into place");
            await SwitchFtp.RenameAsync(host, RemoteOld, RemoteNro, ct); // best effort rollback
            return false;
        }
        await SwitchFtp.DeleteAsync(host, RemoteOld, ct);
        Logger.Log("SwitchUpdater", "applied staged update over FTP (takes effect on the next launch)");
        return true;
    }

    // "One line" in practice, but tolerate a trailing newline / CRLF file without dragging the
    // second line into the version comparison.
    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var end = trimmed.IndexOfAny(['\r', '\n']);
        return (end < 0 ? trimmed : trimmed[..end]).Trim();
    }

    private CancellationTokenSource? LinkLifetime(CancellationToken ct)
    {
        try { return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token); }
        catch (ObjectDisposedException) { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { /* best-effort */ }
        try { _lifetime.Dispose(); } catch { /* best-effort */ }
        // _gate deliberately not disposed: an in-flight TryUpdateAsync may still release it.
    }
}
