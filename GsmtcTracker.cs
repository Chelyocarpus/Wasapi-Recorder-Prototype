using Windows.Media.Control;
using Windows.Storage.Streams;

namespace WasapiRecorder;

/// <summary>Lightweight change-detection payload -- cheap enough to build on every event.</summary>
public sealed record TrackInfo(string? SourceAppId, string? Title, string? Artist);

/// <summary>
/// One atomic read of the cached metadata and its matching thumbnail handle.
/// Keeping the thumbnail reference with the snapshot prevents delayed file
/// I/O from accidentally saving a later track's artwork.
/// </summary>
internal sealed record MetadataCapture(
    MetadataSnapshot Snapshot,
    IRandomAccessStreamReference? Thumbnail);

/// <summary>
/// Event-driven GSMTC (System Media Transport Controls) tracker.
///
/// Design constraints this class exists to satisfy:
///  - The capture thread never calls into this class or GSMTC directly.
///  - Metadata is cached from events; consumers read the cache, they don't
///    trigger a fresh GSMTC round-trip.
///  - MediaPropertiesChanged bursts (some apps fire it multiple times per
///    second during scrubbing/buffering) are debounced.
///  - A slow poll is a correctness backstop for missed events, not the
///    primary path -- it's cheap and rare, never sub-second by default.
///  - Thumbnail bytes are only ever read when a full snapshot is explicitly
///    requested (recording start / track split), never on the debounce path.
/// </summary>
public sealed class GsmtcTracker : IAsyncDisposable
{
    private const int DebounceMilliseconds = 250;
    private static readonly TimeSpan RecordingPollInterval = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(7);

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    /// <summary>
    /// null means "auto" (whatever Windows considers the current/foreground
    /// session, the old default behavior). Non-null pins tracking to one
    /// specific app (e.g. "Spotify.exe") regardless of what else is playing
    /// or which window has focus.
    /// </summary>
    private volatile string? _preferredSourceAppId;

    private readonly object _cacheLock = new();
    private TrackInfo? _cachedTrack;
    private GlobalSystemMediaTransportControlsSessionMediaProperties? _cachedProperties;

    private System.Threading.Timer? _debounceTimer;
    private System.Threading.Timer? _pollTimer;

    /// <summary>Fired (already debounced) when the cached title/artist changes.</summary>
    public event Action<TrackInfo>? TrackChanged;

    /// <summary>Fired whenever the set of available GSMTC sessions changes (app opened/closed/started playing).</summary>
    public event Action? SessionsListChanged;

    public TrackInfo? CurrentTrack
    {
        get { lock (_cacheLock) return _cachedTrack; }
    }

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.SessionsChanged += (_, _) =>
        {
            OnSessionsChanged();
            SessionsListChanged?.Invoke();
        };
        _manager.CurrentSessionChanged += (_, _) => OnCurrentSessionChanged();

        AttachToSession(ResolveTargetSession());

        _pollTimer = new System.Threading.Timer(_ => SafeRefresh(), null, IdlePollInterval, IdlePollInterval);
    }

    /// <summary>
    /// Pins tracking to one app's GSMTC session (match by SourceAppUserModelId,
    /// e.g. "Spotify.exe" or "firefox.exe"), or pass null/empty for "auto"
    /// (whatever Windows reports as the current session). Re-resolves
    /// immediately so picking an already-active source takes effect without
    /// waiting for the next session-changed event.
    /// </summary>
    public void SetPreferredSource(string? sourceAppId)
    {
        _preferredSourceAppId = string.IsNullOrWhiteSpace(sourceAppId) ? null : sourceAppId;
        AttachToSession(ResolveTargetSession());
    }

    /// <summary>Distinct SourceAppUserModelId values currently reporting a GSMTC session (e.g. "Spotify.exe", "firefox.exe").</summary>
    public IReadOnlyList<string> GetAvailableSourceIds()
    {
        if (_manager == null) return Array.Empty<string>();
        return _manager.GetSessions()
            .Select(s => s.SourceAppUserModelId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private GlobalSystemMediaTransportControlsSession? ResolveTargetSession()
    {
        if (_manager == null) return null;

        string? preferred = _preferredSourceAppId;
        if (preferred == null) return _manager.GetCurrentSession();

        return _manager.GetSessions().FirstOrDefault(s =>
            string.Equals(s.SourceAppUserModelId, preferred, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Call when recording starts/stops to tighten or relax the safety-poll cadence.</summary>
    public void SetRecordingActive(bool active)
    {
        var interval = active ? RecordingPollInterval : IdlePollInterval;
        _pollTimer?.Change(interval, interval);
    }

    private void OnSessionsChanged() => AttachToSession(ResolveTargetSession());

    private void OnCurrentSessionChanged() => AttachToSession(ResolveTargetSession());

    private void AttachToSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(session, _currentSession)) return;

        if (_currentSession != null)
        {
            _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }

        _currentSession = session;

        if (_currentSession != null)
        {
            _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }

        ScheduleDebouncedRefresh();
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => ScheduleDebouncedRefresh();

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        // Playback state alone doesn't change track identity; no refresh needed.
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        // Position/duration ticks are not track-identity changes; ignored here
        // to avoid needless churn (a recorder doesn't need live position).
    }

    private void ScheduleDebouncedRefresh()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new System.Threading.Timer(_ => SafeRefresh(), null, DebounceMilliseconds, Timeout.Infinite);
    }

    private void SafeRefresh()
    {
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            var session = _currentSession;
            if (session == null)
            {
                UpdateCache(null, null);
                return;
            }

            var props = await session.TryGetMediaPropertiesAsync();
            var info = new TrackInfo(session.SourceAppUserModelId, props?.Title, props?.Artist);
            UpdateCache(info, props);
        }
        catch
        {
            // GSMTC can throw transiently (session torn down mid-call, etc.);
            // the slow poll will repair the cache on the next tick.
        }
    }

    private void UpdateCache(TrackInfo? info, GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        bool changed;
        lock (_cacheLock)
        {
            changed = _cachedTrack == null
                ? info != null
                : !string.Equals(_cachedTrack.Title, info?.Title, StringComparison.Ordinal)
                  || !string.Equals(_cachedTrack.Artist, info?.Artist, StringComparison.Ordinal);

            _cachedTrack = info;
            _cachedProperties = props;
        }

        if (changed && info != null)
        {
            TrackChanged?.Invoke(info);
        }
    }

    /// <summary>
    /// Metadata only (no thumbnail I/O) -- cheap enough that the caller can
    /// use the result (title/artist) to decide a filename *before* paying
    /// for the thumbnail write. Only ever called at recording start or at a
    /// track-split boundary, never from the hot capture path or the
    /// debounce/poll callbacks above.
    /// </summary>
    internal MetadataCapture CaptureMetadata(TrackInfo? identityOverride = null)
    {
        TrackInfo? track;
        GlobalSystemMediaTransportControlsSessionMediaProperties? props;
        lock (_cacheLock)
        {
            track = _cachedTrack;
            props = _cachedProperties;
        }

        track = identityOverride ?? track;

        var snapshot = new MetadataSnapshot
        {
            SourceAppId = track?.SourceAppId,
            Title = track?.Title,
            Artist = track?.Artist,
            AlbumTitle = props?.AlbumTitle,
            AlbumArtist = props?.AlbumArtist,
            TrackNumber = props?.TrackNumber is > 0 ? props.TrackNumber : null,
            Genres = props?.Genres != null ? new List<string>(props.Genres) : new List<string>(),
            CapturedAt = DateTimeOffset.UtcNow,
        };

        return new MetadataCapture(snapshot, props?.Thumbnail);
    }

    public Task<MetadataSnapshot> CaptureMetadataAsync()
        => Task.FromResult(CaptureMetadata().Snapshot);

    /// <summary>
    /// Writes the currently cached thumbnail (if any) to
    /// "{outputDirectory}\{baseFileName}.cover.jpg" and returns its path.
    /// Separate from <see cref="CaptureMetadataAsync"/> so the caller can
    /// pick baseFileName (e.g. "Artist - Title") from the metadata first.
    /// </summary>
    public async Task<string?> SaveThumbnailAsync(string outputDirectory, string baseFileName)
    {
        return await SaveThumbnailAsync(CaptureMetadata(), outputDirectory, baseFileName);
    }

    internal async Task<string?> SaveThumbnailAsync(
        MetadataCapture capture,
        string outputDirectory,
        string baseFileName)
    {
        if (capture.Thumbnail == null) return null;

        string thumbPath = Path.Combine(outputDirectory, baseFileName + ".cover.jpg");
        return await TrySaveThumbnailAsync(capture.Thumbnail, thumbPath) ? thumbPath : null;
    }

    private static async Task<bool> TrySaveThumbnailAsync(IRandomAccessStreamReference thumbnailRef, string destPath)
    {
        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbnailRef.OpenReadAsync();
            using var input = stream.AsStreamForRead();
            await using var output = File.Create(destPath);
            await input.CopyToAsync(output);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public ValueTask DisposeAsync()
    {
        _debounceTimer?.Dispose();
        _pollTimer?.Dispose();
        if (_currentSession != null)
        {
            _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        return ValueTask.CompletedTask;
    }
}
