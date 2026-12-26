using System.Text.Json;
using Wiremote.Cli;
using Wiremote.Platform;

namespace Wiremote.TestHost;

/// <summary>
/// The real server with a fake operating system, for the app's tests. Power and displays are always fake here.
/// Usage: Wiremote.TestHost --data-dir DIR [--port N] [--lan]
/// Prints "call ..." for everything the fake system was asked to do. Reads commands from standard input:
///   copy TEXT(json) | copy_image BASE64 | volume N | song TITLE
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // The CLI, so that tests can pair: Wiremote.TestHost cli pair --data-dir DIR
        if (args is ["cli", ..]) return await Wiremote.Program.Main(args[1..]);
        if (args.Length > 1 && args[0] == NativePlatform.ShimArgument) return NativePlatform.RunShim(args[1..]);

        // For tests of the launcher: shows how arguments arrive.
        if (args is ["show-args", ..])
        {
            foreach (var a in args[1..]) Console.WriteLine($"[{a}]");
            return 7;
        }

        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        string dir = Option("--data-dir") ?? throw new ArgumentException("--data-dir is missing");
        var paths = new AppPaths(dir, dir, dir);
        var config = ServerConfig.Load(paths.ConfigFile);
        config.Port = int.Parse(Option("--port") ?? "0");
        config.LoopbackOnly = !args.Contains("--lan");
        config.Discovery = false;
        config.FilesDir ??= Path.Combine(dir, "files");

        var fake = new FakePlatform();
        fake.Called += c => Console.WriteLine("call " + JsonSerializer.Serialize(c));
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is { } line)
            {
                var parts = line.Split(' ', 2);
                switch (parts[0])
                {
                    case "copy": fake.Copy(JsonSerializer.Deserialize<string>(parts[1])!); break;
                    case "copy_image": fake.CopyImage(Convert.FromBase64String(parts[1])); break;
                    case "volume": fake.ChangeVolumeOnPc(int.Parse(parts[1])); break;
                    case "song": fake.ChangeSong(parts[1]); break;
                }
            }
        });
        return await Commands.RunServerAsync(config, paths, fake.Services());
    }
}
