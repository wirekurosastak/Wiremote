using System.Diagnostics;
using System.Text.Json;
using Wiremote.Platform;

namespace Wiremote.Tests;

/// <summary>Runs real, harmless programs.</summary>
public sealed class CommandTests
{
    private static readonly bool Windows = OperatingSystem.IsWindows();

    private static void Save(TestServer t, params object[] commands) =>
        File.WriteAllText(t.Paths.CommandsFile, "// my commands\n" + JsonSerializer.Serialize(commands, ServerConfig.Json));

    private static object Shell(string id, string line, object? more = null)
    {
        var d = new Dictionary<string, object>
        {
            ["id"] = id, ["name"] = "Name of " + id, ["program"] = Windows ? "cmd" : "sh", ["args"] = Windows ? new[] { "/d", "/c", line } : ["-c", line],
        };
        foreach (var p in more?.GetType().GetProperties() ?? []) d[p.Name] = p.GetValue(more)!;
        return d;
    }

    private static async Task<TestClient> AllowShellAsync(TestServer s)
    {
        var c = await s.PairAndConnectAsync();
        s.Server.Devices.SetAllowShell(s.Server.Devices.All.Single().Id, true);
        Assert.True((await c.WaitForAsync("welcome", m => m.GetProperty("features").GetProperty("commands").GetProperty("shell").GetBoolean())).ValueKind != JsonValueKind.Undefined);
        return c;
    }

    private static string Output(TestClient c, string run, string? stream = null) => string.Concat(c.Received
        .Where(m => m.GetProperty("type").GetString() == "run_output" && m.GetProperty("run").GetString() == run && (stream == null || m.GetProperty("stream").GetString() == stream))
        .Select(m => m.GetProperty("text").GetString()));

    private static async Task<string> StartAsync(TestClient c, object message)
    {
        c.Send(message);
        return (await c.WaitForAsync("run_started")).GetProperty("run").GetString()!;
    }

    private static Task<JsonElement> EndAsync(TestClient c, string run, int seconds = 15) =>
        c.WaitForAsync("run_ended", m => m.GetProperty("run").GetString() == run, seconds);

    /// <summary>A line that prints its text and then waits for a long time.</summary>
    private static string PrintAndWait(string text) => Windows ? $"echo {text}& ping -n 60 127.0.0.1 >nul" : $"echo {text}; sleep 60";

    [Fact]
    public async Task The_phone_sees_names_but_not_programs()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("a", "echo secret-argument", new { confirm = true })));
        await using var c = await s.PairAndConnectAsync();
        var list = await c.WaitForAsync("commands");
        Assert.Equal("""[{"id":"a","name":"Name of a","confirm":true,"detached":false}]""", list.GetProperty("commands").GetRawText());
        Assert.DoesNotContain(c.Received, m => m.GetRawText().Contains("secret-argument"));
    }

    [Fact]
    public async Task Success_streams_both_outputs_and_the_exit_code()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("ok", "echo out& echo err 1>&2".Replace("&", Windows ? "&" : ";").Replace(">;1", ">&1").Replace("1>;2", "1>&2"))));
        await using var c = await s.PairAndConnectAsync();
        string run = await StartAsync(c, new { type = "run_saved", id = 3, command = "ok" });
        var end = await EndAsync(c, run);
        Assert.Equal("exited", end.GetProperty("outcome").GetString());
        Assert.Equal(0, end.GetProperty("exitCode").GetInt32());
        Assert.Equal("out", Output(c, run, "out").Trim());
        Assert.Equal("err", Output(c, run, "err").Trim());
    }

    [Fact]
    public async Task Failure_reports_the_exit_code()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("bad", "exit 7")));
        await using var c = await s.PairAndConnectAsync();
        var end = await EndAsync(c, await StartAsync(c, new { type = "run_saved", command = "bad" }));
        Assert.Equal(7, end.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task A_missing_program_is_reported()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, new { id = "x", name = "X", program = "/does/not/exist" }));
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "run_saved", command = "x" });
        await c.WaitForErrorAsync("failed");
    }

    [Fact]
    public async Task Arguments_are_not_interpreted()
    {
        if (Windows) return; // needs a program that prints its arguments
        await using var s = await TestServer.StartAsync(t => Save(t, new { id = "x", name = "X", program = "printf", args = new[] { "%s|", "$(id)", "a b", ";ls", "" } }));
        await using var c = await s.PairAndConnectAsync();
        string run = await StartAsync(c, new { type = "run_saved", command = "x" });
        await EndAsync(c, run);
        Assert.Equal("$(id)|a b|;ls||", Output(c, run));
    }

    [Fact]
    public async Task A_command_that_asks_first_needs_the_confirmation()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("ask", "echo hi", new { confirm = true })));
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "run_saved", command = "ask" });
        await c.WaitForErrorAsync("not_allowed");
        await EndAsync(c, await StartAsync(c, new { type = "run_saved", command = "ask", confirmed = true }));
    }

    [Fact]
    public async Task A_detached_command_is_started_and_forgotten()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, new { id = "d", name = "D", program = "steam", args = new[] { "-silent" }, detached = true }));
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "run_saved", id = 4, command = "d" });
        await c.WaitForAsync("done");
        Assert.Contains("detached steam -silent", s.Pc.Calls);
    }

    [Fact]
    public async Task A_timeout_ends_the_command()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("slow", PrintAndWait("start"), new { timeoutSeconds = 1 })));
        await using var c = await s.PairAndConnectAsync();
        string run = await StartAsync(c, new { type = "run_saved", command = "slow" });
        var end = await EndAsync(c, run);
        Assert.Equal("timeout", end.GetProperty("outcome").GetString());
        Assert.False(end.TryGetProperty("exitCode", out _));
        Assert.Equal("start", Output(c, run).Trim());
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Cancel_ends_all_child_processes(bool useDefaultLauncher)
    {
        // The second round forces the way without systemd.
        if (Windows && !useDefaultLauncher) return;
        await using var s = await TestServer.StartAsync(services: p => p.Services(useDefaultLauncher ? null : OtherLauncher()));
        await using var c = await AllowShellAsync(s);
        string marker = Path.Combine(s.Dir, "alive");
        // A grandchild that keeps writing a file. It must stop too.
        string line = Windows
            ? $"echo go& start /b cmd /c \"for /l %i in (1,1,600) do @(echo x>>\"{marker}\"& ping -n 1 -w 100 127.0.0.1 >nul)\" & ping -n 60 127.0.0.1 >nul"
            : $"echo go; (sh -c 'while :; do echo x >> \"{marker}\"; sleep 0.05; done' &) ; {(useDefaultLauncher && HasSystemd() ? $"setsid -f sh -c 'while :; do echo x >> \"{marker}\"; sleep 0.05; done';" : "")} sleep 60";
        string run = await StartAsync(c, new { type = "run_shell", line });
        await TestServer.Until(() => File.Exists(marker) && new FileInfo(marker).Length > 4);
        c.Send(new { type = "run_cancel", run });
        Assert.Equal("cancelled", (await EndAsync(c, run)).GetProperty("outcome").GetString());
        await Task.Delay(300);
        long size = new FileInfo(marker).Length;
        await Task.Delay(600);
        Assert.Equal(size, new FileInfo(marker).Length);
    }

    private static IProcessLauncher OtherLauncher() =>
#if WINDOWS
        NativePlatform.CreateLauncher();
#else
        new LinuxLauncher(useSystemd: false);
#endif

    private static bool HasSystemd() => !Windows && Process.Start(new ProcessStartInfo("systemctl", ["--user", "show", "--property=Version"]) { RedirectStandardOutput = true, RedirectStandardError = true })!
        .StandardOutput.ReadToEnd().Length > 0;

    [Fact]
    public async Task A_program_that_ignores_the_stop_signal_is_killed()
    {
        if (Windows) return;
        await using var s = await TestServer.StartAsync();
        await using var c = await AllowShellAsync(s);
        string run = await StartAsync(c, new { type = "run_shell", line = "trap '' TERM; echo go; while :; do sleep 1; done" });
        await TestServer.Until(() => Output(c, run).Contains("go"));
        c.Send(new { type = "run_cancel", run });
        Assert.Equal("cancelled", (await EndAsync(c, run)).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Huge_output_is_cut_off_and_does_not_hang()
    {
        await using var s = await TestServer.StartAsync(t => t.Config.CommandMaxOutputBytes = 100_000);
        await using var c = await AllowShellAsync(s);
        string line = Windows ? "for /l %i in (1,1,20000) do @echo 0123456789012345678901234567890123456789" : "head -c 50000000 /dev/zero | tr '\\0' x; echo; echo end 1>&2";
        string run = await StartAsync(c, new { type = "run_shell", line });
        var end = await EndAsync(c, run, seconds: 60);
        Assert.Equal(0, end.GetProperty("exitCode").GetInt32());
        Assert.InRange(Output(c, run, "out").Length + Output(c, run, "err").Length, 90_000, 100_000);
        Assert.Contains("Output limit", Output(c, run, "notice"));
    }

    [Fact]
    public async Task Unicode_output_survives()
    {
        if (Windows) return; // the console code page of the test runner differs
        await using var s = await TestServer.StartAsync();
        await using var c = await AllowShellAsync(s);
        string run = await StartAsync(c, new { type = "run_shell", line = "printf 'árvíz '; for i in $(seq 3000); do printf '日😀'; done" });
        await EndAsync(c, run);
        Assert.Equal("árvíz " + string.Concat(Enumerable.Repeat("日😀", 3000)), Output(c, run));
    }

    [Fact]
    public async Task A_command_survives_a_disconnect_and_is_not_started_again()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("job", Windows ? "echo one& ping -n 3 127.0.0.1 >nul& echo two" : "echo one; sleep 1.5; echo two")));
        string token = await s.PairAsync();
        string run;
        await using (var c = await s.ConnectAsync(token))
        {
            run = await StartAsync(c, new { type = "run_saved", command = "job" });
            await TestServer.Until(() => Output(c, run).Contains("one"));
            c.Abort();
        }
        await using var again = await s.ConnectAsync(token);
        var runs = (await again.WaitForAsync("runs")).GetProperty("runs");
        Assert.Equal(1, runs.GetArrayLength());
        Assert.Equal(run, runs[0].GetProperty("run").GetString());
        Assert.Contains("one", runs[0].GetProperty("output").GetString());
        Assert.False(runs[0].TryGetProperty("outcome", out _));
        Assert.Equal(0, (await EndAsync(again, run)).GetProperty("exitCode").GetInt32());
        Assert.Contains("two", Output(again, run));
        again.Send(new { type = "run_list" });
        Assert.Equal(1, (await again.WaitForAsync("runs")).GetProperty("runs").GetArrayLength());
        Assert.Single(File.ReadAllLines(s.Paths.AuditFile));
    }

    [Fact]
    public async Task Devices_cannot_see_or_stop_each_others_commands()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("job", PrintAndWait("private"))));
        await using var a = await s.PairAndConnectAsync("A");
        await using var b = await s.PairAndConnectAsync("B");
        string run = await StartAsync(a, new { type = "run_saved", command = "job" });
        await TestServer.Until(() => Output(a, run).Contains("private"));
        b.Send(new { type = "run_cancel", run });
        await b.WaitForErrorAsync("not_found");
        Assert.DoesNotContain(b.Received, m => m.GetRawText().Contains("private"));
        // Revoking the device ends its command.
        s.Server.Devices.Remove(s.Server.Devices.All.Single(d => d.Name == "A").Id);
        await TestServer.Until(() => File.Exists(s.Paths.AuditFile) && File.ReadAllText(s.Paths.AuditFile).Contains("cancelled"));
    }

    [Fact]
    public async Task Only_a_few_commands_run_at_once()
    {
        await using var s = await TestServer.StartAsync(t => { t.Config.CommandMaxConcurrent = 2; Save(t, Shell("job", PrintAndWait("x"))); });
        await using var c = await s.PairAndConnectAsync();
        string first = await StartAsync(c, new { type = "run_saved", command = "job" });
        await StartAsync(c, new { type = "run_saved", command = "job" });
        c.Send(new { type = "run_saved", command = "job" });
        await c.WaitForErrorAsync("busy");
        c.Send(new { type = "run_cancel", run = first });
        await EndAsync(c, first);
        await StartAsync(c, new { type = "run_saved", command = "job" });
    }

    [Fact]
    public async Task Free_form_is_refused_unless_the_pc_allowed_it()
    {
        await using var s = await TestServer.StartAsync();
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "run_shell", line = "echo no" });
        await c.WaitForErrorAsync("not_allowed");
        string id = s.Server.Devices.All.Single().Id;
        s.Server.Devices.SetAllowShell(id, true);
        await EndAsync(c, await StartAsync(c, new { type = "run_shell", line = "echo yes" }));
        // Taking it away works at once, without a reconnect.
        s.Server.Devices.SetAllowShell(id, false);
        c.Send(new { type = "run_shell", line = "echo no" });
        await c.WaitForErrorAsync("not_allowed");
        Assert.DoesNotContain(c.Received, m => m.GetProperty("type").GetString() == "run_output" && m.GetProperty("text").GetString()!.Contains("no"));
    }

    [Fact]
    public async Task Nothing_runs_as_administrator()
    {
        await using var s = await TestServer.StartAsync(t => { t.Pc.IsElevated = true; Save(t, Shell("a", "echo a")); });
        await using var c = await s.PairAndConnectAsync();
        s.Server.Devices.SetAllowShell(s.Server.Devices.All.Single().Id, true);
        c.Send(new { type = "run_saved", command = "a" });
        await c.WaitForErrorAsync("not_allowed");
        c.Send(new { type = "run_shell", line = "echo a" });
        await c.WaitForErrorAsync("not_allowed");
    }

    [Fact]
    public async Task The_audit_log_has_no_output_and_no_free_form_text()
    {
        await using var s = await TestServer.StartAsync(t => Save(t, Shell("ok", "echo output-secret")));
        await using var c = await AllowShellAsync(s);
        await EndAsync(c, await StartAsync(c, new { type = "run_saved", command = "ok" }));
        await EndAsync(c, await StartAsync(c, new { type = "run_shell", line = "echo typed-command; exit 3".Replace(";", Windows ? "&" : ";") }));
        await TestServer.Until(() => File.ReadAllLines(s.Paths.AuditFile).Length == 2);
        string log = File.ReadAllText(s.Paths.AuditFile);
        Assert.Contains("\"command\":\"ok\"", log);
        Assert.Contains("\"exitCode\":3", log);
        Assert.Contains("free-form", log);
        Assert.DoesNotContain("output-secret", log);
        Assert.DoesNotContain("typed-command", log);
        Assert.False(LogCapture.Contains("typed-command"));
        // Without a description, systemd would note the whole command line in the journal.
        var info = NativePlatform.CreateLauncher().Shell("x", "echo hi");
        if (info.FileName == "systemd-run") Assert.Contains("--description=Wiremote command", info.ArgumentList);
    }

    [Fact]
    public async Task Stopping_the_server_stops_its_commands()
    {
        var s = await TestServer.StartAsync();
        await using var c = await AllowShellAsync(s);
        string marker = Path.Combine(s.Dir, "alive");
        string line = Windows ? $"for /l %i in (1,1,600) do @(echo x>>\"{marker}\"& ping -n 1 -w 100 127.0.0.1 >nul)" : $"while :; do echo x >> \"{marker}\"; sleep 0.05; done";
        await StartAsync(c, new { type = "run_shell", line });
        await TestServer.Until(() => File.Exists(marker));
        await s.Server.DisposeAsync();
        long size = new FileInfo(marker).Length;
        await Task.Delay(500);
        Assert.Equal(size, new FileInfo(marker).Length);
        await s.RestartAsync();
        await s.DisposeAsync();
    }

    [Theory]
    [InlineData("""[{"id":"a","name":"A"}]""")]
    [InlineData("""[{"id":"a","name":"A","program":"x"},{"id":"a","name":"B","program":"y"}]""")]
    [InlineData("""[{"id":"","name":"A","program":"x"}]""")]
    [InlineData("""{"oops":1}""")]
    [InlineData("""[{""")]
    public async Task A_broken_commands_file_is_reported_and_runs_nothing(string json)
    {
        await using var s = await TestServer.StartAsync(t => File.WriteAllText(t.Paths.CommandsFile, json));
        await using var c = await s.PairAndConnectAsync();
        var list = await c.WaitForAsync("commands");
        Assert.Equal(0, list.GetProperty("commands").GetArrayLength());
        Assert.Contains("commands.json", list.GetProperty("problem").GetString());
        c.Send(new { type = "run_saved", command = "a" });
        await c.WaitForErrorAsync("failed");
    }
}
