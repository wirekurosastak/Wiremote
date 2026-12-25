using System.Net.Sockets;
using Wiremote.Platform;

namespace Wiremote.Tests;

/// <summary>Real answers of the Linux tools, shortened.</summary>
public sealed class LinuxParsingTests
{
    private const string Kscreen = """
        {"outputs":[
         {"name":"HDMI-A-1","connected":true,"enabled":false,"priority":3,"brightness":1,"size":{"height":2160,"width":3840},"scale":2.75,"pos":{"x":0,"y":0}},
         {"name":"DP-3","connected":true,"enabled":true,"priority":1,"brightness":0.6079,"size":{"height":1080,"width":1920},"scale":1,"pos":{"x":1397,"y":-294}},
         {"name":"DP-1","connected":true,"enabled":true,"priority":2,"brightness":0.503,"size":{"height":1440,"width":2560},"scale":1.25,"pos":{"x":3317,"y":-294}},
         {"name":"DP-2","connected":false,"enabled":false,"priority":0}]}
        """;

    [Fact]
    public void Only_a_listening_socket_is_ready()
    {
        string path = Path.Combine(Path.GetTempPath(), $"wm-{Guid.NewGuid():N}");
        Assert.False(LinuxSession.Accepts(path));
        try
        {
            using (var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                server.Bind(new UnixDomainSocketEndPoint(path));
                Assert.False(LinuxSession.Accepts(path));
                server.Listen(1);
                Assert.True(LinuxSession.Accepts(path));
            }
            File.WriteAllText(path, "");
            Assert.False(LinuxSession.Accepts(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Kscreen_monitors()
    {
        var d = LinuxDisplays.ParseKscreen(Kscreen);
        Assert.Equal(["HDMI-A-1", "DP-3", "DP-1"], d.Select(x => x.Id));
        Assert.True(d[1].IsPrimary && d[1].IsActive);
        Assert.False(d[0].IsActive);
        Assert.Equal((2048, 1152, "DP-1 (2560x1440)"), (d[2].Width, d[2].Height, d[2].Name));
        Assert.Equal([("DP-3", 0), ("DP-1", 1920)], LinuxDisplays.Arrange(d.Where(x => x.IsActive), "extend"));
        Assert.Equal([("DP-3", 0), ("DP-1", 0)], LinuxDisplays.Arrange(d.Where(x => x.IsActive), "clone"));
        Assert.Empty(LinuxDisplays.ParseKscreen("garbage"));
    }

    [Fact]
    public void Kscreen_brightness_is_a_fraction()
    {
        Assert.Equal(("DP-3", 61), LinuxBrightness.ParseKscreen(Kscreen, null));
        Assert.Equal(("DP-1", 50), LinuxBrightness.ParseKscreen(Kscreen, "DP-1"));
        Assert.Null(LinuxBrightness.ParseKscreen("", null));
    }

    [Fact]
    public void Xrandr_monitors()
    {
        var d = LinuxDisplays.ParseXrandr("""
            Screen 0: minimum 320 x 200, current 4480 x 1440, maximum 16384 x 16384
            DP-1 connected primary 2560x1440+0+0 (normal left inverted right x axis y axis) 597mm x 336mm
               2560x1440     59.95*+
            HDMI-1 connected 1920x1080+2560+0 (normal left inverted right x axis y axis) 527mm x 296mm
            DP-2 connected (normal left inverted right x axis y axis)
            DP-3 disconnected (normal left inverted right x axis y axis)
            """);
        Assert.Equal(["DP-1", "HDMI-1", "DP-2"], d.Select(x => x.Id));
        Assert.True(d[0].IsPrimary && !d[1].IsPrimary);
        Assert.Equal((2560, 1920, 1080), (d[1].X, d[1].Width, d[1].Height));
        Assert.False(d[2].IsActive);
    }

    private const string SinkInputs = """
        Sink Input #81
        	Driver: PipeWire
        	Corked: yes
        	Mute: no
        	Volume: front-left: 65536 / 100% / 0.00 dB,   front-right: 65536 / 100% / 0.00 dB
        	Properties:
        		application.name = "Firefox"
        		media.name = "Paused \"video\""
        Sink Input #90
        	Corked: no
        	Mute: yes
        	Volume: front-left: 26214 /  40% / -23.88 dB
        	Properties:
        		application.name = "mpv"
        		media.name = "/home/x/Song.flac"
        """;

    [Fact]
    public void Pactl_streams()
    {
        Assert.Equal([new AudioSession(81, "Firefox", 100, false), new AudioSession(90, "mpv", 40, true)], LinuxAudio.ParseSessions(SinkInputs));
        Assert.Equal(new NowPlaying("Song", "mpv", true, null), LinuxMedia.FromStreams(SinkInputs));
        Assert.Null(LinuxMedia.FromStreams(""));
    }

    [Fact]
    public void Mpris_metadata()
    {
        const string meta = """v a{sv} 4 "mpris:trackid" o "/t/1" "xesam:title" s "Say \"hi\" \303\241 😀" "xesam:artist" as 2 "A, B" "C" "mpris:artUrl" s "file:///tmp/a.png" """;
        Assert.Equal("Say \"hi\" á 😀", LinuxMedia.MetaText(meta, "xesam:title"));
        Assert.Equal("A, B, C", LinuxMedia.MetaList(meta, "xesam:artist"));
        Assert.Equal("file:///tmp/a.png", LinuxMedia.MetaText(meta, "mpris:artUrl"));
        Assert.Equal("", LinuxMedia.MetaText(meta, "xesam:album"));
    }

    [Fact]
    public void Only_images_are_served_as_cover()
    {
        Assert.Equal("image/png", LinuxMedia.ImageType([0x89, 0x50, 0x4E, 0x47, 0]));
        Assert.Equal("image/jpeg", LinuxMedia.ImageType([0xFF, 0xD8, 0xFF, 0]));
        Assert.Null(LinuxMedia.ImageType("root:x:0:0"u8));
    }
}
