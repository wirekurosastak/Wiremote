using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Tests;

/// <summary>
/// Every way in without permission, each with and without another device connected: the old server let anyone in
/// while nobody was connected.
/// </summary>
public sealed class SecurityTests
{
    private static async Task<(TestServer Server, TestClient? Other)> SetUpAsync(bool otherConnected, Action<TestServer>? configure = null)
    {
        var s = await TestServer.StartAsync(configure);
        return (s, otherConnected ? await s.PairAndConnectAsync("Other phone") : null);
    }

    /// <summary>The socket got nothing but refusals, was closed, and none of its commands ran.</summary>
    private static async Task AssertRefusedAsync(TestServer s, TestClient c, bool closed = true)
    {
        if (closed) await c.WaitForCloseAsync();
        Assert.All(c.Received, m => Assert.Equal("""{"type":"denied","reason":"unauthorized"}""", m.GetRawText()));
        Assert.DoesNotContain(s.Pc.Calls, x => x.StartsWith("volume"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task No_token_is_rejected(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        await using var c = await s.OpenSocketAsync();
        c.Send(new { type = "hello", protocol = Wire.Version });
        await AssertRefusedAsync(s, c);
        Assert.Single(c.Received);
        if (other != null) await other.DisposeAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_command_instead_of_a_login_is_rejected(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        await using var c = await s.OpenSocketAsync();
        c.Send(new { type = "set_volume", value = 99 });
        await AssertRefusedAsync(s, c);
        if (other != null) await other.DisposeAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_wrong_token_is_rejected(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        await s.PairAsync();
        foreach (var token in new[] { "wrong", new string('0', 64), "" })
        {
            await using var c = await s.OpenSocketAsync();
            c.Send(new { type = "hello", protocol = Wire.Version, token });
            await AssertRefusedAsync(s, c);
        }
        if (other != null) await other.DisposeAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_revoked_token_is_rejected_and_its_connection_closed(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        string token = await s.PairAsync("Lost phone");
        await using var live = await s.ConnectAsync(token);
        s.Server.Devices.Remove(s.Server.Devices.All.Single(d => d.Name == "Lost phone").Id);

        Assert.Equal("unauthorized", (await live.WaitForAsync("denied")).GetProperty("reason").GetString());
        await live.WaitForCloseAsync();
        await using var c = await s.OpenSocketAsync();
        c.Send(new { type = "hello", protocol = Wire.Version, token });
        await AssertRefusedAsync(s, c);
        using var http = await s.Http.SendAsync(s.Request(HttpMethod.Get, "/api/thumbnail", token));
        Assert.Equal(HttpStatusCode.Unauthorized, http.StatusCode);
        if (other != null)
        {
            Assert.False(other.IsClosed);
            await other.DisposeAsync();
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task An_expired_code_is_rejected(bool otherConnected)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (s, other) = await SetUpAsync(otherConnected, t => t.Clock = clock);
        await using var _ = s;
        int before = s.Server.Devices.All.Count;
        var (code, _) = s.Server.Pairing.Open(CancellationToken.None);
        clock.Advance(PairingService.WindowLength);
        await AssertPairingRefusedAsync(s, code, before);
        if (other != null) await other.DisposeAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_reused_code_is_rejected(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        var (code, result) = s.Server.Pairing.Open(CancellationToken.None);
        using (var first = await s.PostPairAsync(code)) Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(await result);
        await AssertPairingRefusedAsync(s, code, s.Server.Devices.All.Count);
        if (other != null) await other.DisposeAsync();
    }

    private static async Task AssertPairingRefusedAsync(TestServer s, string code, int devicesBefore)
    {
        using var r = await s.PostPairAsync(code);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.DoesNotContain("token", await r.Content.ReadAsStringAsync());
        Assert.Equal(devicesBefore, s.Server.Devices.All.Count);
    }

    [Fact]
    public async Task Pairing_without_an_open_window_is_rejected()
    {
        await using var s = await TestServer.StartAsync();
        foreach (var code in new[] { "00000000", "x" }) await AssertPairingRefusedAsync(s, code, 0);
    }

    [Fact]
    public async Task Ten_wrong_codes_close_the_window()
    {
        await using var s = await TestServer.StartAsync();
        var (code, result) = s.Server.Pairing.Open(CancellationToken.None);
        string wrong = code == "AAAAAAAA" ? "BBBBBBBB" : "AAAAAAAA";
        for (int i = 0; i < PairingService.MaxAttempts; i++) (await s.PostPairAsync(wrong)).Dispose();
        Assert.Null(await result);
        await AssertPairingRefusedAsync(s, code, 0);
    }

    [Fact]
    public async Task Many_failures_are_slowed_down_but_a_valid_token_still_works()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        for (int i = 0; i < 12; i++) (await s.Http.SendAsync(s.Request(HttpMethod.Get, "/api/thumbnail", "wrong"))).Dispose();
        using var blocked = await s.Http.SendAsync(s.Request(HttpMethod.Get, "/api/thumbnail", "wrong"));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        using var ok = await s.Http.SendAsync(s.Request(HttpMethod.Get, "/api/thumbnail", token));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        await using var c = await s.ConnectAsync(token);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_foreign_origin_is_rejected(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        string token = await s.PairAsync();
        foreach (var origin in new[] { "https://evil.example", "null", $"http://127.0.0.1:{s.Server.Port}", $"https://127.0.0.1:{s.Server.Port + 1}" })
        {
            await Assert.ThrowsAsync<WebSocketException>(() => s.OpenSocketAsync(origin));
            var r = s.Request(HttpMethod.Get, "/api/thumbnail", token);
            r.Headers.Add("Origin", origin);
            using var response = await s.Http.SendAsync(r);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        await using (await s.OpenSocketAsync($"https://127.0.0.1:{s.Server.Port}")) { }
        if (other != null) await other.DisposeAsync();
    }

    [Fact]
    public async Task A_foreign_host_name_is_rejected()
    {
        // DNS rebinding: evil.example points at this PC, so Origin and Host match each other.
        await using var s = await TestServer.StartAsync();
        await Assert.ThrowsAsync<WebSocketException>(() => s.OpenSocketAsync($"https://evil.example:{s.Server.Port}", $"evil.example:{s.Server.Port}"));
        var r = s.Request(HttpMethod.Get, "/", null);
        r.Headers.Host = "evil.example";
        using var response = await s.Http.SendAsync(r);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_silent_socket_gets_no_broadcasts(bool otherConnected)
    {
        var (s, other) = await SetUpAsync(otherConnected);
        await using var _ = s;
        await using var silent = await s.OpenSocketAsync();
        s.Pc.ChangeVolumeOnPc(13);
        s.Pc.ChangeSong("Secret song");
        s.Pc.Copy("secret text");
        s.Server.Hub.Broadcast(new { type = "test" });
        if (other != null)
        {
            // Proof that the broadcasts really went out.
            await TestServer.Until(() => other.Received.Any(m => m.GetRawText().Contains("\"value\":13")));
            await TestServer.Until(() => other.Received.Any(m => m.GetProperty("type").GetString() == "test"));
        }
        await Task.Delay(400);
        Assert.Empty(silent.Received);
        if (other != null) await other.DisposeAsync();
    }

    [Fact]
    public async Task A_silent_socket_is_closed_after_a_while()
    {
        await using var s = await TestServer.StartAsync();
        await using var silent = await s.OpenSocketAsync();
        await TestServer.Until(() => silent.IsClosed, () => "still open", seconds: 14);
        Assert.Empty(silent.Received);
    }

    [Fact]
    public async Task A_large_message_before_login_closes_the_socket()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.OpenSocketAsync();
        c.Send(new { type = "hello", protocol = Wire.Version, token = new string('a', 10_000) });
        await c.WaitForCloseAsync();
        Assert.Empty(c.Received);
    }

    [Theory]
    [InlineData("GET", "/api/thumbnail")]
    [InlineData("GET", "/api/files/abc")]
    [InlineData("GET", "/api/files/abc?ticket=abc")]
    [InlineData("GET", "/api/files/abc/hash")]
    [InlineData("PUT", "/api/files/abc")]
    [InlineData("POST", "/api/files/abc/finish")]
    public async Task Http_paths_need_a_token(string method, string path)
    {
        await using var s = await TestServer.StartAsync();
        await s.PairAsync();
        foreach (var token in new[] { null, "wrong" })
        {
            using var r = await s.Http.SendAsync(s.Request(new HttpMethod(method), path, token));
            Assert.True(r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, r.StatusCode.ToString());
            Assert.StartsWith("""{"type":"error",""", await r.Content.ReadAsStringAsync());
        }
    }

    [Theory, InlineData(1, "app"), InlineData(99, "server")]
    public async Task Another_protocol_version_gets_a_clear_answer(int version, string update)
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.OpenSocketAsync();
        c.Send(new { type = "hello", protocol = version, token });
        var denied = await c.WaitForAsync("denied");
        Assert.Equal("update_needed", denied.GetProperty("reason").GetString());
        Assert.Equal(update, denied.GetProperty("update").GetString());
        await c.WaitForCloseAsync();

        var (code, _) = s.Server.Pairing.Open(CancellationToken.None);
        using var pair = await s.PostPairAsync(code, protocol: version);
        Assert.Equal(HttpStatusCode.Conflict, pair.StatusCode);
    }

    [Fact]
    public async Task Tokens_are_stored_hashed_in_private_files_and_never_logged()
    {
        await using var s = await TestServer.StartAsync();
        var (code, _) = s.Server.Pairing.Open(CancellationToken.None);
        string link = s.Server.PairingLink(code);
        using var response = await s.PostPairAsync(code);
        string token = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
        await using var c = await s.ConnectAsync(token);
        c.Send(new { type = "type_text", text = "typed-secret" });
        c.Send(new { type = "clipboard_set", text = "clipboard-secret", id = 1 });
        await c.WaitForAsync("done");
        c.Send(new { type = "nonsense-secret" });
        await c.WaitForErrorAsync("bad_request");

        foreach (var file in Directory.EnumerateFiles(s.Dir, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(token, Encoding.UTF8.GetString(ReadShared(file)));
            if (!OperatingSystem.IsWindows() && !file.Contains("control.sock"))
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
        if (!OperatingSystem.IsWindows())
            foreach (var dir in new[] { s.Paths.Config, s.Paths.Data, s.Paths.State })
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
        foreach (var secret in new[] { token, code, link, "typed-secret", "clipboard-secret", "nonsense-secret" }) Assert.False(LogCapture.Contains(secret), secret);
    }

    private static byte[] ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[f.Length];
        f.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>The device stops reading, so the server's last message to it never gets out.</summary>
    [Fact]
    public async Task A_revoked_device_is_cut_off_even_if_it_does_not_read()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync("Lost phone");
        using var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{s.Server.Port}/ws"), CancellationToken.None);
        Task Send(object m) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(m), WebSocketMessageType.Text, true, CancellationToken.None);
        await Send(new { type = "hello", protocol = Wire.Version, token });
        await Send(new { type = "clipboard_set", text = new string('x', 1_000_000) });
        for (int i = 0; i < 12; i++) await Send(new { type = "clipboard_get", id = i });
        await Send(new { type = "mouse_move", dx = 1, dy = 1 });
        await s.WaitForCallAsync("move 1 1");
        await Task.Delay(500);
        s.Server.Devices.Remove(s.Server.Devices.All.Single().Id);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            for (int i = 0; i < 100; i++)
            {
                await Send(new { type = "mouse_move", dx = 7, dy = 7 });
                await Task.Delay(50);
            }
        });
        Assert.DoesNotContain("move 7 7", s.Pc.Calls);
    }

    [Fact]
    public async Task One_machine_cannot_use_up_all_logins()
    {
        await using var s = await TestServer.StartAsync();
        var silent = new List<TestClient>();
        try
        {
            for (int i = 0; i < 4; i++) silent.Add(await s.OpenSocketAsync());
            await Assert.ThrowsAsync<WebSocketException>(() => s.OpenSocketAsync());
        }
        finally { foreach (var c in silent) await c.DisposeAsync(); }
        Assert.Equal(IPAddress.Parse("2001:db8:1:2::"), Net.AddressKey.Of(IPAddress.Parse("2001:db8:1:2:3:4:5:6")));
        Assert.Equal(IPAddress.Parse("10.0.0.1"), Net.AddressKey.Of(IPAddress.Parse("::ffff:10.0.0.1")));
    }

    [Fact]
    public async Task Certificate_and_devices_survive_a_restart()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        var fingerprint = s.Server.Certificate.Fingerprint;
        await s.RestartAsync();
        Assert.Equal(fingerprint, s.Server.Certificate.Fingerprint);
        await using var c = await s.ConnectAsync(token);
    }

    [Fact]
    public async Task Plain_http_gets_no_answer()
    {
        await using var s = await TestServer.StartAsync();
        using var http = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{s.Server.Port}/"));
    }

    [Fact]
    public async Task Pairing_the_same_installation_again_replaces_the_old_entry()
    {
        await using var s = await TestServer.StartAsync();
        string first = await s.PairAsync("Phone", "install-1");
        string second = await s.PairAsync("Phone", "install-1");
        Assert.Single(s.Server.Devices.All);
        Assert.Null(s.Server.Devices.Authenticate(first));
        Assert.NotNull(s.Server.Devices.Authenticate(second));
    }

    [Fact]
    public async Task The_link_carries_the_code_and_the_start_of_the_fingerprint()
    {
        await using var s = await TestServer.StartAsync();
        string secret = Base32.Normalize(new Uri(s.Server.PairingLink("K7QF2MXD")).Fragment[1..]);
        Assert.Equal(28, secret.Length);
        Assert.Equal("K7QF2MXD", secret[..8]);
        Assert.Equal(Base32.Encode(s.Server.Certificate.Fingerprint, 20), secret[8..]);
    }
}
