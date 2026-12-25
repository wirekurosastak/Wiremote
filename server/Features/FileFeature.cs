using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Wiremote.Net;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Features;

/// <summary>
/// File transfers. Offers and answers go over the WebSocket, contents over separate HTTPS requests, so a large
/// transfer does not hold up anything else.
/// </summary>
public sealed class FileFeature : Feature
{
    private const string PartPrefix = ".wiremote-";
    private const string PartSuffix = ".part";
    private const long KeepFree = 200L * 1024 * 1024;
    private const int MaxOpenPerDevice = 200;
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan UploadStartLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(60);

    private enum Stage { Waiting, Running, Received, Done }

    /// <summary>One file on its way: from a device to the PC (or on to another device), or from the PC to a device.</summary>
    private sealed class Transfer
    {
        public readonly string Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        public required string Name;
        public required long Size;
        public required DateTimeOffset Expires;
        public string? UploadBy;
        public string? DownloadBy;
        public string From = "";
        /// <summary>The file being written, or the file to send.</summary>
        public required string Path;
        /// <summary>The path is our own temporary file, not the user's.</summary>
        public bool OwnsPath;
        public DateTime SourceModified;
        public volatile Stage Stage;
        public byte[]? Hash;
        public readonly CancellationTokenSource Cancel = new();
    }

    private readonly ServerConfig _config;
    private readonly string _spool;
    private readonly Hub _hub;
    private readonly DeviceStore _devices;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Transfer> _transfers = new();
    private readonly ConcurrentDictionary<string, (string Transfer, DateTimeOffset Expires)> _tickets = new();
    private ITimer? _cleanup;

    /// <summary>Test hook: free space on the disk that holds a folder.</summary>
    internal Func<string, long> FreeSpace { get; set; } = dir => new DriveInfo(dir).AvailableFreeSpace;

    public FileFeature(ServerConfig config, AppPaths paths, Hub hub, DeviceStore devices, TimeProvider time)
    {
        _config = config;
        _spool = paths.SpoolDir;
        _hub = hub;
        _devices = devices;
        _time = time;
        devices.Removed += id =>
        {
            foreach (var t in _transfers.Values.Where(t => t.UploadBy == id || t.DownloadBy == id)) Drop(t, "the device was removed");
        };
    }

    public override void Start(CancellationToken stopping)
    {
        // Left over from a crash or a power cut.
        Background("File cleanup", () =>
        {
            foreach (var dir in new[] { _spool, _config.ResolveFilesDir() }.Where(Directory.Exists))
                foreach (var f in Directory.EnumerateFiles(dir, PartPrefix + "*" + PartSuffix)) File.Delete(f);
        });
        _cleanup = _time.CreateTimer(_ => DropExpired(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    internal void DropExpired()
    {
        var now = _time.GetUtcNow();
        foreach (var t in _transfers.Values.Where(t => t.Stage != Stage.Running && now >= t.Expires)) Drop(t, "nobody took it in time");
        foreach (var t in _tickets.Where(t => now >= t.Value.Expires)) _tickets.TryRemove(t);
    }

    public override IEnumerable<KeyValuePair<string, object>> Describe(Device device) =>
        [new("files", new { maxBytes = _config.MaxFileBytes, devices = _devices.All.Where(d => d.Id != device.Id).Select(d => new { id = d.Id, name = d.Name }) })];

    public override void Connected(Connection connection)
    {
        foreach (var t in _transfers.Values.Where(t => t.DownloadBy == connection.DeviceId && t.Stage == Stage.Waiting)) connection.Send(Offer(t));
    }

    private static object Offer(Transfer t) => new { type = "file_offer", transfer = t.Id, name = t.Name, size = t.Size, from = t.From };

    /// <summary>Offers a file on this PC to a device. Kept for 24 hours if the device is not connected.</summary>
    public (string Name, long Size) OfferLocalFile(string path, string deviceId)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw RequestException.NotFound($"{path} does not exist or is not a file");
        if (info.Length > _config.MaxFileBytes) throw new RequestException("too_large", $"{path} is larger than the size limit");
        RequireRoom(t => t.DownloadBy == deviceId);
        var t = new Transfer
        {
            Name = FileNames.Clean(info.Name), Size = info.Length, Path = info.FullName, SourceModified = info.LastWriteTimeUtc,
            DownloadBy = deviceId, From = _config.Name, Expires = _time.GetUtcNow() + OfferLifetime,
        };
        _transfers[t.Id] = t;
        _hub.SendTo(deviceId, Offer(t));
        return (t.Name, t.Size);
    }

    private void RequireRoom(Func<Transfer, bool> which)
    {
        if (_transfers.Values.Count(which) >= MaxOpenPerDevice) throw new RequestException("busy", "too many open transfers");
    }

    public override void Register(Router router)
    {
        router.On("file_offer", OfferUpload);
        router.On("file_accept", (c, m) =>
        {
            var t = Mine(m.Text("transfer", 64), t => t.DownloadBy == c.DeviceId);
            string ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _tickets[ticket] = (t.Id, _time.GetUtcNow() + TicketLifetime);
            c.Send(new { type = "file_ready", id = m.Id, transfer = t.Id, ticket });
        });
        router.On("file_cancel", (c, m) =>
        {
            string id = m.Text("transfer", 64);
            if (_transfers.TryGetValue(id, out var t) && (t.UploadBy == c.DeviceId || t.DownloadBy == c.DeviceId)) Drop(t, "cancelled", c.DeviceId);
        });
    }

    private Transfer Mine(string id, Func<Transfer, bool> owns) =>
        _transfers.TryGetValue(id, out var t) && owns(t) ? t : throw RequestException.NotFound("this transfer does not exist any more");

    private void OfferUpload(Connection c, Message m)
    {
        string name = FileNames.Clean(m.Text("name", 1024));
        long size = m.Long("size", 0, long.MaxValue);
        if (size > _config.MaxFileBytes) throw new RequestException("too_large", "the file is larger than the size limit");
        string? to = m.Has("to") ? m.Text("to", 64) : null;
        if (to != null && (to == c.DeviceId || _devices.Find(to) == null)) throw RequestException.NotFound("this device is not paired");
        RequireRoom(t => t.UploadBy == c.DeviceId);
        // Finished files that wait for the other device count too, or they could pile up without end.
        if (to != null) RequireRoom(t => t.DownloadBy == to);

        string dir = to == null ? _config.ResolveFilesDir() : _spool;
        Directory.CreateDirectory(dir);
        // Count what other uploads were promised, or several at once could fill the disk.
        long promised = _transfers.Values.Where(t => t.UploadBy != null && t.Stage is Stage.Waiting or Stage.Running).Sum(t => t.Size);
        if (FreeSpace(dir) - promised - KeepFree < size) throw new RequestException("failed", "there is not enough free space on the PC");

        var t = new Transfer
        {
            Name = name, Size = size, UploadBy = c.DeviceId, DownloadBy = to, From = c.DeviceName, OwnsPath = true, Path = "",
            Expires = _time.GetUtcNow() + UploadStartLimit,
        };
        t.Path = Path.Combine(dir, PartPrefix + t.Id + PartSuffix);
        _transfers[t.Id] = t;
        c.Send(new { type = "file_ready", id = m.Id, transfer = t.Id });
    }

    private void Move(Transfer t, Stage from, Stage to)
    {
        lock (t)
        {
            if (t.Stage != from) throw new RequestException("busy", "this transfer is already in use");
            t.Stage = to;
        }
    }

    /// <summary>Ends a transfer, removes our temporary file and tells the other side.</summary>
    private void Drop(Transfer t, string? reason, string? exceptDevice = null)
    {
        if (!_transfers.TryRemove(t.Id, out _)) return;
        Stage stage;
        lock (t)
        {
            stage = t.Stage;
            t.Stage = Stage.Done;
        }
        t.Cancel.Cancel();
        // While it runs, the request itself deletes the file after closing it.
        if (stage != Stage.Running) DeleteOwned(t);
        if (reason == null) return;
        foreach (var d in new[] { t.UploadBy, t.DownloadBy })
            if (d != null && d != exceptDevice) _hub.SendTo(d, new { type = "file_failed", transfer = t.Id, name = t.Name, message = reason });
    }

    private static void DeleteOwned(Transfer t)
    {
        if (!t.OwnsPath) return;
        try { File.Delete(t.Path); }
        catch (IOException ex) { Log.Warn("FILES", $"A temporary file could not be deleted: {ex.Message}"); }
    }

    public async Task UploadAsync(HttpContext context, Device device)
    {
        var t = Mine((string)context.Request.RouteValues["id"]!, t => t.UploadBy == device.Id);
        if (context.Request.ContentLength != t.Size) throw RequestException.Bad("the length does not match the offer");
        context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = t.Size;
        Move(t, Stage.Waiting, Stage.Running);
        bool complete = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, t.Cancel.Token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            string dir = Path.GetDirectoryName(t.Path)!;
            long received = 0, checkSpaceAt = 0;
            await using (var file = AppPaths.CreatePrivateFile(t.Path, async: true))
            {
                int n;
                while ((n = await context.Request.Body.ReadAsync(buffer, stop.Token)) > 0)
                {
                    received += n;
                    if (received > t.Size) throw RequestException.Bad("more data than offered");
                    if (received >= checkSpaceAt)
                    {
                        if (FreeSpace(dir) < KeepFree / 2) throw new RequestException("failed", "the PC's disk is full");
                        checkSpaceAt = received + 64 * 1024 * 1024;
                    }
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                }
            }
            if (received != t.Size) throw RequestException.Bad("less data than offered");
            t.Hash = hash.GetHashAndReset();
            t.Expires = _time.GetUtcNow().AddMinutes(5);
            Move(t, Stage.Running, Stage.Received);
            complete = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!complete)
            {
                _transfers.TryRemove(t.Id, out _);
                DeleteOwned(t);
            }
        }
        await WiremoteServer.WriteJsonAsync(context, new { type = "received" });
    }

    /// <summary>The sender confirms the checksum; only then does the file appear under its real name.</summary>
    public async Task FinishAsync(HttpContext context, Device device)
    {
        var t = Mine((string)context.Request.RouteValues["id"]!, t => t.UploadBy == device.Id);
        // Browsers cannot hash large files without loading them, so there only size and TLS vouch for the content.
        string expected = context.Request.Query["sha256"].ToString();
        Move(t, Stage.Received, Stage.Running);
        try
        {
            if (expected.Length > 0 && !string.Equals(expected, Convert.ToHexStringLower(t.Hash!), StringComparison.OrdinalIgnoreCase))
                throw new RequestException("failed", "the checksum does not match; send the file again");
            if (t.DownloadBy != null)
            {
                t.Expires = _time.GetUtcNow() + OfferLifetime;
                t.UploadBy = null;
                Move(t, Stage.Running, Stage.Waiting);
                _hub.SendTo(t.DownloadBy, Offer(t));
                await WiremoteServer.WriteJsonAsync(context, new { type = "finished", name = t.Name });
                return;
            }
            string target = FileNames.MoveWithoutOverwrite(t.Path, Path.GetDirectoryName(t.Path)!, t.Name);
            _transfers.TryRemove(t.Id, out _);
            Log.Info("FILES", $"Received a file from \"{device.Name}\" ({t.Size} bytes)");
            await WiremoteServer.WriteJsonAsync(context, new { type = "finished", name = Path.GetFileName(target) });
        }
        catch
        {
            if (_transfers.TryRemove(t.Id, out _)) DeleteOwned(t);
            throw;
        }
    }

    public Task DownloadWithTicketAsync(HttpContext context)
    {
        // Works once, and only for the transfer it was made for.
        string id = (string)context.Request.RouteValues["id"]!;
        if (!_tickets.TryRemove(context.Request.Query["ticket"].ToString(), out var ticket) || ticket.Transfer != id || _time.GetUtcNow() >= ticket.Expires)
            throw RequestException.NotFound("this download link has expired");
        return SendAsync(context, Mine(id, _ => true), removeAfter: true);
    }

    public Task DownloadAsync(HttpContext context, Device device) =>
        SendAsync(context, Mine((string)context.Request.RouteValues["id"]!, t => t.DownloadBy == device.Id), removeAfter: false);

    private async Task SendAsync(HttpContext context, Transfer t, bool removeAfter)
    {
        Move(t, Stage.Waiting, Stage.Running);
        bool complete = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, t.Cancel.Token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            FileStream file;
            try { file = new FileStream(t.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Gone(t); }
            await using (file)
            {
                if (file.Length != t.Size || (!t.OwnsPath && File.GetLastWriteTimeUtc(t.Path) != t.SourceModified)) throw Gone(t);
                var response = context.Response;
                response.ContentType = "application/octet-stream";
                response.ContentLength = t.Size;
                response.Headers.CacheControl = "no-store";
                response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = t.Name }.ToString();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long left = t.Size;
                while (left > 0)
                {
                    int n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop.Token);
                    // It shrank while being read: break off, so the receiver notices.
                    if (n == 0) throw new IOException("the file changed");
                    hash.AppendData(buffer, 0, n);
                    await response.Body.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                    left -= n;
                }
                await response.CompleteAsync();
                t.Hash = hash.GetHashAndReset();
            }
            complete = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            bool stillWanted;
            lock (t)
            {
                stillWanted = t.Stage == Stage.Running;
                // After a dropped connection the device may simply try again.
                if (stillWanted) t.Stage = complete ? Stage.Received : Stage.Waiting;
            }
            if (!stillWanted) DeleteOwned(t);
            else if (complete)
            {
                t.Expires = _time.GetUtcNow().AddMinutes(5);
                if (removeAfter) Drop(t, null);
            }
            // The device may have reconnected long ago and missed that it can try again.
            else if (t.DownloadBy != null) _hub.SendTo(t.DownloadBy, Offer(t));
        }
    }

    private RequestException Gone(Transfer t)
    {
        Drop(t, null);
        return RequestException.NotFound("the file was changed or deleted on the PC");
    }

    /// <summary>The app compares this with what it wrote. Asking for it also ends the transfer.</summary>
    public async Task HashAsync(HttpContext context, Device device)
    {
        var t = Mine((string)context.Request.RouteValues["id"]!, t => t.DownloadBy == device.Id);
        // The last bytes can reach the app a moment before the sending side has finished here.
        for (int i = 0; i < 100 && t.Stage == Stage.Running; i++) await Task.Delay(20, context.RequestAborted);
        if (t.Stage != Stage.Received || t.Hash == null) throw RequestException.Bad("the download is not complete");
        Drop(t, null);
        await WiremoteServer.WriteJsonAsync(context, new { type = "hash", sha256 = Convert.ToHexStringLower(t.Hash) });
    }

    public override void Dispose()
    {
        _cleanup?.Dispose();
        foreach (var t in _transfers.Values) Drop(t, null);
        base.Dispose();
    }
}
