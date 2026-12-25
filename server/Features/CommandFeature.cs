using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Features;

/// <summary>A command from commands.json. The phone only ever sees Id, Name, Confirm and Detached.</summary>
public sealed class SavedCommand
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Program { get; set; } = "";
    public string[] Args { get; set; } = [];
    public string? Cwd { get; set; }
    /// <summary>Ask before running.</summary>
    public bool Confirm { get; set; }
    /// <summary>Start and forget: no output, no time limit, no cancel.</summary>
    public bool Detached { get; set; }
    public int? TimeoutSeconds { get; set; }

    public static IReadOnlyList<SavedCommand> Load(string path)
    {
        if (!File.Exists(path)) return [];
        List<SavedCommand> all;
        try { all = JsonSerializer.Deserialize<List<SavedCommand>>(File.ReadAllText(path), ServerConfig.Json) ?? []; }
        catch (JsonException ex) { throw new InvalidDataException($"{path} is not valid: {ex.Message}"); }
        foreach (var c in all)
        {
            void Check(bool ok, string what)
            {
                if (!ok) throw new InvalidDataException($"{path}: command \"{c.Id}\": {what}");
            }
            Check(c.Id is { Length: > 0 and <= 64 }, "id must be 1 to 64 characters");
            Check(c.Name is { Length: > 0 and <= 100 }, "name must be 1 to 100 characters");
            Check(!string.IsNullOrWhiteSpace(c.Program), "program is missing");
            Check(c.Args != null && c.Args.All(a => a != null), "args must be a list of texts");
            Check(c.TimeoutSeconds is null or (>= 1 and <= 86400), "timeoutSeconds must be 1 to 86400");
            Check(all.Count(o => o.Id == c.Id) == 1, "id is used twice");
        }
        return all;
    }
}

public sealed class CommandFeature : Feature
{
    private const int TailBytes = 64 * 1024;
    private static readonly TimeSpan KeepFinished = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OutputInterval = TimeSpan.FromMilliseconds(50);

    private sealed class Run
    {
        public required string Id;
        public required string DeviceId;
        public required string Name;
        public required DateTimeOffset Started;
        public readonly CancellationTokenSource Cancel = new();
        public readonly StringBuilder Tail = new();
        public string? Outcome;
        public int? ExitCode;
        public long DurationMs;
        public DateTimeOffset? Ended;
    }

    private readonly IProcessLauncher _launcher;
    private readonly ISystemInfo _system;
    private readonly ServerConfig _config;
    private readonly string _commandsFile;
    private readonly AuditLog _audit;
    private readonly Hub _hub;
    private readonly DeviceStore _devices;
    private readonly ConcurrentDictionary<string, Run> _runs = new();
    private int _active;
    private CancellationToken _stopping;

    public CommandFeature(IProcessLauncher launcher, ISystemInfo system, ServerConfig config, AppPaths paths, Hub hub, DeviceStore devices)
    {
        _launcher = launcher;
        _system = system;
        _config = config;
        _commandsFile = paths.CommandsFile;
        _audit = new AuditLog(paths.AuditFile);
        _hub = hub;
        _devices = devices;
        // Whoever loses access must not keep something running.
        devices.Removed += id => CancelWhere(r => r.DeviceId == id);
    }

    public override void Start(CancellationToken stopping) => _stopping = stopping;

    public override IEnumerable<KeyValuePair<string, object>> Describe(Device device) =>
        [new("commands", new { problem = Problem, shell = device.AllowShell && Problem == null })];

    private string? Problem => _system.IsElevated ? "Wiremote runs as administrator, so it does not run commands." : null;

    public override void Connected(Connection connection) => Background("Commands", () =>
    {
        connection.Send(CommandList());
        connection.Send(RunList(connection.DeviceId));
    });

    private IReadOnlyList<SavedCommand> Saved()
    {
        try { return SavedCommand.Load(_commandsFile); }
        catch (InvalidDataException ex)
        {
            Log.Warn("COMMAND", ex.Message);
            throw new RequestException("failed", "commands.json on the PC has an error; see the server log");
        }
    }

    private object CommandList()
    {
        try
        {
            return new { type = "commands", commands = Saved().Select(c => new { id = c.Id, name = c.Name, confirm = c.Confirm, detached = c.Detached }) };
        }
        catch (RequestException ex)
        {
            return new { type = "commands", commands = Array.Empty<object>(), problem = ex.Message };
        }
    }

    private object RunList(string deviceId) => new
    {
        type = "runs",
        runs = _runs.Values.Where(r => r.DeviceId == deviceId).OrderBy(r => r.Started).Select(r =>
        {
            lock (r.Tail)
            {
                return new
                {
                    run = r.Id, name = r.Name, output = r.Tail.ToString(), outcome = r.Outcome, exitCode = r.ExitCode,
                    durationMs = r.Ended == null ? (long)(DateTimeOffset.UtcNow - r.Started).TotalMilliseconds : r.DurationMs,
                };
            }
        }).ToList(),
    };

    public override void Register(Router router)
    {
        router.On("command_list", (c, _) => c.Send(CommandList()));
        router.On("run_list", (c, _) => c.Send(RunList(c.DeviceId)));
        router.On("run_saved", (c, m) => RunSaved(c, m));
        router.On("run_shell", (c, m) => RunShell(c, m));
        router.On("run_cancel", (c, m) =>
        {
            // A device can only see and stop what it started itself.
            string id = m.Text("run", 64);
            if (!_runs.TryGetValue(id, out var run) || run.DeviceId != c.DeviceId || run.Outcome != null)
                throw RequestException.NotFound("this command is not running");
            run.Cancel.Cancel();
        });
    }

    private void RequireAllowed()
    {
        if (Problem is { } p) throw RequestException.NotAllowed(p);
    }

    private void RunSaved(Connection c, Message m)
    {
        RequireAllowed();
        string id = m.Text("command", 64);
        var command = Saved().FirstOrDefault(s => s.Id == id) ?? throw RequestException.NotFound("this command does not exist any more");
        if (command.Confirm && !(m.Has("confirmed") && m.Bool("confirmed")))
            throw RequestException.NotAllowed("this command needs a confirmation");
        string? cwd = command.Cwd == null ? null : Expand(command.Cwd);
        if (cwd != null && !Directory.Exists(cwd)) throw new RequestException("failed", "the working directory does not exist");

        if (command.Detached)
        {
            try { _launcher.StartDetached(command.Program, command.Args, cwd); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                _audit.Write(c, command.Id, "not started", null, 0);
                throw new RequestException("failed", "the program could not be started");
            }
            _audit.Write(c, command.Id, "detached", null, 0);
            c.Send(new { type = "done", id = m.Id });
            return;
        }
        Start(c, m, command.Name, command.Id, runId => _launcher.Tracked(runId, command.Program, command.Args, cwd),
            command.TimeoutSeconds ?? _config.CommandTimeoutSeconds);
    }

    private void RunShell(Connection c, Message m)
    {
        RequireAllowed();
        // Ask the store, not the connection: the permission may have been taken away meanwhile.
        if (_devices.Find(c.DeviceId)?.AllowShell != true) throw RequestException.NotAllowed("free-form commands are turned off for this device");
        string line = m.Text("line", 8192);
        if (line.Contains('\0')) throw RequestException.Bad("line is not valid text");
        Start(c, m, line, "(free-form)", runId => _launcher.Shell(runId, line), _config.CommandTimeoutSeconds);
    }

    private static string Expand(string path) => path.StartsWith('~')
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..] : path;

    private void Start(Connection c, Message m, string name, string auditName, Func<string, ProcessStartInfo> prepare, int timeoutSeconds)
    {
        foreach (var old in _runs.Values.Where(r => r.Ended is { } e && DateTimeOffset.UtcNow - e > KeepFinished)) _runs.TryRemove(old.Id, out _);

        if (Interlocked.Increment(ref _active) > _config.CommandMaxConcurrent)
        {
            Interlocked.Decrement(ref _active);
            throw new RequestException("busy", "too many commands are running");
        }
        var run = new Run { Id = Guid.NewGuid().ToString("N"), DeviceId = c.DeviceId, Name = name, Started = DateTimeOffset.UtcNow };
        Process process;
        try
        {
            var info = prepare(run.Id);
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            process = Process.Start(info)!;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Interlocked.Decrement(ref _active);
            _audit.Write(c, auditName, "not started", null, 0);
            throw new RequestException("failed", "the program could not be started");
        }
        _runs[run.Id] = run;
        c.Send(new { type = "run_started", id = m.Id, run = run.Id, name });
        _ = Task.Run(() => FollowAsync(run, process, timeoutSeconds, outcome =>
            _audit.Write(c, auditName, outcome, run.ExitCode, run.DurationMs)));
    }

    /// <summary>Streams the output and ends the run. The run belongs to the device, not to its connection.</summary>
    private async Task FollowAsync(Run run, Process process, int timeoutSeconds, Action<string> audit)
    {
        var clock = Stopwatch.StartNew();
        string outcome = "exited";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.Cancel.Token, _stopping);
        try
        {
            process.StandardInput.Close();
            stop.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var budget = new OutputBudget(_config.CommandMaxOutputBytes);
            var output = Task.WhenAll(
                PumpAsync(run, process.StandardOutput, "out", budget),
                PumpAsync(run, process.StandardError, "err", budget));
            try
            {
                await process.WaitForExitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                outcome = run.Cancel.IsCancellationRequested ? "cancelled" : _stopping.IsCancellationRequested ? "server stopped" : "timeout";
            }
            // Give the last output a moment, then end whatever is left: background children also hold the pipes open.
            if (outcome == "exited") await Task.WhenAny(output, Task.Delay(500, CancellationToken.None));
            _launcher.KillTree(run.Id, process);
            await Task.WhenAny(output, Task.Delay(3000, CancellationToken.None));
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            if (outcome == "exited") run.ExitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Error("COMMAND", $"Following a command failed: {ex.GetType().Name}: {ex.Message}");
            if (outcome == "exited") outcome = "failed";
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            process.Dispose();
        }
        lock (run.Tail)
        {
            run.DurationMs = clock.ElapsedMilliseconds;
            run.Outcome = outcome;
            run.Ended = DateTimeOffset.UtcNow;
        }
        audit(outcome);
        _hub.SendTo(run.DeviceId, new { type = "run_ended", run = run.Id, outcome, exitCode = run.ExitCode, durationMs = run.DurationMs });
    }

    private sealed class OutputBudget(int bytes)
    {
        private int _left = bytes;
        private int _noticed;
        /// <summary>How many of the wanted characters may still be sent.</summary>
        public int Take(int wanted)
        {
            int after = Interlocked.Add(ref _left, -wanted);
            return Math.Clamp(after + wanted, 0, wanted);
        }
        public bool ShouldNotice() => Interlocked.Exchange(ref _noticed, 1) == 0;
    }

    private async Task PumpAsync(Run run, StreamReader reader, string stream, OutputBudget budget)
    {
        var buffer = new char[16 * 1024];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                int allowed = budget.Take(n);
                if (allowed > 0) Emit(run, stream, new string(buffer, 0, allowed));
                // Keep reading, or the program would block on a full pipe.
                if (allowed < n)
                {
                    if (budget.ShouldNotice()) Emit(run, "notice", "\n[Output limit reached. The rest is not shown.]\n");
                }
                else if (n < buffer.Length) await Task.Delay(OutputInterval); // collect small pieces into fewer messages
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private void Emit(Run run, string stream, string text)
    {
        lock (run.Tail)
        {
            if (run.Outcome != null) return;
            run.Tail.Append(text);
            if (run.Tail.Length > TailBytes) run.Tail.Remove(0, run.Tail.Length - TailBytes);
            _hub.SendTo(run.DeviceId, new { type = "run_output", run = run.Id, stream, text });
        }
    }

    private void CancelWhere(Func<Run, bool> which)
    {
        foreach (var r in _runs.Values.Where(r => r.Outcome == null && which(r))) r.Cancel.Cancel();
    }

    public override void Dispose()
    {
        // The stop token has ended the runs; wait until their processes are gone.
        for (int i = 0; i < 60 && Volatile.Read(ref _active) > 0; i++) Thread.Sleep(50);
        base.Dispose();
    }
}

/// <summary>Who ran what and how it ended. Never contains output or the text of free-form commands.</summary>
public sealed class AuditLog(string path)
{
    private const long MaxBytes = 1024 * 1024;
    private readonly Lock _gate = new();

    public void Write(Connection c, string command, string outcome, int? exitCode, long durationMs)
    {
        string line = JsonSerializer.Serialize(new
        {
            time = DateTimeOffset.Now, device = c.DeviceId, deviceName = c.DeviceName, command, outcome, exitCode, durationMs,
        }) + "\n";
        lock (_gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                using var f = AppPaths.CreatePrivateFile(path, FileMode.Append);
                f.Write(Encoding.UTF8.GetBytes(line));
            }
            catch (IOException ex) { Log.Error("COMMAND", $"The audit log cannot be written: {ex.Message}"); }
        }
    }
}
