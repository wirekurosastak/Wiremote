using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using QRCoder;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Cli;

public static class Commands
{
    private const string Help = """
        Wiremote - control this PC from your phone

        Usage: wiremote [command] [options]

          serve                        Run the server (the default)
          pair                         Pair a phone or browser: shows a QR code and a link
          devices                      List paired devices
          devices revoke <device>      Remove a device; it is disconnected at once
          devices allow-shell <device> Let a device run any command it types
          devices deny-shell <device>  Take that permission away
          send [--to <device>] <file>...
                                       Offer files to a phone; kept for 24 hours, or until
                                       the server restarts
          status                       Show the address, fingerprint and connected devices
          version, help

        Options:
          --port <n>                   Port for serve (default 8765)
          --log-file <file>            Also write the server's log to a file
          --config-dir <dir>           Use another settings folder
          --data-dir <dir>             Use another data folder
        """;

    private sealed record Options(List<string> Args, AppPaths Paths, int? Port, string? To, string? LogFile);

    public static async Task<int> RunAsync(string[] args)
    {
        if (Parse(args, out string? error) is not { } o)
        {
            Console.Error.WriteLine($"{error}\nSee: wiremote help");
            return 2;
        }
        switch (o.Args.FirstOrDefault() ?? "serve")
        {
            case "serve" when o.Args.Count <= 1: return await ServeAsync(o);
            case "pair" when o.Args.Count == 1: return await PairAsync(o);
            case "devices": return await DevicesAsync(o);
            case "send" when o.Args.Count > 1: return await SendAsync(o);
            case "status" when o.Args.Count == 1: return await StatusAsync(o);
            case "version" or "--version": Console.WriteLine(WiremoteServer.Version); return 0;
            case "help" or "--help" or "-h": Console.WriteLine(Help); return 0;
            default:
                Console.Error.WriteLine("Unknown command.\nSee: wiremote help");
                return 2;
        }
    }

    private static Options? Parse(string[] args, out string? error)
    {
        error = null;
        string? config = null, data = null, to = null, log = null;
        int? port = null;
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--")
            {
                rest.AddRange(args[(i + 1)..]);
                break;
            }
            if (a is not ("--port" or "--config-dir" or "--data-dir" or "--to" or "--log-file"))
            {
                if (a.StartsWith("--") && a is not ("--help" or "--version"))
                {
                    error = $"Unknown option {a}.";
                    return null;
                }
                rest.Add(a);
                continue;
            }
            if (++i >= args.Length)
            {
                error = $"{a} needs a value.";
                return null;
            }
            switch (a)
            {
                case "--port":
                    if (!int.TryParse(args[i], out int p) || p is < 0 or > 65535)
                    {
                        error = "--port must be a port number.";
                        return null;
                    }
                    port = p;
                    break;
                case "--config-dir": config = args[i]; break;
                case "--data-dir": data = args[i]; break;
                case "--to": to = args[i]; break;
                case "--log-file": log = args[i]; break;
            }
        }
        return new Options(rest, AppPaths.Resolve(config, data), port, to, log);
    }

    private static async Task<int> ServeAsync(Options o)
    {
        var config = ServerConfig.Load(o.Paths.ConfigFile);
        if (o.Port is { } p) config.Port = p;
        if (o.LogFile != null) Log.UseFile(o.LogFile);
        return await RunServerAsync(config, o.Paths, NativePlatform.Create());
    }

    /// <summary>Runs until Ctrl+C or a stop signal. Also used by the test host, with other platform services.</summary>
    internal static async Task<int> RunServerAsync(ServerConfig config, AppPaths paths, PlatformServices platform)
    {
        paths.Create();
        FileStream instance;
        try { instance = new FileStream(paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Console.Error.WriteLine("Wiremote is already running.");
            return 1;
        }
        using var _ = instance;
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext c)
        {
            c.Cancel = true;
            stop.Cancel();
        }
        using var int_ = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

        await using var server = new WiremoteServer(config, paths, platform);
        await server.StartAsync();
        var control = ControlChannel.ServeAsync(server, paths, stop.Token);
        Log.Info("SERVER", $"Wiremote {WiremoteServer.Version} is running on port {server.Port}");
        foreach (var a in NetworkInfo.LocalAddresses()) Log.Info("SERVER", $"Address: https://{a}:{server.Port}/");
        if (server.Devices.All.Count == 0) Log.Info("SERVER", "No device is paired yet. Run: wiremote pair");
        try { await Task.Delay(Timeout.Infinite, stop.Token); }
        catch (OperationCanceledException) { }
        Log.Info("SERVER", "Stopping");
        await control;
        return 0;
    }

    /// <summary>Sends one request to the running server and passes each answer to <paramref name="onAnswer"/>.</summary>
    private static async Task<int> AskAsync(AppPaths paths, object request, Func<JsonElement, int?> onAnswer)
    {
        await using var pipe = ControlChannel.CreateClient(paths);
        try { await pipe.ConnectAsync(2000); }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            Console.Error.WriteLine("Wiremote is not running. Start it first: wiremote serve");
            return 1;
        }
        await pipe.WriteAsync(Wire.Encode(request));
        await pipe.WriteAsync("\n"u8.ToArray());
        await pipe.FlushAsync();
        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var answer = doc.RootElement;
            if (answer.TryGetProperty("error", out var e))
            {
                Console.Error.WriteLine($"Error: {e.GetString()}");
                return 1;
            }
            if (onAnswer(answer) is { } code) return code;
        }
        Console.Error.WriteLine("The server closed the connection.");
        return 1;
    }

    private static Task<int> PairAsync(Options o) => AskAsync(o.Paths, new { command = "pair" }, a =>
    {
        if (a.TryGetProperty("link", out var link))
        {
            Console.WriteLine();
            Console.WriteLine(QrCode(link.GetString()!));
            Console.WriteLine($"""
                Scan this in the Wiremote app, or open or paste this link:

                  {link.GetString()}

                A browser will warn about the certificate once. Its SHA-256 fingerprint must be:
                  {a.GetProperty("fingerprint").GetString()}

                The code works once, for {a.GetProperty("seconds").GetInt32() / 60} minutes. Press Ctrl+C to cancel.
                """);
            return null;
        }
        if (a.GetProperty("ok").GetBoolean())
        {
            Console.WriteLine($"\nPaired with \"{a.GetProperty("paired").GetString()}\".");
            return 0;
        }
        Console.WriteLine("\nNothing was paired. Run the command again for a new code.");
        return 1;
    });

    /// <summary>Two rows per line of text, always dark on light, so it scans in any terminal theme.</summary>
    internal static string QrCode(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.L);
        var m = data.ModuleMatrix;
        bool color = !Console.IsOutputRedirected;
        var sb = new StringBuilder();
        for (int y = 0; y < m.Count; y += 2)
        {
            if (color) sb.Append("\e[30;107m");
            for (int x = 0; x < m.Count; x++)
            {
                bool top = m[y][x], bottom = y + 1 < m.Count && m[y + 1][x];
                sb.Append((top, bottom) switch { (true, true) => '█', (true, false) => '▀', (false, true) => '▄', _ => ' ' });
            }
            if (color) sb.Append("\e[0m");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static Task<int> DevicesAsync(Options o)
    {
        if (o.Args.Count == 3 && o.Args[1] is "revoke" or "allow-shell" or "deny-shell")
        {
            string action = o.Args[1];
            return AskAsync(o.Paths, new { command = action, device = o.Args[2] }, a =>
            {
                string name = a.GetProperty("name").GetString()!;
                Console.WriteLine(action switch
                {
                    "revoke" => $"Removed \"{name}\".",
                    "allow-shell" => $"\"{name}\" can now run any command as your user.",
                    _ => $"\"{name}\" can no longer run free-form commands.",
                });
                return 0;
            });
        }
        if (o.Args.Count != 1)
        {
            Console.Error.WriteLine("Usage: wiremote devices [revoke|allow-shell|deny-shell <device>]");
            return Task.FromResult(2);
        }
        return AskAsync(o.Paths, new { command = "devices" }, a =>
        {
            var devices = a.GetProperty("devices").EnumerateArray().ToList();
            if (devices.Count == 0) Console.WriteLine("No device is paired. Run: wiremote pair");
            foreach (var d in devices)
            {
                string seen = d.GetProperty("online").GetBoolean() ? "connected now"
                    : d.TryGetProperty("lastSeen", out var l) ? $"last seen {l.GetDateTimeOffset().ToLocalTime():yyyy-MM-dd HH:mm}" : "never connected";
                Console.WriteLine($"{d.GetProperty("id").GetString()}  {d.GetProperty("name").GetString()}  ({seen}){(d.GetProperty("allowShell").GetBoolean() ? "  [free-form commands on]" : "")}");
            }
            return 0;
        });
    }

    private static async Task<int> SendAsync(Options o)
    {
        int result = 0;
        foreach (var path in o.Args.Skip(1))
        {
            int code = await AskAsync(o.Paths, new { command = "send", path = Path.GetFullPath(path), device = o.To ?? "" }, a =>
            {
                Console.WriteLine($"Offered {a.GetProperty("name").GetString()} to \"{a.GetProperty("device").GetString()}\"" +
                    (a.GetProperty("online").GetBoolean() ? "." : ". It is not connected; the offer is kept for 24 hours."));
                return 0;
            });
            if (code != 0) result = code;
        }
        return result;
    }

    private static Task<int> StatusAsync(Options o) => AskAsync(o.Paths, new { command = "status" }, a =>
    {
        Console.WriteLine($"Wiremote {a.GetProperty("version").GetString()} on \"{a.GetProperty("name").GetString()}\"");
        foreach (var address in a.GetProperty("addresses").EnumerateArray())
            Console.WriteLine($"Address:     https://{address.GetString()}:{a.GetProperty("port").GetInt32()}/");
        Console.WriteLine($"Fingerprint: {a.GetProperty("fingerprint").GetString()}");
        var online = a.GetProperty("online").EnumerateArray().Select(x => x.GetString()).ToList();
        Console.WriteLine($"Connected:   {(online.Count == 0 ? "nobody" : string.Join(", ", online))}");
        return 0;
    });
}
