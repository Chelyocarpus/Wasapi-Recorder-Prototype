using System.Text;

namespace WasapiRecorder;

/// <summary>
/// Top-level orchestrator. Owns the lifetime of every other component and
/// is the only place that makes cross-component decisions (e.g. "the track
/// changed, start a new segment").
///
/// Track-change handling uses Option A from the spec: a GSMTC title/artist
/// change during a recording closes the current WAV/MP3 pair and opens a
/// new one, rather than trying to cram multiple songs' worth of ID3 data
/// into one file.
/// </summary>
public sealed class Recorder : IAsyncDisposable
{
    private const int RingBufferSeconds = 30;

    /// <summary>
    /// A segment shorter than this holds no usable audio (e.g. a track
    /// changed and then recording stopped a fraction of a second later) and
    /// is deleted immediately on finalize instead of being handed to the
    /// encoder and left behind as clutter.
    /// </summary>
    private static readonly TimeSpan MinSegmentDuration = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Working files (WAV, .meta.json, cover art) live in a per-session
    /// timestamped subfolder -- that part is fine to keep organized. The
    /// final MP3s are what the user actually wants to find, so those are
    /// written directly into <see cref="_finalOutputDir"/> (the folder the
    /// user picked), not buried in the subfolder.
    /// </summary>
    private readonly string _sessionDir;
    private readonly string _finalOutputDir;
    private readonly int _mp3BitrateKbps;
    private readonly bool _deleteWavAfterEncode;
    private readonly RingBuffer _ringBuffer;
    private readonly SemaphoreSlim _dataAvailable = new(0, 1);
    private readonly CaptureThread _capture;
    private readonly GsmtcTracker _gsmtc;

    private WavWriter? _writer;
    private MetadataSnapshot? _currentSnapshot;
    private string? _currentBaseName;
    private int _segmentIndex;
    private readonly HashSet<string> _usedBaseNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reservedMp3Paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task<bool>> _pendingEncodes = new();
    private readonly List<(string WavPath, MetadataSnapshot Meta)> _finishedSegments = new();

    /// <summary>Raised for every status line, in addition to (not instead of) Console.WriteLine.</summary>
    public event Action<string>? LogEmitted;

    public bool IsRecording => _captureIsRunning;
    public TrackInfo? CurrentTrack => _gsmtc.CurrentTrack;
    public long OverrunCount => _ringBuffer.OverrunCount;
    public long DiscontinuityCount => _capture.DiscontinuityCount;

    private readonly string? _requestedSourceAppId;
    private readonly uint? _targetProcessId;
    private readonly string? _targetProcessName;

    /// <summary>
    /// gsmtc is owned by the caller (typically the GUI, for the app's whole
    /// lifetime) so a source app can be picked before recording even starts
    /// -- Recorder subscribes/unsubscribes its own events but never starts
    /// or disposes the tracker itself.
    ///
    /// sourceAppId (e.g. "Spotify.exe", from the same GSMTC source id the
    /// caller already passed to gsmtc.SetPreferredSource) is resolved here
    /// to a process id for actual audio isolation -- pinning gsmtc's
    /// metadata to an app and isolating the audio for it are two separate
    /// mechanisms that happen to take the same input string. Null/empty
    /// means "auto" (default-device loopback, the whole system mix).
    /// </summary>
    public Recorder(GsmtcTracker gsmtc, string outputRootDir, int mp3BitrateKbps = 320, bool deleteWavAfterEncode = false, string? sourceAppId = null)
    {
        _gsmtc = gsmtc;
        _finalOutputDir = outputRootDir;
        _mp3BitrateKbps = mp3BitrateKbps;
        _deleteWavAfterEncode = deleteWavAfterEncode;
        _requestedSourceAppId = string.IsNullOrWhiteSpace(sourceAppId) ? null : sourceAppId;
        Directory.CreateDirectory(outputRootDir);

        _sessionDir = Path.Combine(outputRootDir, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(_sessionDir);

        if (_requestedSourceAppId != null &&
            ProcessAudioTarget.TryResolveProcessId(_requestedSourceAppId, out uint pid, out string? processName))
        {
            _targetProcessId = pid;
            _targetProcessName = processName;
        }

        // 48kHz stereo float32 = ~384 KB/sec; 30s gives ~11.5MB of headroom.
        // Actual capacity is recalculated once the real mix format is known,
        // but this sizing rationale from the spec still applies at any rate.
        int approxBytesPerSecond = 48_000 * 2 * 4;
        _ringBuffer = new RingBuffer(approxBytesPerSecond * RingBufferSeconds);
        _capture = new CaptureThread(_ringBuffer, _dataAvailable, _targetProcessId, includeProcessTree: true);
    }

    public async Task StartAsync()
    {
        _gsmtc.TrackChanged += OnTrackChanged;
        _gsmtc.SetRecordingActive(true);

        _capture.Start(); // negotiates format only; does NOT start the audio stream yet
        var format = _capture.Format!;

        if (_targetProcessId is uint pid2)
        {
            Log($"Audio isolated to '{_targetProcessName}' (PID {pid2}) and its child processes.");
        }
        else if (_requestedSourceAppId != null)
        {
            Log($"WARNING: Could not resolve '{_requestedSourceAppId}' to a running process for audio isolation " +
                "-- recording the full system mix instead (all apps' audio will be captured).");
        }

        _writer = new WavWriter(_ringBuffer, _dataAvailable, format, captureRunning: () => _captureIsRunning);

        _currentSnapshot = await _gsmtc.CaptureMetadataAsync();
        _currentBaseName = ComputeBaseName(_currentSnapshot);
        _currentSnapshot.ThumbnailPath = await _gsmtc.SaveThumbnailAsync(_sessionDir, _currentBaseName);

        string wavPath = SegmentPath(_currentBaseName, "wav");
        _writer.Start(wavPath); // pre-opens file + placeholder header, starts drain thread
        SaveSnapshotJson(_currentSnapshot, _currentBaseName);

        // Only now, with the output file open and the writer thread already
        // draining, do we let the capture thread call IAudioClient::Start().
        _captureIsRunning = true;
        _capture.BeginCapture();

        Log($"Recording started. Format: {format.SampleRate}Hz {format.Channels}ch {format.BitsPerSample}bit. " +
            $"Ring buffer: {_ringBuffer.CapacityBytes / (1024 * 1024)} MB.");
        if (_currentSnapshot.Title != null)
        {
            Log($"Now playing: {_currentSnapshot.Artist} - {_currentSnapshot.Title} (source: {_currentSnapshot.SourceAppId})");
        }
    }

    private volatile bool _captureIsRunning;

    private void OnTrackChanged(TrackInfo newTrack)
    {
        // Fire-and-forget is intentional: GSMTC events arrive on a callback
        // thread we don't want to block, and the split itself is async I/O.
        _ = Task.Run(() => SplitSegmentAsync(newTrack));
    }

    private readonly SemaphoreSlim _splitLock = new(1, 1);
    private volatile bool _stopping;

    private async Task SplitSegmentAsync(TrackInfo newTrack)
    {
        await _splitLock.WaitAsync();
        try
        {
            // _stopping is set before StopAsync ever attempts to acquire this
            // lock, so this check is race-free regardless of which of the two
            // wins the lock: if StopAsync already flagged intent to stop, no
            // further split may mutate _pendingEncodes / _segmentIndex, which
            // is what StopAsync reads right after releasing the lock.
            if (_stopping) return;

            if (_currentSnapshot != null &&
                _currentSnapshot.Title == newTrack.Title &&
                _currentSnapshot.Artist == newTrack.Artist)
            {
                return; // stale event, nothing actually changed
            }

            Log($"Track changed -> {newTrack.Artist} - {newTrack.Title}. Splitting segment.");

            string finishedBaseName = _currentBaseName!;
            string finishedWav = SegmentPath(finishedBaseName, "wav");
            var finishedMeta = _currentSnapshot!;

            _segmentIndex++;
            var nextSnapshot = await _gsmtc.CaptureMetadataAsync();
            string nextBaseName = ComputeBaseName(nextSnapshot);
            nextSnapshot.ThumbnailPath = await _gsmtc.SaveThumbnailAsync(_sessionDir, nextBaseName);

            string nextWav = SegmentPath(nextBaseName, "wav");
            _writer!.SwitchTo(nextWav);

            _currentSnapshot = nextSnapshot;
            _currentBaseName = nextBaseName;
            SaveSnapshotJson(_currentSnapshot, nextBaseName);

            QueueOrDiscardSegment(finishedWav, finishedBaseName, finishedMeta);
        }
        finally
        {
            _splitLock.Release();
        }
    }

    /// <summary>
    /// Either queues wavPath for encoding, or -- if it turned out to hold
    /// less than <see cref="MinSegmentDuration"/> of audio -- deletes it
    /// (and its .meta.json / cover.jpg) right now instead of leaving a
    /// useless near-empty file behind.
    /// </summary>
    private void QueueOrDiscardSegment(string wavPath, string baseName, MetadataSnapshot meta)
    {
        if (IsDegenerateSegment(wavPath))
        {
            DiscardSegmentFiles(wavPath, meta);
            Log($"Discarded near-empty segment (< {MinSegmentDuration.TotalSeconds:0}s of audio): {Path.GetFileName(wavPath)}");
            return;
        }

        // Reserved now (synchronously, under _splitLock) rather than inside
        // the async encode task, so two segments racing to encode can never
        // pick the same not-yet-existing MP3 path in the shared output root.
        string mp3Path = ReserveMp3Path(baseName);
        _finishedSegments.Add((wavPath, meta));
        _pendingEncodes.Add(EncodeSegmentAsync(wavPath, mp3Path, meta));
    }

    /// <summary>
    /// Unlike the WAV base name (unique per session folder by construction),
    /// MP3s from every past session land in the same shared output root, so
    /// this checks both in-memory reservations from this run and files
    /// already on disk from previous runs.
    /// </summary>
    private string ReserveMp3Path(string baseName)
    {
        string candidate = Path.Combine(_finalOutputDir, baseName + ".mp3");
        for (int suffix = 2; _reservedMp3Paths.Contains(candidate) || File.Exists(candidate); suffix++)
        {
            candidate = Path.Combine(_finalOutputDir, $"{baseName} ({suffix}).mp3");
        }
        _reservedMp3Paths.Add(candidate);
        return candidate;
    }

    private bool IsDegenerateSegment(string wavPath)
    {
        var info = new FileInfo(wavPath);
        if (!info.Exists) return true;

        long dataBytes = info.Length - 44; // 44-byte WAV header
        if (dataBytes <= 0) return true;

        var format = _capture.Format;
        if (format is null || format.BlockAlign <= 0 || format.SampleRate <= 0) return false;

        double seconds = (double)dataBytes / format.BlockAlign / format.SampleRate;
        return seconds < MinSegmentDuration.TotalSeconds;
    }

    private static void DiscardSegmentFiles(string wavPath, MetadataSnapshot meta)
    {
        TryDelete(wavPath);
        TryDelete(Path.ChangeExtension(wavPath, ".meta.json"));
        if (meta.ThumbnailPath != null) TryDelete(meta.ThumbnailPath);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup; if something else has it open, leave it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task<bool> EncodeSegmentAsync(string wavPath, string mp3Path, MetadataSnapshot meta)
    {
        bool success = await Mp3Encoder.EncodeAsync(wavPath, mp3Path, meta, _mp3BitrateKbps);

        if (success && _deleteWavAfterEncode)
        {
            TryDelete(wavPath);
            Log($"Deleted source WAV after successful encode: {Path.GetFileName(wavPath)}");
        }

        return success;
    }

    public async Task StopAsync()
    {
        _stopping = true; // must be set before acquiring the lock -- see SplitSegmentAsync
        await _splitLock.WaitAsync();
        try
        {
            _capture.Stop();
            _captureIsRunning = false;
            _writer!.Stop();
            _gsmtc.SetRecordingActive(false);

            string lastWav = SegmentPath(_currentBaseName!, "wav");
            if (_currentSnapshot != null && File.Exists(lastWav))
            {
                QueueOrDiscardSegment(lastWav, _currentBaseName!, _currentSnapshot);
            }
        }
        finally
        {
            _splitLock.Release();
        }

        bool[] results = await Task.WhenAll(_pendingEncodes);

        // _writer.CompletedSegments includes segments QueueOrDiscardSegment
        // already deleted for being too short -- only report the ones that
        // actually survived and were queued for encoding.
        var keptPaths = new HashSet<string>(_finishedSegments.Select(s => s.WavPath), StringComparer.OrdinalIgnoreCase);

        Log("---- Recording summary ----");
        Log($"Segments: {_finishedSegments.Count}");
        foreach (var seg in _writer!.CompletedSegments.Where(s => keptPaths.Contains(s.Path)))
        {
            Log($"  {Path.GetFileName(seg.Path)}: {seg.Duration:mm\\:ss} ({seg.BytesWritten / 1024} KB)");
        }
        Log($"MP3 encodes: {results.Count(r => r)}/{results.Length} succeeded");

        long overruns = _ringBuffer.OverrunCount;
        long discontinuities = _capture.DiscontinuityCount;
        long silenceFrames = _capture.SilenceFramesInserted;
        if (overruns > 0)
        {
            Log($"WARNING: Recording had {overruns} buffer overruns / possible dropouts.");
        }
        if (discontinuities > 0)
        {
            Log($"WARNING: WASAPI reported {discontinuities} data discontinuities " +
                $"({silenceFrames} silence frames inserted to preserve timing).");
        }
        if (overruns == 0 && discontinuities == 0)
        {
            Log("No overruns or discontinuities detected.");
        }
    }

    /// <summary>
    /// "Artist - Title", sanitized for the filesystem, falling back to
    /// "segment_NNN" when GSMTC has no metadata yet. De-duplicated against
    /// every base name already used this session (e.g. a looped track)
    /// by appending " (2)", " (3)", etc.
    /// </summary>
    private string ComputeBaseName(MetadataSnapshot snapshot)
    {
        string name;
        bool hasArtist = !string.IsNullOrWhiteSpace(snapshot.Artist);
        bool hasTitle = !string.IsNullOrWhiteSpace(snapshot.Title);
        if (hasArtist && hasTitle) name = $"{snapshot.Artist} - {snapshot.Title}";
        else if (hasTitle) name = snapshot.Title!;
        else name = $"segment_{_segmentIndex:D3}";

        name = SanitizeFileName(name);

        string candidate = name;
        for (int suffix = 2; !_usedBaseNames.Add(candidate); suffix++)
        {
            candidate = $"{name} ({suffix})";
        }
        return candidate;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length > 150) result = result[..150].TrimEnd();
        return result.Length == 0 ? "Unknown" : result;
    }

    private string SegmentPath(string baseName, string ext) => Path.Combine(_sessionDir, $"{baseName}.{ext}");

    private void SaveSnapshotJson(MetadataSnapshot snapshot, string baseName)
        => snapshot.Save(Path.Combine(_sessionDir, $"{baseName}.meta.json"));

    private void Log(string message)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
        LogEmitted?.Invoke(message);
    }

    public ValueTask DisposeAsync()
    {
        // _gsmtc is owned by the caller (see constructor) -- only unsubscribe,
        // never dispose it here; it's shared across recording sessions.
        _gsmtc.TrackChanged -= OnTrackChanged;
        _capture.Dispose();
        _writer?.Dispose();
        return ValueTask.CompletedTask;
    }
}
