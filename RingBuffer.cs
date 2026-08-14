namespace WasapiRecorder;

/// <summary>
/// Fixed-size single-producer/single-consumer byte ring buffer.
/// Producer = WASAPI capture thread (TryWrite must never block or allocate).
/// Consumer = WAV writer thread (Read drains whatever is available).
/// If the producer outruns the consumer the buffer fills up; TryWrite then
/// drops the incoming packet and bumps <see cref="OverrunCount"/> instead of
/// blocking, because a blocked capture thread means a lost audio callback.
/// </summary>
public sealed class RingBuffer
{
    private readonly byte[] _buffer;
    private readonly int _capacity;

    // Monotonically increasing byte counters (never wrapped themselves; only
    // the index into _buffer wraps). This keeps "available bytes" a simple
    // subtraction with no ambiguity between "empty" and "full".
    private long _writePos; // written only by producer, read by both
    private long _readPos;  // written only by consumer, read by both

    private long _overrunCount;
    private long _totalBytesWritten;
    private long _totalBytesDropped;

    public RingBuffer(int capacityBytes)
    {
        if (capacityBytes <= 0) throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        _capacity = capacityBytes;
        _buffer = new byte[capacityBytes];
    }

    public int CapacityBytes => _capacity;
    public long OverrunCount => Interlocked.Read(ref _overrunCount);
    public long TotalBytesWritten => Interlocked.Read(ref _totalBytesWritten);
    public long TotalBytesDropped => Interlocked.Read(ref _totalBytesDropped);

    public long BytesAvailable
    {
        get
        {
            long w = Volatile.Read(ref _writePos);
            long r = Volatile.Read(ref _readPos);
            return w - r;
        }
    }

    /// <summary>
    /// Producer side. Never blocks, never allocates, never throws on overrun.
    /// Returns false (and increments OverrunCount) if there was not enough
    /// free space, in which case the whole chunk is dropped as a unit so the
    /// stream doesn't get partially-written frames spliced into it.
    /// </summary>
    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return true;

        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        long free = _capacity - (w - r);

        if (data.Length > free)
        {
            Interlocked.Increment(ref _overrunCount);
            Interlocked.Add(ref _totalBytesDropped, data.Length);
            return false;
        }

        int start = (int)(w % _capacity);
        int firstChunk = Math.Min(data.Length, _capacity - start);
        data[..firstChunk].CopyTo(_buffer.AsSpan(start, firstChunk));
        if (firstChunk < data.Length)
        {
            data[firstChunk..].CopyTo(_buffer.AsSpan(0, data.Length - firstChunk));
        }

        Interlocked.Add(ref _totalBytesWritten, data.Length);
        // Publish last: consumer must not see the new writePos before the bytes land.
        Volatile.Write(ref _writePos, w + data.Length);
        return true;
    }

    /// <summary>
    /// Producer-side zero fill for WASAPI silent packets and confirmed packet
    /// gaps. Clears the ring storage directly, avoiding a scratch-buffer loop.
    /// Like <see cref="TryWrite"/>, the write is all-or-nothing.
    /// </summary>
    public bool TryWriteSilence(int byteCount)
    {
        if (byteCount < 0) throw new ArgumentOutOfRangeException(nameof(byteCount));
        if (byteCount == 0) return true;

        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        long free = _capacity - (w - r);

        if (byteCount > free)
        {
            Interlocked.Increment(ref _overrunCount);
            Interlocked.Add(ref _totalBytesDropped, byteCount);
            return false;
        }

        int start = (int)(w % _capacity);
        int firstChunk = Math.Min(byteCount, _capacity - start);
        _buffer.AsSpan(start, firstChunk).Clear();
        if (firstChunk < byteCount)
        {
            _buffer.AsSpan(0, byteCount - firstChunk).Clear();
        }

        Interlocked.Add(ref _totalBytesWritten, byteCount);
        Volatile.Write(ref _writePos, w + byteCount);
        return true;
    }

    /// <summary>
    /// Consumer side. Copies up to dest.Length bytes into dest and returns
    /// how many bytes were actually available/copied. Never blocks.
    /// </summary>
    public int Read(Span<byte> dest)
    {
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        long available = w - r;
        if (available <= 0) return 0;

        int count = (int)Math.Min(available, dest.Length);
        int start = (int)(r % _capacity);
        int firstChunk = Math.Min(count, _capacity - start);
        _buffer.AsSpan(start, firstChunk).CopyTo(dest);
        if (firstChunk < count)
        {
            _buffer.AsSpan(0, count - firstChunk).CopyTo(dest[firstChunk..]);
        }

        Volatile.Write(ref _readPos, r + count);
        return count;
    }
}
