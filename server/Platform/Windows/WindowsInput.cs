using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>Mouse and keyboard through SendInput. Windows blocks it for windows that run as administrator.</summary>
internal sealed class WindowsInput : IInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int Dx, Dy; public uint Data, Flags, Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyData { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Explicit)]
    private struct Data { [FieldOffset(0)] public MouseData Mouse; [FieldOffset(0)] public KeyData Key; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public Data Data; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    private const uint Move = 0x0001, Wheel = 0x0800, Extended = 0x0001, KeyUp = 0x0002, Unicode = 0x0004;

    /// <summary>Virtual key codes. The second value marks keys that share a code with the number pad.</summary>
    private static readonly Dictionary<string, (ushort Vk, bool Extended)> KeyCodes = new()
    {
        ["enter"] = (0x0D, false), ["backspace"] = (0x08, false), ["escape"] = (0x1B, false), ["tab"] = (0x09, false), ["space"] = (0x20, false),
        ["delete"] = (0x2E, true), ["insert"] = (0x2D, true), ["home"] = (0x24, true), ["end"] = (0x23, true),
        ["page_up"] = (0x21, true), ["page_down"] = (0x22, true), ["left"] = (0x25, true), ["right"] = (0x27, true),
        ["up"] = (0x26, true), ["down"] = (0x28, true), ["menu"] = (0x5D, true), ["print_screen"] = (0x2C, true),
        ["ctrl"] = (0xA2, false), ["shift"] = (0xA0, false), ["alt"] = (0xA4, false), ["super"] = (0x5B, true),
        ["media_play_pause"] = (0xB3, true), ["media_next"] = (0xB0, true), ["media_previous"] = (0xB1, true),
    };

    private static void Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    private static Input Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) =>
        new() { Type = 0, Data = new Data { Mouse = new MouseData { Dx = dx, Dy = dy, Data = (uint)data, Flags = flags } } };

    private static Input Key(ushort vk, ushort scan, uint flags) =>
        new() { Type = 1, Data = new Data { Key = new KeyData { Vk = vk, Scan = scan, Flags = flags } } };

    public void MoveMouse(int dx, int dy) => Send(Mouse(Move, dx, dy));
    public void Scroll(int delta) => Send(Mouse(Wheel, data: delta));

    public void SetButton(MouseButton button, bool down) => Send(Mouse(button switch
    {
        MouseButton.Right => down ? 0x0008u : 0x0010u,
        MouseButton.Middle => down ? 0x0020u : 0x0040u,
        _ => down ? 0x0002u : 0x0004u,
    }));

    internal static (ushort Vk, bool Extended) Lookup(string key)
    {
        if (KeyCodes.TryGetValue(key, out var code)) return code;
        // Letters and digits have the code of their upper-case character; F1 is 0x70.
        return key.Length == 1 ? (char.ToUpperInvariant(key[0]), false) : ((ushort)(0x6F + int.Parse(key[1..])), false);
    }

    public void SetKey(string key, bool down)
    {
        var (vk, extended) = Lookup(key);
        Send(Key(vk, 0, (extended ? Extended : 0) | (down ? 0 : KeyUp)));
    }

    public int TypeText(string text)
    {
        // Control characters are not text; Enter and Tab have their own keys.
        int skipped = text.Count(char.IsControl);
        Send([.. text.Where(c => !char.IsControl(c)).SelectMany(c => new[] { Key(0, c, Unicode), Key(0, c, Unicode | KeyUp) })]);
        return skipped;
    }

    public void Dispose() { }
}
