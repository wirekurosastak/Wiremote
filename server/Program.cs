using System.Text;
using Wiremote.Cli;

namespace Wiremote;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Starts a program inside a Windows job; see WindowsLauncher.
        if (args.Length > 1 && args[0] == Platform.NativePlatform.ShimArgument) return Platform.NativePlatform.RunShim(args[1..]);

        try { Console.OutputEncoding = new UTF8Encoding(false); } catch (IOException) { }
        try
        {
            return await Commands.RunAsync(args);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }
}
