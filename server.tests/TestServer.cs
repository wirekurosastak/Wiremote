using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;
using Wiremote.TestHost;

[assembly: AssemblyFixture(typeof(Wiremote.Tests.LogCapture))]

namespace Wiremote.Tests;

/// <summary>The real server on a free loopback port, with a temporary folder and a fake operating system.</summary>
public sealed class TestServer : IAsyncDisposable
{
    public readonly string Dir = Directory.CreateTempSubdirectory("wiremote-test-").FullName;
    public readonly FakePlatform Pc = new();
    public readonly ServerConfig Config;
    public readonly AppPaths Paths;
    public WiremoteServer Server { get; private set; } = null!;
    public FakeTimeProvider? Clock;
    public readonly HttpClient Http;
    private Func<FakePlatform, PlatformServices> _services = p => p.Services();

    private TestServer()
    {
        Paths = new AppPaths(Path.Combine(Dir, "config"), Path.Combine(Dir, "data"), Path.Combine(Dir, "state"));
        Config = new ServerConfig { Port = 0, LoopbackOnly = true, Discovery = false, Name = "Test PC", FilesDir = Path.Combine(Dir, "files") };
        Http = NewHttp();
    }

    public HttpClient NewHttp() => new(new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Pin } });

    public static async Task<TestServer> StartAsync(Action<TestServer>? configure = null, Func<FakePlatform, PlatformServices>? services = null)
    {
        var t = new TestServer();
        if (services != null) t._services = services;
        t.Paths.Create();
        configure?.Invoke(t);
        await t.RestartAsync();
        return t;
    }

    public async Task RestartAsync()
    {
        if (Server != null) await Server.DisposeAsync();
        Server = new WiremoteServer(Config, Paths, _services(Pc), Clock);
        await Server.StartAsync();
        Http.CancelPendingRequests();
    }

    private bool Pin(object _, X509Certificate? c, X509Chain? __, SslPolicyErrors ___) =>
        c != null && c.GetRawCertData().AsSpan().SequenceEqual(Server.Certificate.Certificate.RawData);

    public Uri Url(string path) => new($"https://127.0.0.1:{Server.Port}{path}");

    /// <summary>Pairs like the app does and returns the token.</summary>
    public async Task<string> PairAsync(string name = "Phone", string? install = null)
    {
        var (code, _) = Server.Pairing.Open(CancellationToken.None);
        using var response = await PostPairAsync(code, name, install);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
    }

    public Task<HttpResponseMessage> PostPairAsync(string code, string name = "Phone", string? install = null, int protocol = Wire.Version) =>
        Http.PostAsJsonAsync(Url("/api/pair"), new { type = "pair", protocol, code, name, install });

    public async Task<TestClient> OpenSocketAsync(string? origin = null, string? host = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = Pin;
        if (origin != null) ws.Options.SetRequestHeader("Origin", origin);
        if (host != null) ws.Options.SetRequestHeader("Host", host);
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{Server.Port}/ws"), CancellationToken.None);
        return new TestClient(ws);
    }

    /// <summary>Connects with a token and waits for the welcome.</summary>
    public async Task<TestClient> ConnectAsync(string token)
    {
        var c = await OpenSocketAsync();
        c.Send(new { type = "hello", protocol = Wire.Version, token });
        c.Welcome = await c.WaitForAsync("welcome");
        return c;
    }

    public async Task<TestClient> PairAndConnectAsync(string name = "Phone") => await ConnectAsync(await PairAsync(name));

    public HttpRequestMessage Request(HttpMethod method, string path, string? token)
    {
        var r = new HttpRequestMessage(method, Url(path));
        if (token != null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return r;
    }

    public async Task WaitForCallAsync(string call) =>
        await Until(() => Pc.Calls.Contains(call), () => $"\"{call}\" was not called. Calls: {string.Join(" | ", Pc.Calls)}");

    public static async Task Until(Func<bool> condition, Func<string>? message = null, int seconds = 10)
    {
        long end = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            if (Environment.TickCount64 > end) Assert.Fail(message?.Invoke() ?? "Timed out");
            await Task.Delay(10);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Server.DisposeAsync();
        Directory.Delete(Dir, recursive: true);
    }
}

/// <summary>A device's end of the socket. Collects every message it gets.</summary>
public sealed class TestClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly List<JsonElement> _received = [];
    private readonly Task _reader;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private int _position;

    public JsonElement Welcome;
    public bool IsClosed { get; private set; }
    public IReadOnlyList<JsonElement> Received { get { lock (_received) return [.. _received]; } }

    public TestClient(ClientWebSocket ws)
    {
        _ws = ws;
        _reader = Task.Run(ReadAsync);
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (true)
            {
                var r = await _ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                lock (_received) _received.Add(JsonDocument.Parse(message.ToArray()).RootElement);
                message.SetLength(0);
            }
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        IsClosed = true;
    }

    public void Send(object message) => SendText(JsonSerializer.Serialize(message));

    public void SendText(string text)
    {
        _sending.Wait();
        try { _ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult(); }
        finally { _sending.Release(); }
    }

    /// <summary>The next message of this type that was not waited for yet.</summary>
    public async Task<JsonElement> WaitForAsync(string type, Func<JsonElement, bool>? where = null, int seconds = 10)
    {
        long end = Environment.TickCount64 + seconds * 1000;
        while (true)
        {
            lock (_received)
            {
                for (; _position < _received.Count; _position++)
                {
                    var m = _received[_position];
                    if (m.GetProperty("type").GetString() != type || (where != null && !where(m))) continue;
                    _position++;
                    return m;
                }
            }
            if (Environment.TickCount64 > end)
                Assert.Fail($"No \"{type}\" message arrived. Got: {string.Join(" ", Received.Select(m => m.GetRawText()))}");
            await Task.Delay(5);
        }
    }

    public Task<JsonElement> WaitForErrorAsync(string code) => WaitForAsync("error", m => m.GetProperty("code").GetString() == code);

    /// <summary>Waits until everything sent so far has been handled by the general lane.</summary>
    public async Task SettleAsync()
    {
        // An invalid request: it changes nothing, and its answer carries our id.
        int id = Interlocked.Increment(ref _settleId);
        Send(new { type = "set_brightness", id, value = "" });
        await TestServer.Until(() => Received.Any(m => m.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id));
    }

    private int _settleId = 1_000_000;

    public Task WaitForCloseAsync() => TestServer.Until(() => IsClosed, () => "The socket was not closed");

    /// <summary>Drops the connection without saying goodbye.</summary>
    public void Abort() => _ws.Abort();

    public async ValueTask DisposeAsync()
    {
        _ws.Abort();
        await _reader;
        _ws.Dispose();
    }
}

/// <summary>Collects everything the server logs during the whole test run.</summary>
public sealed class LogCapture
{
    private static readonly List<string> Lines = [];
    public LogCapture() => Log.Written += line => { lock (Lines) Lines.Add(line); };
    public static bool Contains(string text) { lock (Lines) return Lines.Any(l => l.Contains(text)); }
}
