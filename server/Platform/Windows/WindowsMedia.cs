using Windows.Media.Control;
using Windows.Storage.Streams;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Wiremote.Platform;

/// <summary>The current media session, as shown in the Windows volume flyout.</summary>
internal sealed class WindowsMedia : IMedia
{
    private const uint MaxArtBytes = 5_000_000;
    private readonly Lock _gate = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private Artwork? _art;

    public event Action? Changed;

    public void Start()
    {
        _manager = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().GetAwaiter().GetResult();
        _manager.CurrentSessionChanged += (_, _) => Attach();
        Attach();
    }

    /// <summary>Windows reports changes by itself, so there is nothing to switch off.</summary>
    public void SetWatching(bool watching) { }

    private void OnProperties(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => Changed?.Invoke();
    private void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => Changed?.Invoke();

    private void Attach()
    {
        lock (_gate)
        {
            Detach();
            try
            {
                _session = _manager?.GetCurrentSession();
                if (_session != null)
                {
                    _session.MediaPropertiesChanged += OnProperties;
                    _session.PlaybackInfoChanged += OnPlayback;
                }
            }
            catch (Exception ex) { Log.Warn("MEDIA", $"Session change failed: {ex.Message}"); }
        }
        Changed?.Invoke();
    }

    private void Detach()
    {
        if (_session == null) return;
        try
        {
            _session.MediaPropertiesChanged -= OnProperties;
            _session.PlaybackInfoChanged -= OnPlayback;
        }
        catch (Exception ex) { Log.Warn("MEDIA", $"Detaching failed: {ex.Message}"); } // the player is already gone
        _session = null;
    }

    private GlobalSystemMediaTransportControlsSession? Session { get { lock (_gate) return _session; } }

    public async Task<NowPlaying?> GetAsync()
    {
        if (Session is not { } session) return null;
        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            string title = props?.Title ?? "";
            string artist = string.IsNullOrWhiteSpace(props?.Artist) ? props?.AlbumArtist ?? "" : props.Artist;
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist)) return null;
            bool playing = session.GetPlaybackInfo()?.PlaybackStatus == PlaybackStatus.Playing;
            return new NowPlaying(title, artist, playing, await LoadArtAsync(props!.Thumbnail));
        }
        catch (Exception ex)
        {
            Log.Warn("MEDIA", $"Reading the player failed: {ex.Message}");
            return null;
        }
    }

    private async Task<long?> LoadArtAsync(IRandomAccessStreamReference? reference)
    {
        byte[]? bytes = null;
        if (reference != null)
        {
            try
            {
                using var stream = await reference.OpenReadAsync();
                if (stream.Size is > 0 and <= MaxArtBytes)
                {
                    using var reader = new DataReader(stream.GetInputStreamAt(0));
                    await reader.LoadAsync((uint)stream.Size);
                    bytes = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(bytes);
                }
            }
            catch (Exception ex) { Log.Warn("MEDIA", $"Reading the cover failed: {ex.Message}"); }
        }
        lock (_gate)
        {
            if (bytes == null || bytes.Length == 0) _art = null;
            else if (_art == null || !_art.Bytes.AsSpan().SequenceEqual(bytes))
            {
                string mime = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8]) ? "image/jpeg" : "image/png";
                _art = new Artwork(bytes, mime, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            return _art?.Version;
        }
    }

    public Artwork? GetArtwork() { lock (_gate) return _art; }

    public async Task<bool> TryActAsync(MediaAction action)
    {
        if (Session is not { } session) return false;
        try
        {
            return action switch
            {
                MediaAction.Next => await session.TrySkipNextAsync(),
                MediaAction.Previous => await session.TrySkipPreviousAsync(),
                _ => await session.TryTogglePlayPauseAsync(),
            };
        }
        catch (Exception ex)
        {
            Log.Warn("MEDIA", $"{action} failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> TrySeekAsync(int seconds)
    {
        if (Session is not { } session) return false;
        try
        {
            var timeline = session.GetTimelineProperties();
            if (timeline.EndTime <= TimeSpan.Zero) return false;
            var position = timeline.Position;
            // Players report their position only now and then.
            var elapsed = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
            if (session.GetPlaybackInfo()?.PlaybackStatus == PlaybackStatus.Playing && elapsed > TimeSpan.Zero) position += elapsed;
            long target = Math.Clamp((position + TimeSpan.FromSeconds(seconds)).Ticks, timeline.StartTime.Ticks, timeline.EndTime.Ticks);
            return await session.TryChangePlaybackPositionAsync(target);
        }
        catch (Exception ex)
        {
            Log.Warn("MEDIA", $"Seeking failed: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate) Detach();
    }
}
