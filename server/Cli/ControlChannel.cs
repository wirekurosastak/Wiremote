using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wiremote.Net;
using Wiremote.Protocol;

namespace Wiremote.Cli;

/// <summary>
/// The local channel between the CLI and the running server. The OS lets only the current user connect
/// (a Unix socket on Linux, a named pipe on Windows).
/// </summary>
public static class ControlChannel
{
    public static string PipeName(AppPaths paths)
    {
        if (!OperatingSystem.IsWindows())
        {
            string path = Path.Combine(paths.Data, "control.sock");
            // Socket paths are limited to about 100 bytes.
            if (Encoding.UTF8.GetByteCount(path) <= 100) return path;
            string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
            return Path.Combine(runtime, $"wiremote-{Key(paths)}.sock");
        }
        return $"wiremote-{Key(paths)}";
    }

    private static string Key(AppPaths paths) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(paths.Data)))[..16];

    public static NamedPipeClientStream CreateClient(AppPaths paths) =>
        new(".", PipeName(paths), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Serves CLI requests until stopped. Each connection carries one request and its answers.</summary>
    public static async Task ServeAsync(WiremoteServer server, AppPaths paths, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(PipeName(paths), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                // CurrentUserOnly already checks who connects; this keeps others from even trying.
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PipeName(paths), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await pipe.WaitForConnectionAsync(ct);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => HandleAsync(server, connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // E.g. another user tried to connect.
                Log.Warn("CONTROL", ex.Message);
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            }
            finally
            {
                if (pipe != null) await pipe.DisposeAsync();
            }
        }
    }

    private static async Task HandleAsync(WiremoteServer server, NamedPipeServerStream pipe, CancellationToken stopping)
    {
        await using var closing = pipe;
        using var reader = new StreamReader(pipe, leaveOpen: true);
        async Task Reply(object o)
        {
            await pipe.WriteAsync(Wire.Encode(o), stopping);
            await pipe.WriteAsync("\n"u8.ToArray(), stopping);
            await pipe.FlushAsync(stopping);
        }
        try
        {
            string? line = await reader.ReadLineAsync(stopping).AsTask().WaitAsync(TimeSpan.FromSeconds(5), stopping);
            if (line == null) return;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string Arg(string name) => root.TryGetProperty(name, out var p) ? p.GetString() ?? "" : "";
            try
            {
                switch (Arg("command"))
                {
                    case "status":
                        await Reply(new
                        {
                            ok = true, version = WiremoteServer.Version, name = server.Name, port = server.Port,
                            addresses = NetworkInfo.LocalAddresses().Select(a => a.ToString()),
                            fingerprint = server.Certificate.DisplayFingerprint,
                            online = server.Hub.All.Select(c => c.DeviceName),
                        });
                        break;
                    case "pair":
                        // Closing the CLI closes the window too.
                        using (var gone = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                        {
                            var (code, result) = server.Pairing.Open(gone.Token);
                            await Reply(new { ok = true, link = server.PairingLink(code), fingerprint = server.Certificate.DisplayFingerprint, seconds = (int)Security.PairingService.WindowLength.TotalSeconds });
                            _ = reader.ReadLineAsync(gone.Token).AsTask().ContinueWith(_ => { try { gone.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
                            var device = await result;
                            await Reply(new { ok = device != null, paired = device?.Name });
                        }
                        break;
                    case "devices":
                        await Reply(new
                        {
                            ok = true,
                            devices = server.Devices.All.Select(d => new
                            {
                                id = d.Id, name = d.Name, pairedAt = d.PairedAt, lastSeen = d.LastSeen, allowShell = d.AllowShell, online = server.Hub.IsOnline(d.Id),
                            }),
                        });
                        break;
                    case "revoke":
                        var revoked = FindDevice(server, Arg("device"));
                        server.Devices.Remove(revoked.Id);
                        Log.Info("DEVICES", $"Revoked \"{revoked.Name}\"");
                        await Reply(new { ok = true, name = revoked.Name });
                        break;
                    case "allow-shell" or "deny-shell":
                        bool allow = Arg("command") == "allow-shell";
                        var device2 = FindDevice(server, Arg("device"));
                        server.Devices.SetAllowShell(device2.Id, allow);
                        Log.Info("DEVICES", $"Free-form commands for \"{device2.Name}\": {(allow ? "on" : "off")}");
                        await Reply(new { ok = true, name = device2.Name });
                        break;
                    case "send":
                        var targets = Arg("device") is { Length: > 0 } to ? [FindDevice(server, to)] : server.Devices.All;
                        if (targets.Count == 0) throw RequestException.NotFound("no device is paired yet; run: wiremote pair");
                        if (targets.Count > 1 && server.Hub.All.Count == 1) targets = [server.Devices.Find(server.Hub.All.First().DeviceId)!];
                        if (targets.Count > 1) throw RequestException.Bad("several devices are paired; choose one with --to <device>");
                        var (name, size) = server.Files.OfferLocalFile(Arg("path"), targets[0].Id);
                        await Reply(new { ok = true, name, size, device = targets[0].Name, online = server.Hub.IsOnline(targets[0].Id) });
                        break;
                    default:
                        throw RequestException.Bad("unknown command");
                }
            }
            catch (RequestException ex)
            {
                await Reply(new { ok = false, error = ex.Message });
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or JsonException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>Finds a device by id, or by name when that is unambiguous.</summary>
    private static Security.Device FindDevice(WiremoteServer server, string key)
    {
        if (server.Devices.Find(key) is { } byId) return byId;
        var byName = server.Devices.All.Where(d => d.Name.Equals(key, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw RequestException.NotFound($"there is no device \"{key}\"; see: wiremote devices"),
            _ => throw RequestException.Bad($"several devices are called \"{key}\"; use the id from: wiremote devices"),
        };
    }
}
