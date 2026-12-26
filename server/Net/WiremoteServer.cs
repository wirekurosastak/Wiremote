using System.Net;
using System.Security.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wiremote.Features;
using Wiremote.Platform;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Net;

/// <summary>The whole server: one TLS port with the web UI, the API and the WebSocket.</summary>
public sealed class WiremoteServer : IAsyncDisposable
{
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(10);
    private const int MaxPendingLogins = 64;
    private const int MaxPendingLoginsPerAddress = 4;

    private readonly ServerConfig _config;
    private readonly PlatformServices _platform;
    private readonly TimeProvider _time;
    private readonly RequestGuard _guard;
    private readonly FailureLimiter _limiter;
    private readonly WebUi _webUi = new(typeof(WiremoteServer).Assembly);
    private readonly Router _router = new();
    private readonly List<Feature> _features;
    private readonly CancellationTokenSource _stopping = new();
    private WebApplication? _app;
    private Discovery? _discovery;
    private readonly Lock _pendingGate = new();
    private readonly Dictionary<IPAddress, int> _pendingLogins = [];
    private readonly FailureLimiter _logLimiter;

    public Hub Hub { get; } = new();
    public DeviceStore Devices { get; }
    public PairingService Pairing { get; }
    public ServerCertificate Certificate { get; }
    public FileFeature Files { get; }
    private readonly ClipboardFeature _clipboard;
    public int Port { get; private set; }
    public string Name => _config.Name;
    public static string Version { get; } = typeof(WiremoteServer).Assembly.GetName().Version!.ToString(3);

    public WiremoteServer(ServerConfig config, AppPaths paths, PlatformServices platform, TimeProvider? time = null)
    {
        _config = config;
        _platform = platform;
        _time = time ?? TimeProvider.System;
        _guard = new RequestGuard(config);
        _limiter = new FailureLimiter(_time);
        _logLimiter = new FailureLimiter(_time);
        paths.Create();
        Certificate = ServerCertificate.LoadOrCreate(paths.CertificateFile);
        Devices = new DeviceStore(paths.DevicesFile);
        Pairing = new PairingService(_time);

        var input = new InputFeature(platform.Input);
        Files = new FileFeature(config, paths, Hub, Devices, _time);
        _clipboard = new ClipboardFeature(platform.Clipboard, config, Hub);
        _features =
        [
            new AudioFeature(platform.Audio, Hub),
            new BrightnessFeature(platform.Brightness, Hub),
            new DisplayFeature(platform.Displays, Hub),
            new MediaFeature(platform.Media, input, Hub),
            new PowerFeature(platform.Power, Hub, _time),
            input,
            _clipboard,
            new CommandFeature(platform.Launcher, platform.System, config, paths, Hub, Devices),
            Files,
            new LinkFeature(platform.Launcher),
        ];
        foreach (var f in _features) f.Register(_router);

        Devices.Removed += id => Hub.Kick(id, "unauthorized");
        // Tell a connected device about its new permissions.
        Devices.Changed += d => Hub.Find(d.Id)?.Send(Welcome(d));
        // The list of devices to send files to, and what the clipboard can do, may have changed.
        Devices.ListChanged += WelcomeAll;
        platform.Clipboard.ProblemChanged += WelcomeAll;
    }

    public string PairingLink(string code)
    {
        var address = _config.LoopbackOnly ? IPAddress.Loopback : NetworkInfo.LocalAddresses().FirstOrDefault() ?? IPAddress.Loopback;
        string secret = code + Certificate.ShortFingerprint;
        return $"https://{address}:{Port}/#{string.Join('-', secret.Chunk(4).Select(c => new string(c)))}";
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 256;
            k.Limits.MaxConcurrentUpgradedConnections = 64;
            k.Limits.MaxRequestBodySize = 16 * 1024;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            // A phone on weak Wi-Fi may stall for a while without being gone.
            k.Limits.MinRequestBodyDataRate = new MinDataRate(100, TimeSpan.FromSeconds(30));
            k.Limits.MinResponseDataRate = new MinDataRate(100, TimeSpan.FromSeconds(30));
            var limit = new ConnectionLimit(_config.LoopbackOnly ? 200 : 48);
            void Listen(ListenOptions o)
            {
                o.Protocols = HttpProtocols.Http1;
                o.Use(limit.Wrap);
                o.UseHttps(Certificate.Certificate, h => h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
            }
            if (_config.LoopbackOnly) k.Listen(IPAddress.Loopback, _config.Port, Listen);
            else k.ListenAnyIP(_config.Port, Listen);
        });
        // The console and Ctrl+C belong to Program, not to the web host.
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostLifetime, NoLifetime>();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveTimeout = TimeSpan.FromSeconds(10),
        });
        app.Use(GuardAsync);
        app.MapGet("/ws", SocketAsync);
        app.MapPost("/api/pair", PairAsync);
        app.MapGet("/api/thumbnail", ThumbnailAsync);
        app.MapGet("/api/clipboard/image", c => WithDeviceAsync(c, _ => _clipboard.SendImageAsync(c)));
        app.MapPut("/api/clipboard/image", c => WithDeviceAsync(c, d => _clipboard.ReceiveImageAsync(c, d)));
        app.MapPut("/api/files/{id}", c => WithDeviceAsync(c, d => Files.UploadAsync(c, d)));
        app.MapPost("/api/files/{id}/finish", c => WithDeviceAsync(c, d => Files.FinishAsync(c, d)));
        app.MapGet("/api/files/{id}/hash", c => WithDeviceAsync(c, d => Files.HashAsync(c, d)));
        app.MapGet("/api/files/{id}", c => c.Request.Query.ContainsKey("ticket")
            ? Files.DownloadWithTicketAsync(c) : WithDeviceAsync(c, d => Files.DownloadAsync(c, d)));
        app.MapMethods("/{**path}", ["GET", "HEAD"], c => c.Request.Path.StartsWithSegments("/api")
            ? RejectAsync(c, 404, "not_found") : _webUi.ServeAsync(c));

        await app.StartAsync();
        _app = app;
        Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

        foreach (var f in _features) f.Start(_stopping.Token);
        if (_config.Discovery && !_config.LoopbackOnly) _discovery = Discovery.TryStart(_config.Name, Port, Certificate.ShortFingerprint);
    }

    private sealed class NoLifetime : Microsoft.Extensions.Hosting.IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        if (!_guard.IsHostAllowed(context.Request.Host) || !RequestGuard.IsOriginAllowed(context.Request))
        {
            LogRejection("SECURITY", $"Rejected a request from {Remote(context)} for a foreign host or origin", Remote(context));
            await RejectAsync(context, 403, "forbidden");
            return;
        }
        try
        {
            await next(context);
        }
        catch (RequestException ex) when (!context.Response.HasStarted)
        {
            int status = ex.Code switch { "not_found" => 404, "not_allowed" => 403, "too_large" => 413, "failed" => 500, "busy" => 429, _ => 400 };
            await RejectAsync(context, status, ex.Code, ex.Message);
        }
        catch (Exception ex) when (Connection.IsDisconnect(ex) || ex is Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            context.Abort();
        }
        catch (Exception ex)
        {
            Log.Error("HTTP", $"{context.Request.Method} {context.GetEndpoint()?.DisplayName}: {ex.GetType().Name}: {ex.Message}");
            if (context.Response.HasStarted) context.Abort();
            else await RejectAsync(context, 500, "failed");
        }
    }

    internal static Task RejectAsync(HttpContext context, int status, string code, string? message = null)
    {
        context.Response.StatusCode = status;
        return WriteJsonAsync(context, new { type = "error", code, message });
    }

    internal static Task WriteJsonAsync(HttpContext context, object body)
    {
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.Body.WriteAsync(Wire.Encode(body), context.RequestAborted).AsTask();
    }

    private static IPAddress Remote(HttpContext context)
    {
        var a = context.Connection.RemoteIpAddress ?? IPAddress.None;
        return a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
    }

    /// <summary>Runs the action only for a request that carries a paired device's token.</summary>
    private async Task WithDeviceAsync(HttpContext context, Func<Device, Task> action)
    {
        string header = context.Request.Headers.Authorization.ToString();
        var device = header.StartsWith("Bearer ", StringComparison.Ordinal) ? Devices.Authenticate(header[7..]) : null;
        if (device == null)
        {
            bool blocked = _limiter.Fail(Remote(context));
            // Refuse the body instead of reading it.
            context.Response.Headers.Connection = "close";
            await RejectAsync(context, blocked ? 429 : 401, "unauthorized");
            return;
        }
        await action(device);
    }

    private Task ThumbnailAsync(HttpContext context) => WithDeviceAsync(context, async _ =>
    {
        if (_platform.Media.GetArtwork() is not { } art)
        {
            await RejectAsync(context, 404, "not_found");
            return;
        }
        context.Response.ContentType = art.Mime;
        context.Response.ContentLength = art.Bytes.Length;
        context.Response.Headers.CacheControl = "private, max-age=86400";
        await context.Response.Body.WriteAsync(art.Bytes, context.RequestAborted);
    });

    private async Task PairAsync(HttpContext context)
    {
        var remote = Remote(context);
        if (_limiter.IsBlocked(remote))
        {
            await RejectAsync(context, 429, "too_many_attempts");
            return;
        }
        Message request;
        using (var body = new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            request = Message.Parse(body.ToArray());
        }
        if (request.Type != "pair") throw RequestException.Bad("type must be pair");
        if (request.Int("protocol", 0, int.MaxValue) is var v && v != Wire.Version)
        {
            await RejectAsync(context, 409, "update_needed", v < Wire.Version ? "app" : "server");
            return;
        }
        string code = request.Text("code", 64);
        string name = Log.Clean(request.Text("name", 60)).Trim();
        if (name.Length == 0) name = "Unnamed device";
        string? install = request.Has("install") ? request.Text("install", 64) : null;

        string? token = Pairing.TryRedeem(code, () =>
        {
            var (device, newToken) = Devices.Add(name, install);
            return (newToken, device);
        });
        if (token == null)
        {
            _limiter.Fail(remote);
            LogRejection("PAIR", $"Rejected a pairing attempt from {remote}", remote);
            await RejectAsync(context, 403, "pairing_failed", "The code is wrong, was already used, or has expired.");
            return;
        }
        Log.Info("PAIR", $"Paired \"{name}\" from {remote}");
        await WriteJsonAsync(context, new { type = "paired", token, name = _config.Name, macs = NetworkInfo.MacAddresses() });
    }

    /// <summary>Devices take a second welcome as an update.</summary>
    private void WelcomeAll()
    {
        foreach (var c in Hub.All)
            if (Devices.Find(c.DeviceId) is { } d) c.Send(Welcome(d));
    }

    private object Welcome(Device device) => new
    {
        type = "welcome",
        protocol = Wire.Version,
        server = Version,
        name = _config.Name,
        os = OperatingSystem.IsWindows() ? "windows" : "linux",
        deviceId = device.Id,
        macs = NetworkInfo.MacAddresses(),
        features = _features.SelectMany(f => f.Describe(device)).ToDictionary(f => f.Key, f => f.Value),
    };

    private async Task SocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await RejectAsync(context, 400, "bad_request");
            return;
        }
        var remote = Remote(context);
        if (!TryBeginLogin(AddressKey.Of(remote)))
        {
            await RejectAsync(context, 503, "busy");
            return;
        }
        Device? device;
        IClientSocket socket;
        try
        {
            var ws = await context.WebSockets.AcceptWebSocketAsync();
            socket = new KestrelSocket(ws, remote);
            device = await LoginAsync(socket);
        }
        finally
        {
            EndLogin(AddressKey.Of(remote));
        }
        if (device == null)
        {
            await socket.CloseAsync();
            return;
        }

        var connection = new Connection(socket, device);
        connection.Send(Welcome(device));
        Hub.Add(connection);
        // The device may have been revoked between the check and Add.
        if (Devices.Find(device.Id) == null) Hub.Kick(device.Id, "unauthorized");
        Devices.Touch(device.Id);
        Log.Info("CONNECT", $"\"{device.Name}\" connected from {remote}");
        foreach (var f in _features) f.Connected(connection);
        try
        {
            await connection.RunAsync(_router, _config.ClipboardMaxBytes * 2 + 64 * 1024, () =>
            {
                Hub.Remove(connection);
                foreach (var f in _features) f.Disconnected(connection);
            }, _stopping.Token);
        }
        finally
        {
            Log.Info("CONNECT", $"\"{device.Name}\" disconnected");
        }
    }

    /// <summary>Limited per machine, so that one of them cannot keep everybody else waiting.</summary>
    private bool TryBeginLogin(IPAddress from)
    {
        lock (_pendingGate)
        {
            int mine = _pendingLogins.GetValueOrDefault(from);
            if (mine >= MaxPendingLoginsPerAddress || _pendingLogins.Values.Sum() >= MaxPendingLogins) return false;
            _pendingLogins[from] = mine + 1;
            return true;
        }
    }

    private void EndLogin(IPAddress from)
    {
        lock (_pendingGate)
        {
            if (--_pendingLogins[from] == 0) _pendingLogins.Remove(from);
        }
    }

    /// <summary>Logs only the first rejections of each machine per minute, so that nobody can fill the disk.</summary>
    private void LogRejection(string tag, string message, IPAddress from)
    {
        if (!_logLimiter.Fail(from)) Log.Warn(tag, message);
    }

    /// <summary>The first message must be a valid hello. Until then the socket receives nothing but a refusal.</summary>
    private async Task<Device?> LoginAsync(IClientSocket socket)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(LoginTimeout);
        async Task<Device?> Deny(object reason)
        {
            await socket.SendAsync(Wire.Encode(reason), timeout.Token);
            return null;
        }
        try
        {
            byte[]? data = await socket.ReceiveAsync(Wire.MaxBytesBeforeLogin, timeout.Token);
            if (data == null) return null;
            var hello = Message.Parse(data);
            if (hello.Type != "hello") return await Deny(new { type = "denied", reason = "unauthorized" });
            int protocol = hello.Int("protocol", 0, int.MaxValue);
            if (protocol != Wire.Version)
                return await Deny(new { type = "denied", reason = "update_needed", update = protocol < Wire.Version ? "app" : "server" });
            if (Devices.Authenticate(hello.Has("token") ? hello.Text("token", 200) : null) is { } device) return device;

            bool blocked = _limiter.Fail(socket.RemoteAddress);
            LogRejection("SECURITY", $"Rejected a login from {socket.RemoteAddress}", socket.RemoteAddress);
            if (blocked) await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            return await Deny(new { type = "denied", reason = "unauthorized" });
        }
        catch (RequestException)
        {
            try { return await Deny(new { type = "denied", reason = "unauthorized" }); }
            catch (Exception ex) when (Connection.IsDisconnect(ex)) { return null; }
        }
        catch (Exception ex) when (Connection.IsDisconnect(ex) || ex is MessageTooLargeException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _discovery?.Dispose();
        foreach (var c in Hub.All) c.Abort();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        foreach (var f in _features) f.Dispose();
        _platform.Dispose();
        Certificate.Dispose();
    }
}
