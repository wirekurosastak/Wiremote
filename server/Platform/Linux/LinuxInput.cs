namespace Wiremote.Platform;

/// <summary>Mouse and keyboard: KDE's input protocol where it exists, XTest everywhere else.</summary>
internal sealed class LinuxInput : IInput
{
    /// <summary>Name, X keysym, Linux key code.</summary>
    private static readonly Dictionary<string, (uint Keysym, uint Evdev)> KeyCodes = new()
    {
        ["enter"] = (0xFF0D, 28), ["backspace"] = (0xFF08, 14), ["escape"] = (0xFF1B, 1), ["tab"] = (0xFF09, 15), ["space"] = (0x20, 57),
        ["delete"] = (0xFFFF, 111), ["insert"] = (0xFF63, 110), ["home"] = (0xFF50, 102), ["end"] = (0xFF57, 107),
        ["page_up"] = (0xFF55, 104), ["page_down"] = (0xFF56, 109), ["left"] = (0xFF51, 105), ["right"] = (0xFF53, 106),
        ["up"] = (0xFF52, 103), ["down"] = (0xFF54, 108), ["menu"] = (0xFF67, 127), ["print_screen"] = (0xFF61, 99),
        ["ctrl"] = (0xFFE3, 29), ["shift"] = (0xFFE1, 42), ["alt"] = (0xFFE9, 56), ["super"] = (0xFFEB, 125),
        ["media_play_pause"] = (0x1008FF14, 164), ["media_next"] = (0x1008FF17, 163), ["media_previous"] = (0x1008FF16, 165),
        ["f1"] = (0xFFBE, 59), ["f2"] = (0xFFBF, 60), ["f3"] = (0xFFC0, 61), ["f4"] = (0xFFC1, 62), ["f5"] = (0xFFC2, 63), ["f6"] = (0xFFC3, 64),
        ["f7"] = (0xFFC4, 65), ["f8"] = (0xFFC5, 66), ["f9"] = (0xFFC6, 67), ["f10"] = (0xFFC7, 68), ["f11"] = (0xFFC8, 87), ["f12"] = (0xFFC9, 88),
    };

    private const double UnitsPerNotch = 30;
    internal const int ModifierPauseMs = 20;

    private readonly Lock _gate = new();
    private readonly bool _allowKwin;
    private KwinInput? _kwin;
    private XTest? _x;
    private long _lastTry = long.MinValue / 2;
    private double _scroll;
    private WaylandKeymap? _layout;
    private long _layoutUsed;

    public LinuxInput() : this(true) { }
    internal LinuxInput(bool allowKwin) => _allowKwin = allowKwin;

    /// <summary>Test hook: which way input currently takes.</summary>
    internal string Backend
    {
        get { lock (_gate) return !Connect() ? "none" : _kwin != null ? "kwin" : "xtest"; }
    }

    private bool Connect()
    {
        if (_kwin is { IsAlive: false })
        {
            _kwin.Dispose();
            _kwin = null;
        }
        if (_x is { IsAlive: false }) _x = null;
        if (_kwin != null || _x != null) return true;
        if (Environment.TickCount64 - _lastTry < 2000) return false;
        _lastTry = Environment.TickCount64;
        if (_allowKwin && LinuxSession.WaylandSocket is { } path) _kwin = KwinInput.TryConnect(path);
        if (_kwin == null) _x = XTest.TryConnect();
        if (_kwin == null && _x == null)
        {
            Log.Warn("INPUT", "There is no display to send input to");
            return false;
        }
        Log.Info("INPUT", _kwin != null ? "Using KDE's input protocol" : "Using XTest");
        return true;
    }

    private void With(Action<KwinInput> kwin, Action<XTest> x)
    {
        lock (_gate)
        {
            if (!Connect()) return;
            try
            {
                if (_kwin != null) kwin(_kwin);
                else x(_x!);
            }
            catch (IOException) { } // the session ended; the next call reconnects
        }
    }

    public void MoveMouse(int dx, int dy) => With(k => k.Move(dx, dy), x => x.Move(dx, dy));

    public void Scroll(int delta) => With(k => k.Scroll(-delta * 15 / UnitsPerNotch), x =>
    {
        _scroll += delta / UnitsPerNotch;
        int notches = Math.Clamp((int)Math.Truncate(_scroll), -50, 50);
        _scroll -= Math.Truncate(_scroll);
        for (int i = 0; i < Math.Abs(notches); i++)
        {
            x.Button(notches > 0 ? 4u : 5u, true);
            x.Button(notches > 0 ? 4u : 5u, false);
        }
    });

    public void SetButton(MouseButton button, bool down) => With(
        k => k.Button(button switch { MouseButton.Right => 0x111, MouseButton.Middle => 0x112, _ => 0x110u }, down),
        x => x.Button(button switch { MouseButton.Right => 3, MouseButton.Middle => 2, _ => 1u }, down));

    public void SetKey(string key, bool down)
    {
        if (KeyCodes.TryGetValue(key, out var code)) With(k => k.Key(code.Evdev, down), x => x.Keysym(code.Keysym, down));
        // Letters and digits: by meaning, so Ctrl+Z is Z on every layout.
        else With(k => { if (Layout()?.TryGet(key[0], out var z) == true) k.Key(z.Evdev, down); }, x => x.Keysym(key[0], down));
    }

    /// <summary>Read again when typing resumes after a pause, because the user may switch layouts.</summary>
    private WaylandKeymap? Layout()
    {
        if (_layout == null || Environment.TickCount64 - _layoutUsed > 2000)
            _layout = LinuxSession.WaylandSocket is { } path ? WaylandKeymap.TryRead(path) : null;
        _layoutUsed = Environment.TickCount64;
        return _layout;
    }

    public int TypeText(string text)
    {
        int skipped = 0;
        With(k => skipped = TypeWithKwin(k, text), x => skipped = x.Type(text, canRemap: LinuxSession.WaylandSocket == null));
        return skipped;
    }

    private int TypeWithKwin(KwinInput k, string text)
    {
        const uint shift = 42, altGr = 100;
        var layout = Layout();
        int skipped = 0;
        bool shiftDown = false, altGrDown = false;
        void Hold(uint key, bool wanted, ref bool down)
        {
            if (wanted == down) return;
            // KDE hands modifiers to programs on another way than keys; without a pause they can overtake each other.
            Thread.Sleep(ModifierPauseMs);
            k.Key(key, wanted);
            Thread.Sleep(ModifierPauseMs);
            down = wanted;
        }
        foreach (var rune in text.EnumerateRunes())
        {
            if (layout == null || !layout.TryGet((uint)rune.Value, out var key))
            {
                skipped++;
                continue;
            }
            Hold(shift, key.Shift, ref shiftDown);
            Hold(altGr, key.AltGr, ref altGrDown);
            k.Key(key.Evdev, true);
            k.Key(key.Evdev, false);
        }
        Hold(shift, false, ref shiftDown);
        Hold(altGr, false, ref altGrDown);
        return skipped;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _kwin?.Dispose();
            _x?.Dispose();
            _kwin = null;
            _x = null;
        }
    }
}
