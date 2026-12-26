using Microsoft.Extensions.Time.Testing;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task A_new_connection_gets_the_whole_state()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        Assert.Equal(Wire.Version, c.Welcome.GetProperty("protocol").GetInt32());
        Assert.Equal("Test PC", c.Welcome.GetProperty("name").GetString());
        Assert.False(c.Welcome.GetProperty("features").GetProperty("commands").GetProperty("shell").GetBoolean());
        foreach (var type in new[] { "volume", "sessions", "devices", "displays", "brightness", "nowplaying", "timer", "commands", "runs" })
            await TestServer.Until(() => c.Received.Any(m => m.GetProperty("type").GetString() == type), () => $"no {type}");
        var np = c.Received.Single(m => m.GetProperty("type").GetString() == "nowplaying");
        using var art = await s.Http.SendAsync(s.Request(HttpMethod.Get, np.GetProperty("thumb").GetString()!, await s.PairAsync("Second")));
        Assert.Equal("image/png", art.Content.Headers.ContentType!.MediaType);
        Assert.Equal(s.Pc.Art!.Bytes, await art.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("12")]
    [InlineData("{}")]
    [InlineData("""{"type":5}""")]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"type":"set_volume"}""")]
    [InlineData("""{"type":"set_volume","value":"50"}""")]
    [InlineData("""{"type":"set_volume","value":101}""")]
    [InlineData("""{"type":"set_volume","value":-1}""")]
    [InlineData("""{"type":"set_volume","value":1.5}""")]
    [InlineData("""{"type":"set_volume","value":1e99}""")]
    [InlineData("""{"type":"mouse_move","dx":1e300,"dy":0}""")]
    [InlineData("""{"type":"mouse_move","dx":1}""")]
    [InlineData("""{"type":"mouse_down","button":"fourth"}""")]
    [InlineData("""{"type":"key_press","key":"rm"}""")]
    [InlineData("""{"type":"key_press","key":"a","mods":["hyper"]}""")]
    [InlineData("""{"type":"key_press","key":"a","mods":["ctrl","ctrl"]}""")]
    [InlineData("""{"type":"key_press","key":"a","mods":"ctrl"}""")]
    [InlineData("""{"type":"type_text","text":""}""")]
    [InlineData("""{"type":"type_text","text":"\ud800"}""")]
    [InlineData("""{"type":"set_brightness","value":null}""")]
    [InlineData("""{"type":"set_display","id":"DP-1"}""")]
    [InlineData("""{"type":"display_switch","mode":"--off"}""")]
    [InlineData("""{"type":"power","action":"format"}""")]
    [InlineData("""{"type":"power","action":"sleep","seconds":-5}""")]
    [InlineData("""{"type":"power","action":"sleep","seconds":99999999999}""")]
    [InlineData("""{"type":"open_url","url":"file:///etc/passwd"}""")]
    [InlineData("""{"type":"open_url","url":"javascript:alert(1)"}""")]
    [InlineData("""{"type":"open_url","url":"--help"}""")]
    [InlineData("""{"type":"open_url","url":"https://user:pass@example.com"}""")]
    [InlineData("""{"type":"file_offer","name":"x"}""")]
    [InlineData("""{"type":"file_offer","name":"x","size":-1}""")]
    [InlineData("""{"type":"run_saved","command":{}}""")]
    [InlineData("""{"type":"clipboard_watch","on":1}""")]
    [InlineData("""{"a":{"a":{"a":{"a":{"a":{"a":{"a":{"a":{"a":1}}}}}}}}}""")]
    public async Task A_bad_message_gets_an_error_and_nothing_happens(string json)
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.SendText(json);
        await c.WaitForErrorAsync("bad_request");
        Assert.Empty(s.Pc.Calls);
        c.Send(new { type = "set_volume", value = 5 });
        await s.WaitForCallAsync("volume 5");
    }

    [Theory]
    [InlineData("""{"type":"set_device","id":"sink2 --evil"}""")]
    [InlineData("""{"type":"set_display","id":"DP-1.disable output.HDMI-1","active":false}""")]
    [InlineData("""{"type":"set_primary_display","id":"x"}""")]
    [InlineData("""{"type":"session_mute","id":99}""")]
    [InlineData("""{"type":"run_saved","command":"nope"}""")]
    [InlineData("""{"type":"run_cancel","run":"nope"}""")]
    [InlineData("""{"type":"file_accept","transfer":"nope"}""")]
    public async Task Unknown_ids_never_reach_the_system(string json)
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.SendText(json);
        await c.WaitForErrorAsync("not_found");
        Assert.Empty(s.Pc.Calls);
    }

    [Fact]
    public async Task Errors_carry_the_id_of_the_request()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "set_volume", id = 77, value = 500 });
        Assert.Equal(77, (await c.WaitForErrorAsync("bad_request")).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_message_that_is_too_large_closes_only_that_connection()
    {
        await using var s = await TestServer.StartAsync(t => t.Config.ClipboardMaxBytes = 1000);
        await using var other = await s.PairAndConnectAsync("Other");
        await using var c = await s.PairAndConnectAsync();
        try { c.Send(new { type = "type_text", text = new string('x', 200_000) }); }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            // The server may hang up before everything is sent.
        }
        await c.WaitForCloseAsync();
        other.Send(new { type = "ping" });
        await other.WaitForAsync("pong");
    }

    [Fact]
    public async Task Several_devices_work_at_once_and_all_see_changes()
    {
        await using var s = await TestServer.StartAsync();
        await using var a = await s.PairAndConnectAsync("A");
        await using var b = await s.PairAndConnectAsync("B");
        a.Send(new { type = "set_volume", value = 31 });
        await a.WaitForAsync("volume", m => m.GetProperty("value").GetInt32() == 31);
        await b.WaitForAsync("volume", m => m.GetProperty("value").GetInt32() == 31);
    }

    [Fact]
    public async Task The_same_device_replaces_its_old_connection()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var old = await s.ConnectAsync(token);
        await using var current = await s.ConnectAsync(token);
        Assert.Equal("replaced", (await old.WaitForAsync("denied")).GetProperty("reason").GetString());
        await old.WaitForCloseAsync();
        current.Send(new { type = "ping" });
        await current.WaitForAsync("pong");
        Assert.Single(s.Server.Hub.All);
    }

    [Fact]
    public async Task Media_is_only_watched_while_someone_is_connected()
    {
        await using var s = await TestServer.StartAsync();
        Assert.False(s.Pc.Watching);
        await using (await s.PairAndConnectAsync()) Assert.True(s.Pc.Watching);
        await TestServer.Until(() => !s.Pc.Watching);
    }

    [Fact]
    public async Task Existing_commands_reach_the_system()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        (string Json, string Call)[] all =
        [
            ("""{"type":"volume_up"}""", "volume 47"), ("""{"type":"volume_down"}""", "volume 42"), ("""{"type":"mute"}""", "mute"),
            ("""{"type":"set_device","id":"sink2"}""", "device sink2"), ("""{"type":"set_session_volume","id":7,"value":20}""", "session 7 20"),
            ("""{"type":"session_mute","id":7}""", "session 7 mute"), ("""{"type":"set_brightness","value":33}""", "brightness 33"),
            ("""{"type":"media_play_pause"}""", "media PlayPause"), ("""{"type":"media_next"}""", "media Next"), ("""{"type":"media_previous"}""", "media Previous"),
            ("""{"type":"web_left"}""", "seek -15"), ("""{"type":"set_primary_display","id":"HDMI-1"}""", "primary HDMI-1"),
            ("""{"type":"display_switch","mode":"clone"}""", "mode clone"), ("""{"type":"displays_off"}""", "displays off"),
            ("""{"type":"mouse_scroll","dy":-12.7}""", "scroll -12"), ("""{"type":"mouse_click","button":"right"}""", "Right up"),
            ("""{"type":"type_text","text":"árvíz 😀"}""", "type árvíz 😀"), ("""{"type":"key_press","key":"enter"}""", "enter up"),
            ("""{"type":"power","action":"sleep"}""", "power sleep"), ("""{"type":"power","action":"cancel","seconds":0}""", "power cancel"),
            ("""{"type":"open_url","url":"https://example.com/a?b=c&d"}""", "open https://example.com/a?b=c&d"),
        ];
        foreach (var (json, call) in all)
        {
            c.SendText(json);
            await s.WaitForCallAsync(call);
        }
    }

    [Fact]
    public async Task Keys_with_modifiers_are_released_in_reverse_order()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "key_press", key = "f4", mods = new[] { "ctrl", "alt" } });
        await s.WaitForCallAsync("ctrl up");
        Assert.Equal(["ctrl down", "alt down", "f4 down", "f4 up", "alt up", "ctrl up"], s.Pc.Calls);
    }

    [Fact]
    public async Task Without_a_player_media_buttons_become_keys()
    {
        await using var s = await TestServer.StartAsync(t => t.Pc.HasPlayer = false);
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "media_next" });
        await s.WaitForCallAsync("media_next up");
        c.Send(new { type = "web_right" });
        await TestServer.Until(() => s.Pc.Calls.Count(x => x == "right up") == 3);
    }

    [Fact]
    public async Task Slow_mouse_movement_is_not_lost()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        for (int i = 0; i < 5; i++) c.Send(new { type = "mouse_move", dx = 0.25, dy = -0.5 });
        c.Send(new { type = "mouse_click", button = "left" });
        await s.WaitForCallAsync("Left up");
        Assert.Equal(["move 0 -1", "move 1 -1"], s.Pc.Calls.Where(x => x.StartsWith("move")));
    }

    [Fact]
    public async Task A_dropped_connection_releases_a_held_mouse_button()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "mouse_down", button = "left" });
        await s.WaitForCallAsync("Left down");
        c.Abort();
        await s.WaitForCallAsync("Left up");
    }

    [Fact]
    public async Task The_last_active_monitor_stays_on()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "set_display", id = "HDMI-1", active = false });
        await s.WaitForCallAsync("display HDMI-1 off");
        c.Send(new { type = "set_display", id = "DP-1", active = false });
        await c.WaitForErrorAsync("not_allowed");
        Assert.DoesNotContain("display DP-1 off", s.Pc.Calls);
    }

    [Fact]
    public async Task A_power_timer_runs_on_the_pc_and_can_be_cancelled()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var s = await TestServer.StartAsync(t => t.Clock = clock);
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "power", action = "shutdown", seconds = 60 });
        await c.WaitForAsync("timer", m => m.GetProperty("remaining").GetInt32() == 60 && m.GetProperty("action").GetString() == "shutdown");
        c.Send(new { type = "power", action = "cancel" });
        await c.WaitForAsync("timer", m => m.GetProperty("remaining").GetInt32() == -1);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.DoesNotContain("power shutdown", s.Pc.Calls);

        c.Send(new { type = "power", action = "restart", seconds = 60 });
        await c.WaitForAsync("timer", m => m.GetProperty("action").GetString() == "restart");
        await c.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(60));
        await s.WaitForCallAsync("power restart");
    }

    /// <summary>What the network delivers after a gap must not be carried out any more, except to stop something.</summary>
    [Fact]
    public async Task Late_messages_are_refused()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "power", id = 1, action = "shutdown", t = -6000 });
        Assert.Equal(1, (await c.WaitForErrorAsync("late")).GetProperty("id").GetInt32());
        c.Send(new { type = "type_text", text = "secret", t = -6000 });
        await c.WaitForErrorAsync("late");
        Assert.Empty(s.Pc.Calls);
        c.Send(new { type = "power", action = "cancel", t = -6000 });
        await s.WaitForCallAsync("power cancel");
        c.Send(new { type = "set_volume", value = 5, t = 0 });
        await s.WaitForCallAsync("volume 5");
    }

    [Fact]
    public async Task After_a_disconnect_nothing_that_waits_is_carried_out()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "mouse_down", button = "left" });
        for (int i = 0; i < 20; i++) c.Send(new { type = "media_next" });
        c.Send(new { type = "power", action = "sleep" });
        await s.WaitForCallAsync("media Next");
        long start = Environment.TickCount64;
        c.Abort();
        await s.WaitForCallAsync("Left up");
        Assert.InRange(Environment.TickCount64 - start, 0, 1000);
        await Task.Delay(1000);
        Assert.DoesNotContain("power sleep", s.Pc.Calls);
        Assert.InRange(s.Pc.Calls.Count(x => x == "media Next"), 1, 4);
    }

    [Fact]
    public async Task A_value_that_was_broadcast_before_is_sent_again_after_a_reconnect()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using (var c = await s.ConnectAsync(token))
        {
            c.Send(new { type = "set_volume", value = 30 });
            await c.WaitForAsync("volume", m => m.GetProperty("value").GetInt32() == 30);
        }
        await TestServer.Until(() => s.Server.Hub.All.Count == 0);
        s.Pc.ChangeVolumeOnPc(60);
        await Task.Delay(200);
        await using var again = await s.ConnectAsync(token);
        await again.WaitForAsync("volume", m => m.GetProperty("value").GetInt32() == 60);
        again.Send(new { type = "set_volume", value = 30 });
        await again.WaitForAsync("volume", m => m.GetProperty("value").GetInt32() == 30);
    }

    [Fact]
    public async Task Short_power_timers_always_fire()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        // Real clocks: the timer and the time of day do not agree to the millisecond.
        for (int i = 1; i <= 8; i++)
        {
            c.Send(new { type = "power", action = "sleep", seconds = 1 });
            await TestServer.Until(() => s.Pc.Calls.Count(x => x == "power sleep") == i, () => $"timer {i} never fired", 4);
        }
    }

    private sealed class SleepyClock() : FakeTimeProvider(DateTimeOffset.UtcNow)
    {
        public TimeSpan Slept;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Slept;
    }

    [Fact]
    public async Task A_power_timer_that_overslept_does_nothing()
    {
        var clock = new SleepyClock();
        await using var s = await TestServer.StartAsync(t => t.Clock = clock);
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "power", action = "shutdown", seconds = 600 });
        await c.WaitForAsync("timer", m => m.GetProperty("action").GetString() == "shutdown");
        clock.Slept = TimeSpan.FromHours(9);
        clock.Advance(TimeSpan.FromSeconds(600));
        await c.WaitForAsync("timer", m => m.GetProperty("remaining").GetInt32() == -1);
        await Task.Delay(200);
        Assert.DoesNotContain("power shutdown", s.Pc.Calls);
    }

    [Fact]
    public async Task Devices_learn_when_the_clipboard_becomes_available()
    {
        await using var s = await TestServer.StartAsync(t => t.Pc.ClipboardProblem = "Not logged in.");
        await using var c = await s.PairAndConnectAsync();
        Assert.Contains("Not logged in.", c.Welcome.GetRawText());
        s.Pc.ChangeClipboardProblem(null);
        Assert.DoesNotContain("Not logged in.", (await c.WaitForAsync("welcome")).GetRawText());
        await s.PairAsync("New tablet");
        Assert.Contains("New tablet", (await c.WaitForAsync("welcome")).GetRawText());
    }

    [Fact]
    public async Task Input_is_not_held_up_by_slow_commands()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        // A media command waits 200 ms before it is done; ten of them block the general lane for two seconds.
        for (int i = 0; i < 10; i++) c.Send(new { type = "media_play_pause" });
        long start = Environment.TickCount64;
        c.Send(new { type = "mouse_move", dx = 3, dy = 4 });
        await s.WaitForCallAsync("move 3 4");
        Assert.InRange(Environment.TickCount64 - start, 0, 500);
    }

    [Fact]
    public void The_projection_mode_follows_the_positions()
    {
        DisplayInfo At(int x, bool on = true) => new() { X = x, IsActive = on };
        Assert.Equal("extend", Features.DisplayFeature.ModeOf([At(0), At(1920)]));
        Assert.Equal("clone", Features.DisplayFeature.ModeOf([At(0), At(0)]));
        Assert.Equal("extend", Features.DisplayFeature.ModeOf([At(0), At(0, false)]));
        Assert.Equal("extend", Features.DisplayFeature.ModeOf([]));
    }
}
