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
/// Supports switching to a new output file mid-stream (<see cref="SwitchTo"/>)
/// so a GSMTC track change can start a new WAV/MP3 without stopping the
/// capture thread or dropping a single sample.
/// </summary>
public sealed class WavWriter : IDisposable
{
    private const int HeaderSize = 44;

    private readonly RingBuffer _ringBuffer;
    private readonly SemaphoreSlim _dataAvailable;
    private readonly AudioFormat _format;
    private readonly Func<bool> _captureRunning;

    private readonly object _targetLock = new();
    private FileStream? _currentFile;
    private long _currentBytesWritten;
    private readonly List<CompletedSegment> _completedSegments = new();

    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _drainComplete;
    private Exception? _threadException;

    public record CompletedSegment(string Path, long BytesWritten, TimeSpan Duration);

    public IReadOnlyList<CompletedSegment> CompletedSegments => _completedSegments;

    public WavWriter(RingBuffer ringBuffer, SemaphoreSlim dataAvailable, AudioFormat format, Func<bool> captureRunning)
    {
        _ringBuffer = ringBuffer;
        _dataAvailable = dataAvailable;
        _format = format;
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
    /// Finalizes the current file's header and atomically switches subsequent
    /// writes to a new file. Safe to call from any thread; the actual switch
    /// happens inside the writer thread's drain loop so no bytes are lost or
    /// mis-routed between segments.
    /// </summary>
    public void SwitchTo(string newPath)
    {
        lock (_targetLock)
        {
            FinalizeCurrentFileLocked();
            OpenNewFileLocked(newPath);
        }
    }

    public void Stop()
    {
        _stopRequested = true;
        _thread?.Join(TimeSpan.FromSeconds(10));
        lock (_targetLock)
        {
            FinalizeCurrentFileLocked();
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

    private void FinalizeCurrentFileLocked()
    {
        if (_currentFile == null) return;
        PatchHeader(_currentFile, _currentBytesWritten);
        string path = _currentFile.Name;
        _currentFile.Flush(true);
        _currentFile.Dispose();

        double seconds = _format.BlockAlign > 0
            ? (double)_currentBytesWritten / _format.BlockAlign / _format.SampleRate
            : 0;
        _completedSegments.Add(new CompletedSegment(path, _currentBytesWritten, TimeSpan.FromSeconds(seconds)));

        _currentFile = null;
        _currentBytesWritten = 0;
    }

    private void Run()
    {
        try
        {
            byte[] chunk = new byte[256 * 1024];
            while (true)
            {
                _dataAvailable.Wait(500);
                // Drain everything currently buffered, regardless of whether
                // the wait timed out or was signaled -- either way there may
                // be data sitting in the ring buffer.
                int read;
                do
                {
                    read = _ringBuffer.Read(chunk);
                    if (read > 0) WriteChunk(chunk.AsSpan(0, read));
                } while (read == chunk.Length);

                if (_stopRequested && !_captureRunning() && _ringBuffer.BytesAvailable == 0)
                {
                    break;
                }
            }
            _drainComplete = true;
        }
        catch (Exception ex)
        {
            _threadException = ex;
        }
    }

    private void WriteChunk(ReadOnlySpan<byte> data)
    {
        lock (_targetLock)
        {
            if (_currentFile == null) return; // between SwitchTo calls; extremely narrow window
            _currentFile.Write(data);
            _currentBytesWritten += data.Length;
        }
    }

    private void WritePlaceholderHeader(FileStream fs)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        BuildHeader(header, dataBytes: 0, _format);
        fs.Write(header);
    }

    private void PatchHeader(FileStream fs, long dataBytes)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        BuildHeader(header, dataBytes, _format);
        long pos = fs.Position;
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header);
        fs.Seek(pos, SeekOrigin.Begin);
    }

    private static void BuildHeader(Span<byte> header, long dataBytes, AudioFormat format)
    {
        int byteRate = format.SampleRate * format.BlockAlign;
        ushort formatTag = format.IsFloat ? (ushort)3 : (ushort)1; // WAVE_FORMAT_IEEE_FLOAT : WAVE_FORMAT_PCM
        uint riffSize = (uint)(36 + dataBytes);

        Encoding.ASCII.GetBytes("RIFF").CopyTo(header);
        BitConverter.TryWriteBytes(header[4..], riffSize);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header[8..]);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header[12..]);
        BitConverter.TryWriteBytes(header[16..], (uint)16);
        BitConverter.TryWriteBytes(header[20..], formatTag);
        BitConverter.TryWriteBytes(header[22..], (ushort)format.Channels);
        BitConverter.TryWriteBytes(header[24..], (uint)format.SampleRate);
        BitConverter.TryWriteBytes(header[28..], (uint)byteRate);
        BitConverter.TryWriteBytes(header[32..], (ushort)format.BlockAlign);
        BitConverter.TryWriteBytes(header[34..], (ushort)format.BitsPerSample);
        Encoding.ASCII.GetBytes("data").CopyTo(header[36..]);
        BitConverter.TryWriteBytes(header[40..], (uint)dataBytes);
    }

    public void Dispose()
    {
        if (!_drainComplete) Stop();
        lock (_targetLock) _currentFile?.Dispose();
    }
}
