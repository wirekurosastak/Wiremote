namespace Wiremote;

/// <summary>Console log. Never pass tokens, codes, clipboard content, typed text or command output to it.</summary>
public static class Log
{
    private static readonly Lock Gate = new();

    /// <summary>Test hook: receives every line that is logged.</summary>
    internal static event Action<string>? Written;

    public static void Info(string tag, string message) => Write(tag, message, ConsoleColor.Gray);
    public static void Warn(string tag, string message) => Write(tag, message, ConsoleColor.Yellow);
    public static void Error(string tag, string message) => Write(tag, message, ConsoleColor.Red);

    private const int MaxFileBytes = 1024 * 1024;
    private static StreamWriter? _file;

    /// <summary>Also writes to a file, for Windows, where the server has no visible console. Starts over at 1 MB.</summary>
    public static void UseFile(string path)
    {
        _file = new StreamWriter(AppPaths.CreatePrivateFile(path, FileMode.Append)) { AutoFlush = true };
    }

    private static void Write(string tag, string message, ConsoleColor color)
    {
        message = Clean(message);
        Written?.Invoke($"{tag} {message}");
        lock (Gate)
        {
            if (_file?.BaseStream.Length > MaxFileBytes) _file.BaseStream.SetLength(0);
            _file?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {tag,-10}{message}");
            if (Console.IsOutputRedirected)
            {
                Console.WriteLine($"{tag,-10}{message}");
                return;
            }
            Console.Write($"[{DateTime.Now:HH:mm:ss}] ");
            Console.ForegroundColor = color;
            Console.Write($"{tag,-10}");
            Console.ResetColor();
            Console.WriteLine(message);
        }
    }

    /// <summary>Device names and error texts can come from outside; keep them on one line.</summary>
    internal static string Clean(string s)
    {
        if (s.Length > 500) s = s[..500];
        return string.Create(s.Length, s, (span, src) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }
}
