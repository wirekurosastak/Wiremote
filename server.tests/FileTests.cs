using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Wiremote.Features;

namespace Wiremote.Tests;

public sealed class FileTests
{
    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static async Task<string> OfferAsync(TestClient c, string name, long size, string? to = null)
    {
        c.Send(to == null ? new { type = "file_offer", id = 1, name, size } : new { type = "file_offer", id = 1, name, size, to });
        return (await c.WaitForAsync("file_ready")).GetProperty("transfer").GetString()!;
    }

    private static async Task<HttpResponseMessage> PutAsync(TestServer s, string token, string id, HttpContent body)
    {
        var r = s.Request(HttpMethod.Put, $"/api/files/{id}", token);
        r.Content = body;
        return await s.Http.SendAsync(r);
    }

    private static Task<HttpResponseMessage> FinishAsync(TestServer s, string token, string id, string? sha) =>
        s.Http.SendAsync(s.Request(HttpMethod.Post, $"/api/files/{id}/finish{(sha == null ? "" : "?sha256=" + sha)}", token));

    private static async Task<string> UploadAsync(TestServer s, TestClient c, string token, string name, byte[] data)
    {
        string id = await OfferAsync(c, name, data.Length);
        using (var put = await PutAsync(s, token, id, new ByteArrayContent(data))) Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var done = await FinishAsync(s, token, id, Sha(data));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        return JsonDocument.Parse(await done.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString()!;
    }

    private static string[] FilesIn(TestServer s) => [.. Directory.EnumerateFileSystemEntries(s.Config.FilesDir!).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("../../../etc/passwd", "passwd")]
    [InlineData("..\\..\\Windows\\evil.exe", "evil.exe")]
    [InlineData("/etc/shadow", "shadow")]
    [InlineData("C:\\x\\y.txt", "y.txt")]
    [InlineData("..", "file")]
    [InlineData(".", "file")]
    [InlineData("a/", "file")]
    [InlineData("", "file")]
    [InlineData("...", "file")]
    [InlineData(".bashrc", "_bashrc")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("LPT1.tar.gz", "_LPT1.tar.gz")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData("name.txt. . ", "name.txt")]
    [InlineData("a\0b\nc.txt", "abc.txt")]
    [InlineData("photo\u202Egpj.exe", "photogpj.exe")]
    [InlineData("árvíz 😀.txt", "árvíz 😀.txt")]
    public void Names_are_made_harmless(string given, string expected) => Assert.Equal(expected, FileNames.Clean(given));

    [Fact]
    public void Long_names_are_shortened_but_keep_their_ending()
    {
        string clean = FileNames.Clean(new string('é', 300) + "😀.jpeg");
        Assert.InRange(Encoding.UTF8.GetByteCount(clean), 150, 200);
        Assert.EndsWith(".jpeg", clean);
        Assert.InRange(Encoding.UTF8.GetByteCount(FileNames.Clean(string.Concat(Enumerable.Repeat("😀", 100)))), 150, 200);
    }

    [Theory, InlineData(0), InlineData(1), InlineData(3_000_000)]
    public async Task A_file_arrives_complete(int size)
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        byte[] data = RandomNumberGenerator.GetBytes(size);
        Assert.Equal("a.bin", await UploadAsync(s, c, token, "../a.bin", data));
        Assert.Equal(["a.bin"], FilesIn(s));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(s.Config.FilesDir!, "a.bin")));
    }

    [Fact]
    public async Task An_existing_file_is_never_replaced()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        await UploadAsync(s, c, token, "a.txt", [1]);
        Assert.Equal("a (1).txt", await UploadAsync(s, c, token, "a.txt", [2]));
        Assert.Equal("a (2).txt", await UploadAsync(s, c, token, "a.txt", [3]));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(s.Config.FilesDir!, "a.txt")));
        // A link that points nowhere also counts as taken.
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(s.Config.FilesDir!, "b.txt"), Path.Combine(s.Dir, "elsewhere"));
            Assert.Equal("b (1).txt", await UploadAsync(s, c, token, "b.txt", [4]));
            Assert.False(File.Exists(Path.Combine(s.Dir, "elsewhere")));
        }
    }

    [Fact]
    public async Task Simultaneous_files_with_one_name_all_arrive()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        var ids = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            ids.Add(await OfferAsync(c, "same.txt", 1));
            (await PutAsync(s, token, ids[i], new ByteArrayContent([(byte)i]))).Dispose();
        }
        await Task.WhenAll(ids.Select(async (id, i) => { using var r = await FinishAsync(s, token, id, Sha([(byte)i])); Assert.Equal(HttpStatusCode.OK, r.StatusCode); }));
        Assert.Equal(10, FilesIn(s).Length);
        Assert.Equal(Enumerable.Range(0, 10), FilesIn(s).Select(f => (int)File.ReadAllBytes(Path.Combine(s.Config.FilesDir!, f))[0]).Order());
    }

    [Fact]
    public async Task A_wrong_checksum_leaves_nothing_behind()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        string id = await OfferAsync(c, "a.txt", 3);
        (await PutAsync(s, token, id, new ByteArrayContent([1, 2, 3]))).Dispose();
        using var r = await FinishAsync(s, token, id, Sha([9]));
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.Empty(FilesIn(s));
    }

    [Fact]
    public async Task The_length_must_match_the_offer()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        using var r = await PutAsync(s, token, await OfferAsync(c, "a.txt", 3), new ByteArrayContent([1, 2, 3, 4]));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Empty(FilesIn(s));
    }

    /// <summary>A body that sends some data and then waits until it is told to go on.</summary>
    private sealed class SlowBody(long total, long pauseAfter, Task resume) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var chunk = new byte[64 * 1024];
            long sent = 0;
            while (sent < total)
            {
                if (sent >= pauseAfter) await resume.WaitAsync(ct);
                int n = (int)Math.Min(chunk.Length, total - sent);
                await stream.WriteAsync(chunk.AsMemory(0, n), ct);
                await stream.FlushAsync(ct);
                sent += n;
            }
        }
        protected override bool TryComputeLength(out long length) { length = total; return true; }
    }

    private static async Task UntilPartialAsync(TestServer s) => await TestServer.Until(() =>
        Directory.Exists(s.Config.FilesDir) && Directory.EnumerateFiles(s.Config.FilesDir!, ".wiremote-*").Any(f => new FileInfo(f).Length > 0));

    [Fact]
    public async Task Cancel_stops_the_upload_and_removes_the_partial_file()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        string id = await OfferAsync(c, "a.bin", 10_000_000);
        var never = new TaskCompletionSource();
        var put = PutAsync(s, token, id, new SlowBody(10_000_000, 1_000_000, never.Task));
        await UntilPartialAsync(s);
        c.Send(new { type = "file_cancel", transfer = id });
        await TestServer.Until(() => FilesIn(s).Length == 0);
        never.SetCanceled();
        await Assert.ThrowsAnyAsync<Exception>(async () => (await put).EnsureSuccessStatusCode());
    }

    [Fact]
    public async Task A_dropped_connection_removes_the_partial_file()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        string id = await OfferAsync(c, "a.bin", 10_000_000);
        using var drop = new CancellationTokenSource();
        var r = s.Request(HttpMethod.Put, $"/api/files/{id}", token);
        r.Content = new SlowBody(10_000_000, 1_000_000, new TaskCompletionSource().Task);
        var put = s.Http.SendAsync(r, drop.Token);
        await UntilPartialAsync(s);
        // Closes the TCP connection in the middle of the body.
        drop.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => put);
        await TestServer.Until(() => FilesIn(s).Length == 0);
    }

    [Fact]
    public async Task Leftovers_from_a_crash_are_removed_at_startup()
    {
        await using var s = await TestServer.StartAsync(t =>
        {
            Directory.CreateDirectory(t.Config.FilesDir!);
            File.WriteAllText(Path.Combine(t.Config.FilesDir!, ".wiremote-abc.part"), "x");
            File.WriteAllText(Path.Combine(t.Config.FilesDir!, "mine.part"), "x");
        });
        await TestServer.Until(() => FilesIn(s).SequenceEqual(["mine.part"]));
    }

    [Fact]
    public async Task Size_limit_and_free_space_are_checked_before_the_upload()
    {
        await using var s = await TestServer.StartAsync(t => t.Config.MaxFileBytes = 1000);
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "file_offer", name = "a", size = 1001 });
        await c.WaitForErrorAsync("too_large");
        s.Server.Files.FreeSpace = _ => 200L * 1024 * 1024 + 500;
        c.Send(new { type = "file_offer", name = "a", size = 501 });
        await c.WaitForErrorAsync("failed");
        await OfferAsync(c, "a", 400);
        // The first offer already claimed most of the space.
        c.Send(new { type = "file_offer", name = "b", size = 400 });
        await c.WaitForErrorAsync("failed");
    }

    [Fact]
    public async Task The_real_free_space_is_plausible()
    {
        await using var s = await TestServer.StartAsync();
        Assert.InRange(s.Server.Files.FreeSpace(s.Dir), 1, long.MaxValue);
    }

    [Fact]
    public async Task A_transfer_belongs_to_its_device()
    {
        await using var s = await TestServer.StartAsync();
        string a = await s.PairAsync("A"), b = await s.PairAsync("B");
        await using var ca = await s.ConnectAsync(a);
        await using var cb = await s.ConnectAsync(b);
        string id = await OfferAsync(ca, "a.txt", 1);
        using (var r = await PutAsync(s, b, id, new ByteArrayContent([1]))) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        string path = Path.Combine(s.Dir, "x.txt");
        File.WriteAllText(path, "for A");
        s.Server.Files.OfferLocalFile(path, s.Server.Devices.All.Single(d => d.Name == "A").Id);
        string offered = (await ca.WaitForAsync("file_offer")).GetProperty("transfer").GetString()!;
        cb.Send(new { type = "file_accept", transfer = offered });
        await cb.WaitForErrorAsync("not_found");
        using (var r = await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{offered}", b))) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.DoesNotContain(cb.Received, m => m.GetProperty("type").GetString() == "file_offer");
    }

    [Fact]
    public async Task The_pc_sends_a_file_to_the_app()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        string path = Path.Combine(s.Dir, "árvíz \"1\".bin".Replace("\"", OperatingSystem.IsWindows() ? "" : "\""));
        byte[] data = RandomNumberGenerator.GetBytes(500_000);
        File.WriteAllBytes(path, data);
        // Offered while the phone is away.
        s.Server.Files.OfferLocalFile(path, s.Server.Devices.All.Single().Id);
        await using var c = await s.ConnectAsync(token);
        var offer = await c.WaitForAsync("file_offer");
        Assert.Equal(500_000, offer.GetProperty("size").GetInt64());
        string id = offer.GetProperty("transfer").GetString()!;
        Assert.Equal(data, await (await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}", token))).Content.ReadAsByteArrayAsync());
        using var hash = await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}/hash", token));
        Assert.Contains(Sha(data), await hash.Content.ReadAsStringAsync());
        Assert.True(File.Exists(path));
        using var again = await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}", token));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task A_browser_download_uses_a_ticket_that_works_once()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        string path = Path.Combine(s.Dir, "a b.txt");
        File.WriteAllText(path, "content");
        for (int round = 0; round < 2; round++) s.Server.Files.OfferLocalFile(path, s.Server.Devices.All.Single().Id);
        string id = (await c.WaitForAsync("file_offer")).GetProperty("transfer").GetString()!;
        string other = (await c.WaitForAsync("file_offer")).GetProperty("transfer").GetString()!;
        c.Send(new { type = "file_accept", transfer = id });
        string ticket = (await c.WaitForAsync("file_ready")).GetProperty("ticket").GetString()!;
        c.Send(new { type = "file_accept", transfer = other });
        string second = (await c.WaitForAsync("file_ready")).GetProperty("ticket").GetString()!;
        // A ticket opens only its own file, and trying uses it up.
        using (var r = await s.Http.GetAsync(s.Url($"/api/files/{id}?ticket={second}"))) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        using (var r = await s.Http.GetAsync(s.Url($"/api/files/{other}?ticket={second}"))) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        using (var r = await s.Http.GetAsync(s.Url($"/api/files/{id}?ticket={ticket}")))
        {
            Assert.Equal("content", await r.Content.ReadAsStringAsync());
            Assert.Equal("a b.txt", r.Content.Headers.ContentDisposition!.FileNameStar);
        }
        using (var r = await s.Http.GetAsync(s.Url($"/api/files/{id}?ticket={ticket}"))) Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task A_changed_file_is_not_sent()
    {
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        string path = Path.Combine(s.Dir, "a.txt");
        File.WriteAllText(path, "old");
        s.Server.Files.OfferLocalFile(path, s.Server.Devices.All.Single().Id);
        string id = (await c.WaitForAsync("file_offer")).GetProperty("transfer").GetString()!;
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        using var r = await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}", token));
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Offers_expire_after_a_day()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var s = await TestServer.StartAsync(t => t.Clock = clock);
        string token = await s.PairAsync();
        string path = Path.Combine(s.Dir, "a.txt");
        File.WriteAllText(path, "x");
        s.Server.Files.OfferLocalFile(path, s.Server.Devices.All.Single().Id);
        clock.Advance(TimeSpan.FromHours(23));
        await using (var c = await s.ConnectAsync(token)) await c.WaitForAsync("file_offer");
        clock.Advance(TimeSpan.FromHours(2));
        s.Server.Files.DropExpired();
        await using var later = await s.ConnectAsync(token);
        await later.SettleAsync();
        Assert.DoesNotContain(later.Received, m => m.GetProperty("type").GetString() == "file_offer");
    }

    [Fact]
    public async Task A_file_can_go_from_one_device_to_another()
    {
        await using var s = await TestServer.StartAsync();
        string a = await s.PairAsync("Browser"), b = await s.PairAsync("Phone");
        await using var ca = await s.ConnectAsync(a);
        await using var cb = await s.ConnectAsync(b);
        var target = ca.Welcome.GetProperty("features").GetProperty("files").GetProperty("devices")[0];
        Assert.Equal("Phone", target.GetProperty("name").GetString());
        byte[] data = [1, 2, 3];
        string id = await OfferAsync(ca, "a.bin", 3, target.GetProperty("id").GetString());
        (await PutAsync(s, a, id, new ByteArrayContent(data))).Dispose();
        (await FinishAsync(s, a, id, null)).Dispose();
        Assert.Equal("Browser", (await cb.WaitForAsync("file_offer")).GetProperty("from").GetString());
        Assert.Equal(data, await (await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}", b))).Content.ReadAsByteArrayAsync());
        (await s.Http.SendAsync(s.Request(HttpMethod.Get, $"/api/files/{id}/hash", b))).Dispose();
        Assert.Empty(Directory.EnumerateFiles(s.Paths.SpoolDir));
        Assert.False(Directory.Exists(s.Config.FilesDir));
    }

    [Fact]
    public async Task One_device_cannot_bury_another_in_offers()
    {
        await using var s = await TestServer.StartAsync();
        string a = await s.PairAsync("A"), b = await s.PairAsync("B");
        await using var ca = await s.ConnectAsync(a);
        string to = s.Server.Devices.All.Single(d => d.Name == "B").Id;
        for (int i = 0; i < 200; i++)
        {
            string id = await OfferAsync(ca, "x", 0, to);
            (await PutAsync(s, a, id, new ByteArrayContent([]))).Dispose();
            (await FinishAsync(s, a, id, null)).Dispose();
        }
        ca.Send(new { type = "file_offer", name = "x", size = 0, to });
        await ca.WaitForErrorAsync("busy");
        await using var cb = await s.ConnectAsync(b);
        await TestServer.Until(() => cb.Received.Count(m => m.GetProperty("type").GetString() == "file_offer") == 200);
    }

    /// <summary>More than 2 GB, which breaks 32-bit sizes, with the touchpad in use meanwhile.</summary>
    [Fact]
    public async Task A_huge_file_uses_little_memory_and_does_not_slow_down_input()
    {
        const long size = 2L * 1024 * 1024 * 1024 + 12345;
        await using var s = await TestServer.StartAsync();
        string token = await s.PairAsync();
        await using var c = await s.ConnectAsync(token);
        string id = await OfferAsync(c, "huge.bin", size);
        long before = Process.GetCurrentProcess().WorkingSet64, peak = 0;
        var put = PutAsync(s, token, id, new SlowBody(size, long.MaxValue, Task.CompletedTask));
        var delays = new List<long>();
        for (int i = 1; !put.IsCompleted; i++)
        {
            var clock = Stopwatch.StartNew();
            c.Send(new { type = "mouse_move", dx = i, dy = 0 });
            await s.WaitForCallAsync($"move {i} 0");
            delays.Add(clock.ElapsedMilliseconds);
            peak = Math.Max(peak, Process.GetCurrentProcess().WorkingSet64);
            await Task.Delay(20);
        }
        using (var r = await put) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await FinishAsync(s, token, id, null)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(size, new FileInfo(Path.Combine(s.Config.FilesDir!, "huge.bin")).Length);
        delays.Sort();
        Assert.InRange(delays[delays.Count * 95 / 100], 0, 150);
        // Tests run side by side, so this leaves room for the others; the file itself is ten times larger.
        Assert.InRange(peak - before, long.MinValue, 250_000_000);
    }
}
