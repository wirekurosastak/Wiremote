using System.Net;
using Wiremote.Platform;
using Wiremote.TestHost;

namespace Wiremote.Tests;

public sealed class ClipboardTests
{
    private static IEnumerable<string> Pushed(TestClient c) =>
        c.Received.Where(m => m.GetProperty("type").GetString() == "clipboard").Select(m => m.GetProperty("text").GetString()!);

    private static async Task<TestClient> WatchAsync(TestServer s, string token)
    {
        var c = await s.ConnectAsync(token);
        c.Send(new { type = "clipboard_watch", on = true });
        await c.SettleAsync();
        return c;
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("árvíztűrő tükörfúrógép 😀 日本語")]
    [InlineData("line 1\nline 2\r\n\tline 3\n\n")]
    [InlineData("\"quotes\" \\ and <html> & $(x) `y`")]
    public async Task Text_goes_both_ways_unchanged(string text)
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        s.Pc.Copy(text);
        var m = await c.WaitForAsync("clipboard");
        Assert.Equal(text, m.GetProperty("text").GetString());
        Assert.True(m.GetProperty("auto").GetBoolean());

        c.Send(new { type = "clipboard_set", id = 1, text = text + "!" });
        await c.WaitForAsync("done");
        Assert.Equal(text + "!", s.Pc.Content.Text);
        c.Send(new { type = "clipboard_get", id = 2 });
        m = await c.WaitForAsync("clipboard");
        Assert.Equal(text + "!", m.GetProperty("text").GetString());
        Assert.False(m.GetProperty("auto").GetBoolean());
    }

    [Fact]
    public async Task Nothing_is_pushed_unless_the_device_asked()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        s.Pc.Copy("private");
        await Task.Delay(400);
        Assert.Empty(Pushed(c));
        c.Send(new { type = "clipboard_watch", on = true });
        await c.SettleAsync();
        // What was copied before is not sent either.
        await Task.Delay(300);
        Assert.Empty(Pushed(c));
        c.Send(new { type = "clipboard_watch", on = false });
        await c.SettleAsync();
        s.Pc.Copy("private 2");
        await Task.Delay(400);
        Assert.Empty(Pushed(c));
    }

    [Fact]
    public async Task Content_never_goes_back_to_where_it_came_from()
    {
        await using var s = await TestServer.StartAsync();
        await using var a = await WatchAsync(s, await s.PairAsync("A"));
        await using var b = await WatchAsync(s, await s.PairAsync("B"));
        a.Send(new { type = "clipboard_set", id = 1, text = "from A" });
        Assert.Equal("from A", (await b.WaitForAsync("clipboard")).GetProperty("text").GetString());
        // Some programs announce the same content again, or with other line endings.
        s.Pc.Copy("from A");
        await Task.Delay(500);
        Assert.Empty(Pushed(a));
        Assert.Single(Pushed(b));
        // A real change afterwards goes to both.
        s.Pc.Copy("from PC");
        await a.WaitForAsync("clipboard");
        await b.WaitForAsync("clipboard");
    }

    [Fact]
    public async Task Old_text_is_not_sent_back_while_new_text_is_being_written()
    {
        await using var s = await TestServer.StartAsync(t => t.Pc.ClipboardWriteDelay = TimeSpan.FromMilliseconds(200));
        await using var c = await WatchAsync(s, await s.PairAsync());
        // The change event of the first text is still waiting when the device sets the second one.
        s.Pc.Copy("old");
        await Task.Delay(100);
        c.Send(new { type = "clipboard_set", id = 1, text = "new" });
        await c.WaitForAsync("done");
        await Task.Delay(700);
        Assert.Equal("new", s.Pc.Content.Text);
        Assert.Empty(Pushed(c));
    }

    [Fact]
    public async Task Other_line_endings_are_not_a_change()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        c.Send(new { type = "clipboard_set", id = 1, text = "a\nb" });
        await c.WaitForAsync("done");
        s.Pc.Copy("a\r\nb");
        await Task.Delay(400);
        Assert.Empty(Pushed(c));
    }

    [Fact]
    public async Task After_rapid_changes_the_last_one_wins()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        for (int i = 0; i < 50; i++)
        {
            s.Pc.Copy($"copy {i}");
            await Task.Delay(5);
        }
        await TestServer.Until(() => Pushed(c).LastOrDefault() == "copy 49", () => string.Join(",", Pushed(c)));
        Assert.InRange(Pushed(c).Count(), 1, 10);
        await Task.Delay(400);
        Assert.Equal("copy 49", Pushed(c).Last());
    }

    [Fact]
    public async Task Rapid_changes_from_both_sides_end_in_the_same_state()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        for (int i = 0; i < 20; i++)
        {
            c.Send(new { type = "clipboard_set", id = i, text = $"phone {i}" });
            s.Pc.Copy($"pc {i}");
            await Task.Delay(20);
        }
        await Task.Delay(500);
        int before = c.Received.Count, calls = s.Pc.Calls.Count;
        await Task.Delay(500);
        // Nothing keeps bouncing.
        Assert.Equal(before, c.Received.Count);
        Assert.Equal(calls, s.Pc.Calls.Count);
        string last = s.Pc.Content.Text!;
        if (last.StartsWith("pc")) Assert.Equal(last, Pushed(c).Last());
    }

    [Fact]
    public async Task Text_over_the_limit_is_refused_in_both_directions()
    {
        await using var s = await TestServer.StartAsync(t => t.Config.ClipboardMaxBytes = 100);
        await using var c = await WatchAsync(s, await s.PairAsync());
        // 60 characters, but 120 bytes.
        c.Send(new { type = "clipboard_set", id = 1, text = new string('é', 60) });
        await c.WaitForErrorAsync("too_large");
        s.Pc.Copy(new string('x', 101));
        await Task.Delay(400);
        Assert.Empty(Pushed(c));
        c.Send(new { type = "clipboard_get", id = 2 });
        await c.WaitForErrorAsync("too_large");
        s.Pc.Copy(new string('x', 100));
        await c.WaitForAsync("clipboard");
    }

    [Fact]
    public async Task Passwords_are_never_sent()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        s.Pc.Copy(new ClipboardContent(ClipboardKind.Sensitive));
        await Task.Delay(400);
        c.Send(new { type = "clipboard_get", id = 1 });
        await c.WaitForErrorAsync("not_allowed");
        Assert.Empty(Pushed(c));
    }

    [Theory, InlineData(ClipboardKind.Empty, "not_found"), InlineData(ClipboardKind.Unsupported, "unsupported")]
    public async Task Without_text_there_is_a_clear_answer(ClipboardKind kind, string code)
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        s.Pc.Copy(new ClipboardContent(kind));
        c.Send(new { type = "clipboard_get", id = 1 });
        await c.WaitForErrorAsync(code);
    }

    [Fact]
    public async Task After_a_reconnect_the_device_gets_only_what_it_missed()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using (var c = await WatchAsync(s, token))
        {
            s.Pc.Copy("one");
            await c.WaitForAsync("clipboard");
        }
        await using (var c = await WatchAsync(s, token))
        {
            await Task.Delay(300);
            Assert.Empty(Pushed(c));
        }
        await TestServer.Until(() => s.Server.Hub.All.Count == 0);
        s.Pc.Copy("two");
        await using (var c = await WatchAsync(s, token)) Assert.Equal("two", (await c.WaitForAsync("clipboard")).GetProperty("text").GetString());
    }

    [Fact]
    public async Task When_watching_is_impossible_the_manual_actions_still_work()
    {
        await using var s = await TestServer.StartAsync(t => t.Pc.ClipboardWatchProblem = "Not on this desktop.");
        await using var c = await s.PairAndConnectAsync();
        Assert.Equal("Not on this desktop.", c.Welcome.GetProperty("features").GetProperty("clipboard").GetProperty("watchProblem").GetString());
        c.Send(new { type = "clipboard_watch", on = true });
        await c.WaitForErrorAsync("unsupported");
        for (int i = 0; i < 2; i++)
        {
            // The same text twice, with something else copied in between that nobody noticed.
            c.Send(new { type = "clipboard_set", id = i, text = "again" });
            await c.WaitForAsync("done");
            Assert.Equal("again", s.Pc.Content.Text);
            s.Pc.Copy("unnoticed");
        }
        c.Send(new { type = "clipboard_get", id = 9 });
        Assert.Equal("unnoticed", (await c.WaitForAsync("clipboard")).GetProperty("text").GetString());
    }

    private static readonly byte[] Png = new FakePlatform().Art!.Bytes;

    private static async Task<HttpResponseMessage> PutImageAsync(TestServer s, string? token, byte[] data)
    {
        using var r = s.Request(HttpMethod.Put, "/api/clipboard/image", token);
        r.Content = new ByteArrayContent(data);
        return await s.Http.SendAsync(r);
    }

    private static async Task<HttpResponseMessage> GetImageAsync(TestServer s, string? token)
    {
        using var r = s.Request(HttpMethod.Get, "/api/clipboard/image", token);
        return await s.Http.SendAsync(r);
    }

    [Fact]
    public async Task Pictures_go_both_ways_unchanged_but_never_by_themselves()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await WatchAsync(s, token);
        Assert.True(c.Welcome.GetProperty("features").GetProperty("clipboard").GetProperty("imageMaxBytes").GetInt32() > 0);
        s.Pc.CopyImage(Png);
        await Task.Delay(400);
        Assert.DoesNotContain(c.Received, m => m.GetProperty("type").GetString() == "clipboard");
        c.Send(new { type = "clipboard_get", id = 1, images = true });
        var m = await c.WaitForAsync("clipboard");
        Assert.True(m.GetProperty("image").GetBoolean());
        Assert.Equal(1, m.GetProperty("id").GetInt32());
        using (var r = await GetImageAsync(s, token))
        {
            Assert.Equal("image/png", r.Content.Headers.ContentType!.MediaType);
            Assert.True(r.Headers.CacheControl!.NoStore);
            Assert.Equal(Png, await r.Content.ReadAsByteArrayAsync());
        }
        s.Pc.Copy("text");
        using (var r = await GetImageAsync(s, token)) Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        using (var r = await PutImageAsync(s, token, Png)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(Png, s.Pc.Image);
        // The text from before counts as new again.
        c.Send(new { type = "clipboard_set", id = 2, text = "text" });
        await c.WaitForAsync("done");
        Assert.Equal("text", s.Pc.Content.Text);
    }

    [Fact]
    public async Task A_device_that_does_not_know_pictures_gets_a_clear_answer()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        s.Pc.CopyImage(Png);
        c.Send(new { type = "clipboard_get", id = 1 });
        await c.WaitForErrorAsync("unsupported");
    }

    [Fact]
    public async Task Pictures_need_a_connected_device_with_a_token()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        s.Pc.CopyImage(Png);
        foreach (string? bad in new[] { null, "wrong" })
        {
            using var get = await GetImageAsync(s, bad);
            using var put = await PutImageAsync(s, bad, Png);
            Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (get.StatusCode, put.StatusCode));
        }
        // Paired, but without a connection: that is also the state right after being revoked.
        using (var put = await PutImageAsync(s, token, Png)) Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.DoesNotContain(s.Pc.Calls, c => c.StartsWith("clipboard"));
    }

    [Fact]
    public async Task Bad_and_large_pictures_and_passwords_are_refused()
    {
        await using var s = await TestServer.StartAsync(t => t.Config.ClipboardImageMaxBytes = Png.Length);
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        using (var r = await PutImageAsync(s, token, [.. Png, 0])) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        using (var r = await PutImageAsync(s, token, "<svg onload='alert(1)' xmlns='http://x'/>"u8.ToArray())) Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        using (var r = await PutImageAsync(s, token, [])) Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.DoesNotContain(s.Pc.Calls, c => c.StartsWith("clipboard"));
        s.Pc.CopyImage([.. Png, 0]);
        using (var r = await GetImageAsync(s, token)) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        s.Pc.Copy(new ClipboardContent(ClipboardKind.Sensitive));
        using (var r = await GetImageAsync(s, token)) Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        // Nothing of this blocks the next one.
        using (var r = await PutImageAsync(s, token, Png)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task Typing_never_touches_the_clipboard()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await WatchAsync(s, await s.PairAsync());
        s.Pc.Copy("mine");
        await c.WaitForAsync("clipboard");
        c.Send(new { type = "type_text", id = 5, text = "ő日😀\u0007" });
        Assert.Equal(5, (await c.WaitForErrorAsync("unsupported")).GetProperty("id").GetInt32());
        Assert.Equal("mine", s.Pc.Content.Text);
        Assert.Single(Pushed(c));
    }
}
