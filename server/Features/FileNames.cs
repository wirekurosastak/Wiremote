using System.Globalization;
using System.Text;

namespace Wiremote.Features;

/// <summary>File names from other devices are hostile input.</summary>
public static class FileNames
{
    private const int MaxBytes = 200;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>A plain file name that is valid on Linux and Windows and cannot leave its folder.</summary>
    public static string Clean(string name)
    {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var sb = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            // Format characters include the ones that make "exe.jpg" out of "gpj.exe".
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar) continue;
            sb.Append("<>:\"|?*".Contains(rune.ToString()) ? "_" : rune.ToString());
        }
        name = sb.ToString().Trim().TrimEnd('.', ' ');
        // No hidden files.
        if (name.StartsWith('.')) name = "_" + name[1..];
        if (name.Length == 0) name = "file";
        if (Reserved.Contains(name.Split('.')[0].TrimEnd())) name = "_" + name;

        string ext = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(ext) > 32) ext = "";
        string stem = name[..(name.Length - ext.Length)];
        while (Encoding.UTF8.GetByteCount(stem) + Encoding.UTF8.GetByteCount(ext) > MaxBytes)
            stem = stem[..^(char.IsLowSurrogate(stem[^1]) && stem.Length > 1 ? 2 : 1)];
        return stem + ext;
    }

    /// <summary>Moves a finished file into place without ever replacing another one.</summary>
    public static string MoveWithoutOverwrite(string source, string dir, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 0; ; i++)
        {
            string target = Path.Combine(dir, i == 0 ? name : $"{stem} ({i}){ext}");
            if (Path.Exists(target)) continue;
            if (OperatingSystem.IsWindows())
            {
                // Windows itself refuses to replace the target here, in one step.
                try { File.Move(source, target, overwrite: false); }
                catch (IOException) when (Path.Exists(target) && File.Exists(source)) { continue; }
                return target;
            }
            // Elsewhere .NET only checks first and then renames, so two files arriving together could replace each
            // other. Creating the name is atomic: whoever creates it owns it.
            try { AppPaths.CreatePrivateFile(target).Dispose(); }
            catch (IOException) when (Path.Exists(target)) { continue; }
            try
            {
                File.Move(source, target, overwrite: true);
                return target;
            }
            catch
            {
                File.Delete(target);
                throw;
            }
        }
    }
}
