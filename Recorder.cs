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
    private readonly PostCaptureEncodeQueue _encodeQueue = new();
    private readonly List<(string WavPath, MetadataSnapshot Meta)> _finishedSegments = new();
    private readonly object _segmentLock = new();
    private readonly List<Task> _pendingSplitFinalizations = new();
    private Task _currentMetadataTask = Task.CompletedTask;
    private volatile bool _acceptTrackChanges;

    /// <summary>Raised for every status line, in addition to (not instead of) Console.WriteLine.</summary>
    public event Action<string>? LogEmitted;

    /// <summary>Raised when capture or WAV writing stops unexpectedly while a recording is active.</summary>
    public event Action<Recorder, Exception>? CaptureFailed;

    public bool IsRecording => _captureIsRunning;
    public Exception? CaptureFailure => _capture.Failure;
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
    public Recorder(
        GsmtcTracker gsmtc,
        string outputRootDir,
        int mp3BitrateKbps = 320,
        bool deleteWavAfterEncode = false,
        string? sourceAppId = null,
        string? sourceProcessName = null)
    {
        _gsmtc = gsmtc;
        _finalOutputDir = outputRootDir;
        _mp3BitrateKbps = mp3BitrateKbps;
        _deleteWavAfterEncode = deleteWavAfterEncode;
        _requestedSourceAppId = string.IsNullOrWhiteSpace(sourceAppId) ? null : sourceAppId;

        if (_requestedSourceAppId != null)
        {
            bool resolved = !string.IsNullOrWhiteSpace(sourceProcessName)
                ? ProcessAudioTarget.TryResolveProcessId(sourceProcessName + ".exe", out uint pid, out string? processName)
                : ProcessAudioTarget.TryResolveProcessId(_requestedSourceAppId, out pid, out processName);
            if (!resolved)
            {
                throw new InvalidOperationException(
                    $"Cannot isolate audio for '{_requestedSourceAppId}' because its running process could not be resolved. " +
                    "No recording was started. Start that app and try again, or explicitly select Auto to record the system mix.");
            }
            _targetProcessId = pid;
            _targetProcessName = processName;
        }

        Directory.CreateDirectory(outputRootDir);
        _sessionDir = Path.Combine(outputRootDir, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(_sessionDir);
        Cleanup.CreateSessionMarker(_sessionDir);

        // 48kHz stereo float32 = ~384 KB/sec; 30s gives ~11.5MB of headroom.
        // Actual capacity is recalculated once the real mix format is known,
        // but this sizing rationale from the spec still applies at any rate.
        int approxBytesPerSecond = 48_000 * 2 * 4;
        _ringBuffer = new RingBuffer(approxBytesPerSecond * RingBufferSeconds);
        _capture = new CaptureThread(_ringBuffer, _dataAvailable, _targetProcessId, includeProcessTree: true);
        _capture.Faulted += OnCaptureFaulted;
    }

    public async Task StartAsync()
    {
        _gsmtc.TrackChanged += OnTrackChanged;
        _gsmtc.SetRecordingActive(true);

        // Fail before opening a capture stream if the mandatory track-end
        // encoder is missing or broken. This avoids completing a long
        // recording only to discover that MP3 output was never possible.
        string ffmpegVersion = await Mp3Encoder.VerifyAvailableAsync().ConfigureAwait(false);
        Log($"MP3 encoder ready: {ffmpegVersion}");

        _capture.Start(); // negotiates format only; does NOT start the audio stream yet
        var format = _capture.Format!;

        if (_targetProcessId is uint pid2)
        {
            Log($"Audio isolated to '{_targetProcessName}' (PID {pid2}) and its child processes.");
        }
        _writer = new WavWriter(_ringBuffer, _dataAvailable, format, captureRunning: () => _captureIsRunning);
        _writer.Faulted += OnWriterFaulted;

        MetadataCapture initialMetadata = _gsmtc.CaptureMetadata();
        _currentSnapshot = initialMetadata.Snapshot;
        _currentBaseName = ComputeBaseName(_currentSnapshot);

        string wavPath = SegmentPath(_currentBaseName, "wav");
        _writer.Start(wavPath); // pre-opens file + placeholder header, starts drain thread

        // Thumbnail/JSON work is deliberately not awaited here. The writer is
        // ready, so begin capture immediately and persist metadata in parallel.
        _currentMetadataTask = Task.Run(() => PersistMetadataAsync(initialMetadata, _currentBaseName));

        // Only now, with the output file open and the writer thread already
        // draining, do we let the capture thread call IAudioClient::Start().
        _captureIsRunning = true;
        _acceptTrackChanges = true;
        try
        {
            _capture.BeginCapture();
        }
        catch
        {
            _acceptTrackChanges = false;
            throw;
        }
        if (!_captureIsRunning)
        {
            throw new InvalidOperationException("WASAPI capture stopped during recording startup.", CaptureFailure);
        }

        Log($"Recording started. Format: {format.SampleRate}Hz {format.Channels}ch {format.BitsPerSample}bit. " +
            $"Ring buffer: {_ringBuffer.CapacityBytes / (1024 * 1024)} MB.");
        if (_currentSnapshot.Title != null)
        {
            Log($"Now playing: {_currentSnapshot.Artist} - {_currentSnapshot.Title} (source: {_currentSnapshot.SourceAppId})");
        }
    }

    private volatile bool _captureIsRunning;
    private readonly object _stopTaskLock = new();
    private Task? _stopTask;

    private void OnCaptureFaulted(Exception exception)
    {
        // This callback runs on the capture worker. Publish the failed state
        // immediately, but move joins, disk finalization, and encoding to a
        // separate task so the worker can finish releasing its COM objects.
        _captureIsRunning = false;
        if (_writer != null)
        {
            Task stopTask = StopAsync();
            _ = ObserveAutomaticStopAsync(stopTask);
        }

        try
        {
            CaptureFailed?.Invoke(this, exception);
        }
        catch
        {
            // A UI/status observer must not interfere with finalization.
        }
    }

    private void OnWriterFaulted(Exception exception)
    {
        _captureIsRunning = false;
        Task stopTask = StopAsync();
        _ = ObserveAutomaticStopAsync(stopTask);

        try
        {
            CaptureFailed?.Invoke(this, new IOException("WAV writing stopped unexpectedly.", exception));
        }
        catch
        {
            // A UI/status observer must not interfere with finalization.
        }
    }

    private async Task ObserveAutomaticStopAsync(Task stopTask)
    {
        try
        {
            await stopTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"ERROR: Recording cleanup after capture failure was incomplete: {ex.Message}");
        }
    }

    private void OnTrackChanged(TrackInfo newTrack)
    {
        string? changeLog = null;
        Exception? splitError = null;
        lock (_segmentLock)
        {
            if (_stopping || !_acceptTrackChanges || _writer == null) return;

            if (_currentSnapshot != null &&
                _currentSnapshot.Title == newTrack.Title &&
                _currentSnapshot.Artist == newTrack.Artist)
            {
                return; // stale event, nothing actually changed
            }

            WavWriter.SplitMarker? marker = null;
            try
            {
                // This is the timing-critical control operation: while the
                // writer is excluded from consuming another chunk, snapshot
                // the producer's accepted-frame counter and enqueue a marker.
                marker = _writer.MarkSplitBoundary();

                string finishedBaseName = _currentBaseName!;
                string finishedWav = SegmentPath(finishedBaseName, "wav");
                MetadataSnapshot finishedMeta = _currentSnapshot!;
                Task finishedMetadataTask = _currentMetadataTask;

                _segmentIndex++;
                MetadataCapture nextMetadata = _gsmtc.CaptureMetadata(newTrack);
                string nextBaseName = ComputeBaseName(nextMetadata.Snapshot);
                string nextWav = SegmentPath(nextBaseName, "wav");

                _writer.CompleteSplit(marker, nextWav);

                _currentSnapshot = nextMetadata.Snapshot;
                _currentBaseName = nextBaseName;
                _currentMetadataTask = Task.Run(() => PersistMetadataAsync(nextMetadata, nextBaseName));

                Task finalization = Task.Run(() => FinalizeSplitAsync(
                    marker.Completion,
                    finishedMetadataTask,
                    finishedWav,
                    finishedBaseName,
                    finishedMeta));
                _pendingSplitFinalizations.Add(finalization);
                changeLog = $"Track changed -> {newTrack.Artist} - {newTrack.Title}. " +
                    $"Split marked at frame {marker.BoundaryFrame}.";
            }
            catch (Exception ex)
            {
                if (marker != null) _writer.CancelSplit(marker);
                splitError = ex;
            }
        }

        if (changeLog != null) Log(changeLog);
        if (splitError != null) Log($"ERROR: Could not schedule track split: {splitError.Message}");
    }

    private volatile bool _stopping;

    private async Task PersistMetadataAsync(MetadataCapture capture, string baseName)
    {
        capture.Snapshot.ThumbnailPath = await _gsmtc.SaveThumbnailAsync(capture, _sessionDir, baseName)
            .ConfigureAwait(false);
        SaveSnapshotJson(capture.Snapshot, baseName);
    }

    private async Task FinalizeSplitAsync(
        Task<WavWriter.CompletedSegment> writerCompletion,
        Task finishedMetadataTask,
        string finishedWav,
        string finishedBaseName,
        MetadataSnapshot finishedMeta)
    {
        await writerCompletion.ConfigureAwait(false);

        Exception? metadataError = null;
        try
        {
            await finishedMetadataTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            metadataError = new InvalidOperationException(
                $"Could not persist metadata for {Path.GetFileName(finishedWav)}.", ex);
        }

        lock (_segmentLock)
        {
            QueueOrDiscardSegment(finishedWav, finishedBaseName, finishedMeta);
        }

        if (metadataError != null) throw metadataError;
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

        // The WAV header and matching metadata are complete at this point.
        // Queue it for the one bounded background worker; if another track is
        // already encoding, this segment waits without blocking capture.
        string mp3Path = ReserveMp3Path(baseName);
        _finishedSegments.Add((wavPath, meta));
        _encodeQueue.Enqueue(wavPath, () => EncodeSegmentAsync(wavPath, mp3Path, meta));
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

        WavWriter.CompletedSegment? completed = _writer?.CompletedSegments
            .LastOrDefault(segment => string.Equals(segment.Path, wavPath, StringComparison.OrdinalIgnoreCase));
        long dataBytes;
        if (completed != null)
        {
            dataBytes = completed.BytesWritten;
        }
        else
        {
            AudioFormat? fallbackFormat = _capture.Format;
            if (fallbackFormat == null) return false;
            dataBytes = info.Length - WavWriter.GetHeaderSize(fallbackFormat);
        }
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
        Log($"Encoding finalized track in background: {Path.GetFileName(wavPath)} -> {Path.GetFileName(mp3Path)}");
        bool success;
        try
        {
            success = await Mp3Encoder.EncodeAsync(wavPath, mp3Path, meta, _mp3BitrateKbps)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"ERROR: MP3 encode failed for {Path.GetFileName(wavPath)}: {ex.Message}");
            throw;
        }

        Log($"Created MP3: {mp3Path}");

        if (success && _deleteWavAfterEncode)
        {
            TryDelete(wavPath);
            Log($"Deleted source WAV after successful encode: {Path.GetFileName(wavPath)}");
        }

        return success;
    }

    public Task StopAsync()
    {
        lock (_stopTaskLock)
        {
            if (_stopTask == null)
            {
                // Publish stop intent before scheduling cleanup so a GSMTC
                // callback cannot slip in and start another segment.
                lock (_segmentLock)
                {
                    _stopping = true;
                    _acceptTrackChanges = false;
                }
                _stopTask = Task.Run(StopCoreAsync);
            }
            return _stopTask;
        }
    }

    private async Task StopCoreAsync()
    {
        var errors = new List<Exception>();

        try
        {
            // The original worker exception is already published through
            // CaptureFailed/CaptureFailure. Join without rethrowing it so
            // finalization can report only cleanup failures.
            _capture.StopForFinalization();
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException("WASAPI capture did not stop cleanly.", ex));
        }
        finally
        {
            _captureIsRunning = false;
        }

        bool writerFinalized = _writer == null;
        if (_writer != null)
        {
            try
            {
                _writer.Stop();
                writerFinalized = true;
            }
            catch (Exception ex)
            {
                writerFinalized = _writer.FinalizationCompleted;
                errors.Add(new InvalidOperationException("WAV writer did not finalize cleanly.", ex));
            }
        }

        try
        {
            _gsmtc.SetRecordingActive(false);
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException("Could not reset media-session recording state.", ex));
        }

        Task[] splitFinalizations;
        Task currentMetadataTask;
        string? currentBaseName;
        MetadataSnapshot? currentSnapshot;
        lock (_segmentLock)
        {
            splitFinalizations = _pendingSplitFinalizations.ToArray();
            currentMetadataTask = _currentMetadataTask;
            currentBaseName = _currentBaseName;
            currentSnapshot = _currentSnapshot;
        }

        if (splitFinalizations.Length > 0)
        {
            try
            {
                await Task.WhenAll(splitFinalizations).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(new InvalidOperationException("One or more track splits did not finalize cleanly.", ex));
            }
        }

        try
        {
            await currentMetadataTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException("Could not persist metadata for the final segment.", ex));
        }

        if (writerFinalized && currentBaseName != null && currentSnapshot != null)
        {
            string lastWav = SegmentPath(currentBaseName, "wav");
            if (File.Exists(lastWav))
            {
                try
                {
                    lock (_segmentLock)
                    {
                        QueueOrDiscardSegment(lastWav, currentBaseName, currentSnapshot);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(new InvalidOperationException("Could not queue the final recording segment.", ex));
                }
            }
        }

        // Stop accepting work, then await the one worker. It may already have
        // converted earlier track splits while capture continued; the final
        // segment is guaranteed complete before this returns.
        IReadOnlyList<PostCaptureEncodeQueue.Outcome> encodeOutcomes =
            await _encodeQueue.CompleteAndDrainAsync().ConfigureAwait(false);
        foreach (PostCaptureEncodeQueue.Outcome outcome in encodeOutcomes)
        {
            if (outcome.Exception != null)
            {
                errors.Add(new InvalidOperationException(
                    $"MP3 encode failed unexpectedly for {Path.GetFileName(outcome.Description)}.", outcome.Exception));
            }
            else if (!outcome.Success)
            {
                errors.Add(new InvalidOperationException(
                    $"MP3 encoding returned no output for {Path.GetFileName(outcome.Description)}."));
            }
        }
        bool[] results = encodeOutcomes.Select(outcome => outcome.Success).ToArray();

        // _writer.CompletedSegments includes segments QueueOrDiscardSegment
        // already deleted for being too short -- only report the ones that
        // actually survived and were queued for encoding.
        var keptPaths = new HashSet<string>(_finishedSegments.Select(s => s.WavPath), StringComparer.OrdinalIgnoreCase);

        Log("---- Recording summary ----");
        Log($"Segments: {_finishedSegments.Count}");
        foreach (var seg in (_writer?.CompletedSegments ?? Array.Empty<WavWriter.CompletedSegment>()).Where(s => keptPaths.Contains(s.Path)))
        {
            Log($"  {Path.GetFileName(seg.Path)}: {seg.Duration:mm\\:ss} ({seg.BytesWritten / 1024} KB)");
        }
        Log($"MP3 encodes: {results.Count(r => r)}/{results.Length} succeeded");

        long overruns = _ringBuffer.OverrunCount;
        long discontinuities = _capture.DiscontinuityCount;
        long silenceFrames = _capture.SilenceFramesInserted;
        long timestampGaps = _capture.TimestampGapCount;
        long unfilledGapFrames = _capture.GapFramesNotInserted;
        if (overruns > 0)
        {
            Log($"WARNING: Recording had {overruns} buffer overruns / possible dropouts.");
        }
        if (discontinuities > 0)
        {
            Log($"WARNING: WASAPI reported {discontinuities} data discontinuities.");
        }
        if (timestampGaps > 0)
        {
            Log($"Packet timestamps reported {timestampGaps} gap(s): {silenceFrames} silence frames inserted, " +
                $"{unfilledGapFrames} frames left unfilled.");
        }
        if (overruns == 0 && discontinuities == 0 && timestampGaps == 0)
        {
            Log("No overruns, discontinuities, or packet-position gaps detected.");
        }

        if (errors.Count == 1) throw errors[0];
        if (errors.Count > 1) throw new AggregateException("Recording stopped with multiple cleanup errors.", errors);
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

    public async ValueTask DisposeAsync()
    {
        // _gsmtc is owned by the caller (see constructor) -- only unsubscribe,
        // never dispose it here; it's shared across recording sessions.
        _gsmtc.TrackChanged -= OnTrackChanged;
        _capture.Faulted -= OnCaptureFaulted;

        var errors = new List<Exception>();
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }

        try
        {
            _capture.Dispose();
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException("Could not dispose WASAPI capture resources.", ex));
        }

        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException("Could not dispose WAV writer resources.", ex));
        }

        if (errors.Count == 1) throw errors[0];
        if (errors.Count > 1) throw new AggregateException("Recorder disposal encountered multiple errors.", errors);
    }
}
