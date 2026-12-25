namespace Wiremote.Platform;

/// <summary>Names of the keys a phone may press. Anything else is rejected.</summary>
public static class Keys
{
    public static readonly IReadOnlySet<string> Modifiers = new HashSet<string> { "ctrl", "alt", "shift", "super" };

    public static readonly IReadOnlySet<string> All = Build();

    private static HashSet<string> Build()
    {
        var keys = new HashSet<string>
        {
            "enter", "backspace", "escape", "tab", "space", "delete", "insert", "home", "end", "page_up", "page_down",
            "left", "right", "up", "down", "menu", "print_screen",
            "media_play_pause", "media_next", "media_previous",
        };
        keys.UnionWith(Modifiers);
        for (int i = 1; i <= 12; i++) keys.Add($"f{i}");
        for (char c = 'a'; c <= 'z'; c++) keys.Add(c.ToString());
        for (char c = '0'; c <= '9'; c++) keys.Add(c.ToString());
        return keys;
    }
}
