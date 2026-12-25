using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Wiremote.Net;
using Wiremote.Security;

namespace Wiremote.Tests;

/// <summary>Starts the test host as its own process and drives it with the real command line.</summary>
public sealed partial class CliTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wiremote-cli-").FullName;
    private readonly StringBuilder _log = new();
    private Process _host = null!;

    private static ProcessStartInfo Host(params string[] args) => new(Path.Combine(AppContext.BaseDirectory, "Wiremote.TestHost" + (OperatingSystem.IsWindows() ? ".exe" : "")), args)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
    };

    private string LogText { get { lock (_log) return _log.ToString(); } }

    public async ValueTask InitializeAsync()
    {
        _host = Process.Start(Host("--data-dir", _dir))!;
        _host.OutputDataReceived += (_, e) => { lock (_log) _log.AppendLine(e.Data); };
        _host.ErrorDataReceived += (_, e) => { lock (_log) _log.AppendLine(e.Data); };
        _host.BeginOutputReadLine();
        _host.BeginErrorReadLine();
        await TestServer.Until(() => LogText.Contains("is running on port"), () => LogText);
    }

    public ValueTask DisposeAsync()
    {
        _host.Kill(true);
        _host.WaitForExit();
        Directory.Delete(_dir, true);
        return ValueTask.CompletedTask;
    }

    private async Task<(int Code, string Text)> CliAsync(params string[] args)
    {
        using var p = Process.Start(Host(["cli", .. args, "--data-dir", _dir]))!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return (p.ExitCode, await output + await error);
    }

    [GeneratedRegex(@"https://\S+/#\S+")] private static partial Regex Link();

    [Fact]
    public async Task Pair_list_allow_send_and_revoke()
    {
        Assert.Contains("No device is paired", (await CliAsync("devices")).Text);

        using var pair = Process.Start(Host("cli", "pair", "--data-dir", _dir))!;
        var text = new StringBuilder();
        while (!Link().IsMatch(text.ToString())) text.AppendLine(await pair.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        var link = new Uri(Link().Match(text.ToString()).Value);
        string code = Base32.Normalize(link.Fragment[1..])[..8];
        using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        using (var r = await http.PostAsync(new Uri(link, "/api/pair"), new StringContent($$"""{"type":"pair","protocol":2,"code":"{{code}}","name":"My phone"}""")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("Paired with \"My phone\"", await pair.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        string list = (await CliAsync("devices")).Text;
        Assert.Contains("My phone", list);
        Assert.DoesNotContain("free-form", list);
        Assert.Equal(0, (await CliAsync("devices", "allow-shell", "my phone")).Code);
        Assert.Contains("free-form commands on", (await CliAsync("devices")).Text);
        Assert.Equal(0, (await CliAsync("devices", "deny-shell", "My phone")).Code);

        string file = Path.Combine(_dir, "to send.txt");
        await File.WriteAllTextAsync(file, "x");
        Assert.Contains("kept for 24 hours", (await CliAsync("send", file)).Text);
        Assert.Equal(1, (await CliAsync("send", file + "missing")).Code);
        Assert.Equal(1, (await CliAsync("send", _dir)).Code);

        Assert.Contains("nobody", (await CliAsync("status")).Text);
        Assert.Equal(1, (await CliAsync("devices", "revoke", "someone else")).Code);
        Assert.Equal(0, (await CliAsync("devices", "revoke", "My phone")).Code);
        Assert.Contains("No device is paired", (await CliAsync("devices")).Text);
        // Neither the code nor the link reaches the log.
        Assert.DoesNotContain(code, Base32.Normalize(LogText));
    }

    [Fact]
    public async Task Cancelling_the_cli_closes_the_window()
    {
        var pair = Process.Start(Host("cli", "pair", "--data-dir", _dir))!;
        string line;
        do line = (await pair.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        while (!Link().IsMatch(line));
        pair.Kill();
        await pair.WaitForExitAsync();
        await Task.Delay(500);
        var link = new Uri(Link().Match(line).Value);
        using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        using var r = await http.PostAsync(new Uri(link, "/api/pair"),
            new StringContent($$"""{"type":"pair","protocol":2,"code":"{{Base32.Normalize(link.Fragment[1..])[..8]}}","name":"Late"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task A_second_server_on_the_same_data_does_not_start()
    {
        using var second = Process.Start(Host("--data-dir", _dir))!;
        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, second.ExitCode);
        Assert.Contains("already running", await second.StandardError.ReadToEndAsync());
    }

    [Theory, InlineData("nonsense"), InlineData("--nonsense"), InlineData("devices", "destroy"), InlineData("serve", "--port", "x")]
    public async Task Wrong_usage_is_explained(params string[] args) => Assert.Equal(2, (await CliAsync(args)).Code);

    [Fact]
    public async Task The_control_channel_is_private()
    {
        if (OperatingSystem.IsWindows()) return; // enforced by CurrentUserOnly
        await CliAsync("status");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "control.sock")));
    }
}

public sealed class UnitTests
{
    [Fact]
    public void Base32_round_trip_forgives_typing_mistakes()
    {
        Assert.Equal("00000000", Base32.Encode(new byte[5], 8));
        Assert.Equal("ZZZZZZZZ", Base32.Encode([255, 255, 255, 255, 255], 8));
        Assert.Equal("01HF", Base32.Normalize("oi-h f"));
    }

    [Fact]
    public void Config_is_read_with_comments_and_checked()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ // comment\n \"port\": 9000, \"maxFileBytes\": 5, }");
            var c = ServerConfig.Load(path);
            Assert.Equal(9000, c.Port);
            Assert.Equal(5, c.MaxFileBytes);
            foreach (var bad in new[] { "{\"port\":0}", "{\"port\":\"x\"}", "{", "{\"commandTimeoutSeconds\":0}" })
            {
                File.WriteAllText(path, bad);
                Assert.Contains(path, Assert.Throws<InvalidDataException>(() => ServerConfig.Load(path)).Message);
            }
        }
        finally { File.Delete(path); }
    }

    private static byte[] Question(string name, ushort type, ushort id = 7)
    {
        var m = new List<byte> { (byte)(id >> 8), (byte)id, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var l in name.Split('.')) { m.Add((byte)l.Length); m.AddRange(Encoding.UTF8.GetBytes(l)); }
        m.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return [.. m];
    }

    [Fact]
    public void Discovery_answers_only_questions_about_us()
    {
        using var d = Discovery.ForTest("My.PC", 8765, "ABCDEFGH12345678JKMN");
        Assert.True(d.Asks(Question("_wiremote._tcp.local", 12), out ushort id));
        Assert.Equal(7, id);
        Assert.True(d.Asks(Question("_WIREMOTE._tcp.LOCAL", 255), out _));
        Assert.True(d.Asks(Question("My PC._wiremote._tcp.local", 33), out _));
        Assert.True(d.Asks(Question("wiremote-abcdefgh.local", 1), out _));
        Assert.False(d.Asks(Question("_http._tcp.local", 12), out _));
        Assert.False(d.Asks(Question("_wiremote._tcp.local", 1), out _));
        byte[] answer = d.BuildAnswer(IPAddress.Parse("192.168.1.5"), 0);
        Assert.False(d.Asks(answer, out _));
        string text = Encoding.Latin1.GetString(answer);
        Assert.Contains("My PC", text);
        Assert.Contains("id=ABCDEFGH12345678JKMN", text);
        Assert.EndsWith("\u0004À¨\u0001\u0005", text);
    }

    [Fact]
    public void Discovery_survives_hostile_packets()
    {
        using var d = Discovery.ForTest("PC", 1, "ABCDEFGH");
        // A name that points at itself.
        byte[] loop = [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1];
        Assert.False(d.Asks(loop, out _));
        var random = new Random(1);
        for (int i = 0; i < 20_000; i++)
        {
            var packet = new byte[random.Next(60)];
            random.NextBytes(packet);
            if (packet.Length > 5) (packet[2], packet[4], packet[5]) = (0, 0, 3);
            d.Asks(packet, out _);
        }
    }
}
