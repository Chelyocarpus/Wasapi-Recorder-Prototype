using System.Buffers.Binary;
using System.Text;

namespace WasapiRecorder;

/// <summary>
/// Dedicated thread that drains the ring buffer and writes WAV data to disk.
/// The file is opened and a placeholder 44-byte header is written before
/// capture starts; the header is patched with real sizes when the segment
/// is finalized. Because writing is decoupled from capture by the ring
/// buffer, a slow disk (a 200ms hiccup, antivirus scan, etc.) just eats into
/// ring buffer headroom instead of stalling audio capture.
///
/// Supports frame-aligned switching to a new output file mid-stream
/// (<see cref="MarkSplitBoundary"/>) so a GSMTC track change can mark the
/// accepted PCM timeline immediately, even while the writer has a backlog.
/// </summary>
public sealed class WavWriter : IDisposable
{
    private readonly RingBuffer _ringBuffer;
    private readonly SemaphoreSlim _dataAvailable;
    private readonly AudioFormat _format;
    private readonly int _headerSize;
    private readonly long _maximumDataBytes;
    private readonly Func<bool> _captureRunning;

    private readonly object _targetLock = new();
    private FileStream? _currentFile;
    private long _currentBytesWritten;
    private long _totalBytesCommitted;
    private readonly List<CompletedSegment> _completedSegments = new();
    private readonly Queue<SplitMarker> _pendingSwitches = new();
    private long _lastSplitBoundaryBytes;

    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _drainComplete;
    private Exception? _threadException;

    public event Action<Exception>? Faulted;
    public bool FinalizationCompleted { get; private set; }

    public record CompletedSegment(string Path, long BytesWritten, TimeSpan Duration);

    internal sealed class SplitMarker
    {
        internal SplitMarker(long boundaryBytes, int blockAlign)
        {
            BoundaryBytes = boundaryBytes;
            BoundaryFrame = boundaryBytes / blockAlign;
        }

        internal long BoundaryBytes { get; }
        internal string? NewPath { get; set; }
        internal bool IsCanceled { get; set; }
        internal TaskCompletionSource<CompletedSegment> CompletionSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long BoundaryFrame { get; }
        public Task<CompletedSegment> Completion => CompletionSource.Task;
    }

    public IReadOnlyList<CompletedSegment> CompletedSegments => _completedSegments;

    public WavWriter(RingBuffer ringBuffer, SemaphoreSlim dataAvailable, AudioFormat format, Func<bool> captureRunning)
    {
        ValidateFormat(format);
        _ringBuffer = ringBuffer;
        _dataAvailable = dataAvailable;
        _format = format;
        _headerSize = GetHeaderSize(format);
        _maximumDataBytes = GetMaximumDataBytes(format);
        _captureRunning = captureRunning;
    }

    /// <summary>Opens the first output file. Call before the capture thread starts.</summary>
    public void Start(string path)
    {
        OpenNewFile(path);
        _thread = new Thread(Run) { IsBackground = true, Name = "Wav-Writer" };
        _thread.Start();
    }

    /// <summary>
    /// Compatibility wrapper for callers that want to switch at the current
    /// accepted PCM position and wait until the writer reaches it.
    /// </summary>
    public void SwitchTo(string newPath)
    {
        SplitMarker marker = MarkSplitBoundary();
        CompleteSplit(marker, newPath);
        marker.Completion.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Captures an absolute frame marker from the producer timeline while
    /// excluding the writer from consuming past it. The marker may be named
    /// afterward; until then, the writer waits at the exact boundary.
    /// </summary>
    internal SplitMarker MarkSplitBoundary()
    {
        SplitMarker marker;
        lock (_targetLock)
        {
            if (_thread == null) throw new InvalidOperationException("WAV writer has not started.");

            long boundaryBytes = _ringBuffer.TotalBytesWritten;
            if (boundaryBytes % _format.BlockAlign != 0)
            {
                throw new InvalidOperationException("PCM producer position is not frame-aligned.");
            }
            if (boundaryBytes < _totalBytesCommitted || boundaryBytes < _lastSplitBoundaryBytes)
            {
                throw new InvalidOperationException("Split markers must be ordered on the PCM timeline.");
            }

            marker = new SplitMarker(boundaryBytes, _format.BlockAlign);
            _pendingSwitches.Enqueue(marker);
            _lastSplitBoundaryBytes = boundaryBytes;
        }
        WakeWriter();
        return marker;
    }

    internal void CompleteSplit(SplitMarker marker, string newPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPath);
        lock (_targetLock)
        {
            if (marker.IsCanceled) throw new InvalidOperationException("The split marker was canceled.");
            if (marker.NewPath != null) throw new InvalidOperationException("The split marker is already complete.");
            marker.NewPath = newPath;
        }
        WakeWriter();
    }

    internal void CancelSplit(SplitMarker marker)
    {
        lock (_targetLock)
        {
            if (marker.NewPath != null) return;
            marker.IsCanceled = true;
            marker.CompletionSource.TrySetCanceled();
        }
        WakeWriter();
    }

    public void Stop()
    {
        _stopRequested = true;
        lock (_targetLock)
        {
            foreach (SplitMarker marker in _pendingSwitches)
            {
                if (marker.NewPath == null)
                {
                    marker.IsCanceled = true;
                    marker.CompletionSource.TrySetCanceled();
                }
            }
        }
        WakeWriter();

        if (_thread != null && !_thread.Join(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("WAV writer thread did not stop in time.");
        }
        lock (_targetLock)
        {
            FinalizeCurrentFileLocked();
            FinalizationCompleted = true;
        }
        if (_threadException != null)
        {
            throw new InvalidOperationException("WAV writer thread failed.", _threadException);
        }
    }

    private void OpenNewFile(string path)
    {
        lock (_targetLock) OpenNewFileLocked(path);
    }

    private void OpenNewFileLocked(string path)
    {
        var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        WritePlaceholderHeader(fs);
        _currentFile = fs;
        _currentBytesWritten = 0;
    }

    private CompletedSegment? FinalizeCurrentFileLocked()
    {
        if (_currentFile == null) return null;
        PatchHeader(_currentFile, _currentBytesWritten);
        string path = _currentFile.Name;
        _currentFile.Flush(true);
        _currentFile.Dispose();

        double seconds = _format.BlockAlign > 0
            ? (double)_currentBytesWritten / _format.BlockAlign / _format.SampleRate
            : 0;
        var completed = new CompletedSegment(path, _currentBytesWritten, TimeSpan.FromSeconds(seconds));
        _completedSegments.Add(completed);

        _currentFile = null;
        _currentBytesWritten = 0;
        return completed;
    }

    private void Run()
    {
        try
        {
            byte[] chunk = new byte[256 * 1024];
            while (true)
            {
                _dataAvailable.Wait(500);
                while (ProcessOneChunkOrSwitch(chunk)) { }

                if (_stopRequested && !_captureRunning() && _ringBuffer.BytesAvailable == 0)
                {
                    lock (_targetLock)
                    {
                        RemoveCanceledMarkersLocked();
                        if (_pendingSwitches.Count > 0)
                        {
                            throw new InvalidOperationException("A WAV split boundary was not reached before capture ended.");
                        }
                    }
                    break;
                }
            }
            _drainComplete = true;
        }
        catch (Exception ex)
        {
            _threadException = ex;
            FailPendingSwitches(ex);
            try
            {
                Faulted?.Invoke(ex);
            }
            catch
            {
                // A status/finalization observer must not interfere with the
                // writer thread finishing its own failure path.
            }
        }
    }

    private bool ProcessOneChunkOrSwitch(byte[] chunk)
    {
        lock (_targetLock)
        {
            bool madeProgress = false;
            RemoveCanceledMarkersLocked();

            while (_pendingSwitches.TryPeek(out SplitMarker? marker) &&
                   marker.BoundaryBytes == _totalBytesCommitted)
            {
                if (marker.NewPath == null) return madeProgress;

                CompletedSegment completed = FinalizeCurrentFileLocked()
                    ?? throw new InvalidOperationException("No WAV file is open at the split boundary.");
                OpenNewFileLocked(marker.NewPath);
                _pendingSwitches.Dequeue();
                marker.CompletionSource.TrySetResult(completed);
                madeProgress = true;
                RemoveCanceledMarkersLocked();
            }

            if (_pendingSwitches.TryPeek(out SplitMarker? nextMarker) &&
                nextMarker.BoundaryBytes < _totalBytesCommitted)
            {
                throw new InvalidOperationException("The WAV writer passed a scheduled split boundary.");
            }

            int maxRead = chunk.Length;
            if (nextMarker != null)
            {
                long bytesToBoundary = nextMarker.BoundaryBytes - _totalBytesCommitted;
                if (bytesToBoundary == 0) return madeProgress;
                maxRead = (int)Math.Min(maxRead, bytesToBoundary);
            }

            long remainingRiffCapacity = _maximumDataBytes - _currentBytesWritten;
            if (remainingRiffCapacity == 0)
            {
                throw new IOException(
                    "The recording reached the classic RIFF/WAV 4 GiB size limit. " +
                    "The WAV was finalized at the last representable frame; start a new recording segment.");
            }
            maxRead = (int)Math.Min(maxRead, remainingRiffCapacity);

            int read = _ringBuffer.Read(chunk.AsSpan(0, maxRead));
            if (read == 0) return madeProgress;
            if (_currentFile == null) throw new InvalidOperationException("No WAV file is open for captured audio.");

            _currentFile.Write(chunk.AsSpan(0, read));
            _currentBytesWritten += read;
            _totalBytesCommitted += read;
            return true;
        }
    }

    private void RemoveCanceledMarkersLocked()
    {
        while (_pendingSwitches.TryPeek(out SplitMarker? marker) && marker.IsCanceled)
        {
            _pendingSwitches.Dequeue();
        }
    }

    private void FailPendingSwitches(Exception exception)
    {
        lock (_targetLock)
        {
            while (_pendingSwitches.TryDequeue(out SplitMarker? marker))
            {
                marker.CompletionSource.TrySetException(exception);
            }
        }
    }

    private void WakeWriter()
    {
        try
        {
            _dataAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void WritePlaceholderHeader(FileStream fs)
    {
        Span<byte> header = stackalloc byte[_headerSize];
        BuildHeader(header, dataBytes: 0, _format);
        fs.Write(header);
    }

    private void PatchHeader(FileStream fs, long dataBytes)
    {
        Span<byte> header = stackalloc byte[_headerSize];
        BuildHeader(header, dataBytes, _format);
        long pos = fs.Position;
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header);
        fs.Seek(pos, SeekOrigin.Begin);
    }

    internal static int GetHeaderSize(AudioFormat format)
        => format.UseExtensibleWaveFormat ? 68 : 44;

    internal static long GetMaximumDataBytes(AudioFormat format)
    {
        long containerLimit = uint.MaxValue - (GetHeaderSize(format) - 8L);
        return containerLimit - containerLimit % format.BlockAlign;
    }

    internal static void ValidateDataLength(AudioFormat format, long dataBytes)
    {
        if (dataBytes < 0 || dataBytes > GetMaximumDataBytes(format) || dataBytes % format.BlockAlign != 0)
        {
            throw new IOException("The data cannot be represented by a classic RIFF/WAV header.");
        }
    }

    private static void BuildHeader(Span<byte> header, long dataBytes, AudioFormat format)
    {
        int expectedHeaderSize = GetHeaderSize(format);
        if (header.Length != expectedHeaderSize) throw new ArgumentException("Incorrect WAV header buffer size.", nameof(header));
        ValidateDataLength(format, dataBytes);

        uint byteRate = checked((uint)((long)format.SampleRate * format.BlockAlign));
        uint riffSize = checked((uint)(dataBytes + expectedHeaderSize - 8L));
        uint dataSize = checked((uint)dataBytes);

        Encoding.ASCII.GetBytes("RIFF").CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], riffSize);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header[8..]);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], format.UseExtensibleWaveFormat ? 40u : 16u);

        ushort formatTag = format.UseExtensibleWaveFormat
            ? WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE
            : format.IsFloat ? WAVEFORMATEX.WAVE_FORMAT_IEEE_FLOAT : WAVEFORMATEX.WAVE_FORMAT_PCM;
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], checked((ushort)format.Channels));
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], checked((uint)format.SampleRate));
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], checked((ushort)format.BlockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], checked((ushort)format.BitsPerSample));

        int dataChunkOffset;
        if (format.UseExtensibleWaveFormat)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(header[36..38], 22);
            BinaryPrimitives.WriteUInt16LittleEndian(header[38..40], checked((ushort)format.EffectiveValidBitsPerSample));
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], format.ChannelMask);
            Guid subtype = format.IsFloat
                ? ComGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
                : ComGuids.KSDATAFORMAT_SUBTYPE_PCM;
            if (!subtype.TryWriteBytes(header[44..60]))
            {
                throw new InvalidOperationException("Could not write the WAV extensible subtype.");
            }
            dataChunkOffset = 60;
        }
        else
        {
            dataChunkOffset = 36;
        }

        Encoding.ASCII.GetBytes("data").CopyTo(header[dataChunkOffset..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[(dataChunkOffset + 4)..(dataChunkOffset + 8)], dataSize);
    }

    private static void ValidateFormat(AudioFormat format)
    {
        if (format.SampleRate <= 0 || format.Channels <= 0 || format.Channels > ushort.MaxValue ||
            format.BitsPerSample <= 0 || format.BitsPerSample > ushort.MaxValue || format.BitsPerSample % 8 != 0 ||
            format.BlockAlign <= 0 || format.BlockAlign > ushort.MaxValue)
        {
            throw new ArgumentException("The WAV format contains invalid dimensions.", nameof(format));
        }
        if (format.BlockAlign != format.Channels * (format.BitsPerSample / 8))
        {
            throw new ArgumentException("The WAV format's block alignment is inconsistent.", nameof(format));
        }
        if (format.EffectiveValidBitsPerSample <= 0 || format.EffectiveValidBitsPerSample > format.BitsPerSample)
        {
            throw new ArgumentException("The WAV valid-bit count is inconsistent.", nameof(format));
        }
        if (!format.UseExtensibleWaveFormat &&
            (format.ChannelMask != 0 || format.EffectiveValidBitsPerSample != format.BitsPerSample || format.Channels > 2))
        {
            throw new ArgumentException("Channel masks, non-container valid bits, and multichannel WAV require WAVEFORMATEXTENSIBLE.", nameof(format));
        }
    }

    public void Dispose()
    {
        if (!_drainComplete) Stop();
        lock (_targetLock) _currentFile?.Dispose();
    }
}
