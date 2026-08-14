using System.Runtime.InteropServices;

namespace WasapiRecorder;

/// <summary>Immutable description of the PCM format the capture thread negotiated.</summary>
public sealed record AudioFormat(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int BlockAlign,
    bool IsFloat,
    int ValidBitsPerSample = 0,
    uint ChannelMask = 0,
    bool UseExtensibleWaveFormat = false)
{
    public int EffectiveValidBitsPerSample => ValidBitsPerSample == 0 ? BitsPerSample : ValidBitsPerSample;
}

/// <summary>
/// Owns one dedicated, MMCSS-boosted OS thread that does WASAPI loopback
/// capture -- either of the default render (speaker) device (the whole
/// system mix), or, if targetProcessId is given, of one process (and
/// optionally its child processes) specifically via Windows' process-loopback
/// activation. That's the only thing that differs between the two modes;
/// everything past acquiring an IAudioClient is identical.
///
/// Hard rule enforced by this class: the capture loop body only ever calls
/// GetBuffer / memcpy-into-ring-buffer / ReleaseBuffer. No disk I/O, no
/// GSMTC calls, no logging, no allocation beyond what COM itself returns.
/// Everything else (format negotiation, COM setup, MMCSS) happens once
/// before the loop starts.
/// </summary>
public sealed class CaptureThread : IDisposable
{
    private readonly RingBuffer _ringBuffer;
    private readonly SemaphoreSlim _dataAvailable;
    private readonly uint? _targetProcessId;
    private readonly bool _includeProcessTree;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private Exception? _threadException;

    internal const AUDCLNT_STREAMFLAGS ProcessLoopbackStreamFlags =
        AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_LOOPBACK |
        AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
        AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
        AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

    private long _totalFramesCaptured;
    private long _silenceFramesInserted;
    private long _gapFramesNotInserted;
    private long _timestampGapCount;
    private long _discontinuityCount;
    private long _firstDiscontinuityFrame = -1;

    public AudioFormat? Format { get; private set; }
    public long TotalFramesCaptured => Interlocked.Read(ref _totalFramesCaptured);
    public long SilenceFramesInserted => Interlocked.Read(ref _silenceFramesInserted);
    public long GapFramesNotInserted => Interlocked.Read(ref _gapFramesNotInserted);
    public long TimestampGapCount => Interlocked.Read(ref _timestampGapCount);
    public long DiscontinuityCount => Interlocked.Read(ref _discontinuityCount);
    public long? FirstDiscontinuityFrame
    {
        get
        {
            long frame = Interlocked.Read(ref _firstDiscontinuityFrame);
            return frame < 0 ? null : frame;
        }
    }
    public Exception? Failure => Volatile.Read(ref _threadException);

    /// <summary>Raised once when the capture worker terminates because of an unexpected failure.</summary>
    public event Action<Exception>? Faulted;

    private readonly ManualResetEventSlim _formatReady = new(false);
    private readonly ManualResetEventSlim _beginCaptureSignal = new(false);
    private readonly ManualResetEventSlim _captureStarted = new(false);

    /// <summary>
    /// targetProcessId null = default-device loopback (the whole system
    /// mix, the original behavior). Non-null = isolate to that process
    /// (see ProcessAudioTarget for how a GSMTC source id becomes a PID).
    /// </summary>
    public CaptureThread(RingBuffer ringBuffer, SemaphoreSlim dataAvailable, uint? targetProcessId = null, bool includeProcessTree = true)
    {
        _ringBuffer = ringBuffer;
        _dataAvailable = dataAvailable;
        _targetProcessId = targetProcessId;
        _includeProcessTree = includeProcessTree;
    }

    /// <summary>
    /// Negotiates the device format and prepares the WASAPI client, but does
    /// NOT start the audio stream yet. Blocks until <see cref="Format"/> is
    /// known. This lets the caller pre-open the WAV file (which needs the
    /// format for its header) and start the writer thread before a single
    /// frame is captured, per the "open output file before capture starts"
    /// rule -- call <see cref="BeginCapture"/> once that's done.
    /// </summary>
    public void Start()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "WASAPI-Capture",
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();

        if (!_formatReady.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("WASAPI capture thread did not initialize in time.");
        }
        if (Failure is Exception failure)
        {
            throw new InvalidOperationException("WASAPI capture thread failed to start.", failure);
        }
    }

    /// <summary>
    /// Releases the capture thread to call IAudioClient::Start() and waits for
    /// that call to succeed. The caller must not advertise an active recording
    /// until this method returns.
    /// </summary>
    public void BeginCapture()
    {
        _beginCaptureSignal.Set();
        if (!_captureStarted.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("WASAPI capture stream did not start in time.");
        }
        if (Failure is Exception failure)
        {
            throw new InvalidOperationException("WASAPI capture stream failed to start.", failure);
        }
        if (_stopRequested)
        {
            throw new InvalidOperationException("WASAPI capture stream stopped before it could start.");
        }
    }

    public void Stop() => StopCore(throwOnCaptureFailure: true);

    internal void StopForFinalization() => StopCore(throwOnCaptureFailure: false);

    private void StopCore(bool throwOnCaptureFailure)
    {
        _stopRequested = true;
        _beginCaptureSignal.Set(); // in case Stop() is called before BeginCapture()
        var thread = _thread;
        if (thread != null && !ReferenceEquals(Thread.CurrentThread, thread) &&
            !thread.Join(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("WASAPI capture thread did not stop in time.");
        }
        if (throwOnCaptureFailure && Failure is Exception failure)
        {
            throw new InvalidOperationException("WASAPI capture thread failed.", failure);
        }
    }

    private void Run()
    {
        IntPtr eventHandle = IntPtr.Zero;
        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? clientObj = null;
        IAudioClient? audioClient = null;
        object? captureClientObj = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;    // freed via FreeCoTaskMem (COM-allocated by GetMixFormat)
        IntPtr customFormatPtr = IntPtr.Zero; // freed via FreeHGlobal (ours, process-loopback path only)
        bool mmcssEnabled = false;
        bool audioClientStarted = false;

        try
        {
            if (_targetProcessId is uint targetPid)
            {
                // Process-specific loopback: no IMMDeviceEnumerator/IMMDevice
                // involved at all -- the virtual "VAD\Process_Loopback"
                // device hands back an IAudioClient scoped to one process
                // (+ children) directly. This mode doesn't support
                // GetMixFormat. Request one explicit uncompressed output
                // contract and ask the shared audio engine to channel-mix
                // and resample into it, as Microsoft's ApplicationLoopback
                // sample does. Without AUTOCONVERTPCM this fixed format can
                // fail on, or be misinterpreted against, a different mix.
                clientObj = ProcessLoopback.ActivateProcessLoopbackAudioClient(targetPid, _includeProcessTree);
                audioClient = (IAudioClient)clientObj;

                const int sampleRate = 48000, channels = 2, bitsPerSample = 32;
                int blockAlignBytes = channels * bitsPerSample / 8;
                Format = new AudioFormat(sampleRate, channels, bitsPerSample, blockAlignBytes, IsFloat: true);

                var wfx = new WAVEFORMATEX
                {
                    wFormatTag = WAVEFORMATEX.WAVE_FORMAT_IEEE_FLOAT,
                    nChannels = channels,
                    nSamplesPerSec = sampleRate,
                    wBitsPerSample = bitsPerSample,
                    nBlockAlign = (ushort)blockAlignBytes,
                    nAvgBytesPerSec = (uint)(sampleRate * blockAlignBytes),
                    cbSize = 0,
                };
                customFormatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
                Marshal.StructureToPtr(wfx, customFormatPtr, false);

                const long hnsBufferDuration = 200 * 10_000; // 200ms device buffer
                audioClient.Initialize(
                    AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                    ProcessLoopbackStreamFlags,
                    hnsBufferDuration,
                    0,
                    customFormatPtr,
                    IntPtr.Zero);
            }
            else
            {
                var enumeratorGuid = ComGuids.CLSID_MMDeviceEnumerator;
                var enumeratorIid = ComGuids.IID_IMMDeviceEnumerator;
                Marshal.ThrowExceptionForHR(NativeMethods.CoCreateInstance(
                    ref enumeratorGuid,
                    IntPtr.Zero,
                    NativeMethods.CLSCTX_ALL,
                    ref enumeratorIid,
                    out enumeratorObj));
                var enumerator = (IMMDeviceEnumerator)enumeratorObj!;

                // Loopback capture: we open the default RENDER endpoint (speakers)
                // and tell WASAPI to hand us what's being played, not a mic input.
                enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);

                var clientIid = ComGuids.IID_IAudioClient;
                device!.Activate(ref clientIid, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                audioClient = (IAudioClient)clientObj;

                audioClient.GetMixFormat(out mixFormatPtr);
                Format = WaveFormatParser.Parse(mixFormatPtr);

                const long hnsBufferDuration = 200 * 10_000; // 200ms device buffer
                audioClient.Initialize(
                    AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                    hnsBufferDuration,
                    0,
                    mixFormatPtr,
                    IntPtr.Zero);
            }

            eventHandle = NativeMethods.CreateEvent(IntPtr.Zero, false, false, null);
            if (eventHandle == IntPtr.Zero) throw new InvalidOperationException("CreateEvent failed.");
            audioClient.SetEventHandle(eventHandle);

            var captureClientIid = ComGuids.IID_IAudioCaptureClient;
            audioClient.GetService(ref captureClientIid, out captureClientObj);
            captureClient = (IAudioCaptureClient)captureClientObj;

            mmcssEnabled = Mmcss.Enable();

            // Everything above this point is one-time setup; signal that the
            // format is known and wait for the caller's go-ahead (it needs
            // that window to pre-open the WAV file) before touching the
            // live stream.
            _formatReady.Set();
            _beginCaptureSignal.Wait();
            if (_stopRequested)
            {
                return;
            }

            audioClient.Start();
            audioClientStarted = true;
            _captureStarted.Set();

            int blockAlign = Format.BlockAlign;
            int maxGapFillFrames = Math.Max(1, Format.SampleRate / 4); // bound recovery work to 250 ms
            var positionTracker = new CapturePositionTracker();

            while (!_stopRequested)
            {
                uint waitResult = NativeMethods.WaitForSingleObject(eventHandle, 2000);
                if (waitResult == NativeMethods.WAIT_TIMEOUT) continue;

                // Drain every packet queued since the last wake-up.
                while (true)
                {
                    captureClient!.GetNextPacketSize(out uint framesInNextPacket);
                    if (framesInNextPacket == 0) break;

                    captureClient.GetBuffer(out IntPtr pData, out uint numFrames, out AUDCLNT_BUFFERFLAGS flags,
                        out ulong devicePosition, out ulong qpcPosition);

                    if (flags.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY))
                    {
                        Interlocked.CompareExchange(
                            ref _firstDiscontinuityFrame,
                            Interlocked.Read(ref _totalFramesCaptured),
                            -1);
                        Interlocked.Increment(ref _discontinuityCount);
                    }

                    bool timestampValid = !flags.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR);
                    ulong missingFrames = positionTracker.ObservePacket(devicePosition, numFrames, timestampValid);
                    if (missingFrames > 0)
                    {
                        Interlocked.Increment(ref _timestampGapCount);
                        if (missingFrames <= (ulong)maxGapFillFrames)
                        {
                            ulong silenceBytes = missingFrames * (ulong)blockAlign;
                            if (silenceBytes <= int.MaxValue && _ringBuffer.TryWriteSilence((int)silenceBytes))
                            {
                                long insertedFrames = checked((long)missingFrames);
                                Interlocked.Add(ref _silenceFramesInserted, insertedFrames);
                                Interlocked.Add(ref _totalFramesCaptured, insertedFrames);
                            }
                            else
                            {
                                Interlocked.Add(ref _gapFramesNotInserted, checked((long)missingFrames));
                            }
                        }
                        else
                        {
                            // A large jump is more likely a reset/invalid stream
                            // transition than a useful gap to synthesize. Do not
                            // let zero filling monopolize the real-time thread.
                            Interlocked.Add(ref _gapFramesNotInserted, checked((long)Math.Min(missingFrames, (ulong)long.MaxValue)));
                        }
                    }

                    int byteCount = (int)numFrames * blockAlign;
                    if (flags.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT) || pData == IntPtr.Zero)
                    {
                        _ringBuffer.TryWriteSilence(byteCount);
                    }
                    else
                    {
                        unsafe
                        {
                            var span = new ReadOnlySpan<byte>((void*)pData, byteCount);
                            _ringBuffer.TryWrite(span);
                        }
                    }

                    Interlocked.Add(ref _totalFramesCaptured, numFrames);
                    captureClient.ReleaseBuffer(numFrames);
                    if (_dataAvailable.CurrentCount == 0) _dataAvailable.Release();
                }
            }

            audioClient.Stop();
            audioClientStarted = false;
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
        finally
        {
            if (audioClientStarted && audioClient != null)
            {
                try
                {
                    audioClient.Stop();
                }
                catch (Exception ex)
                {
                    ReportFailure(ex);
                }
            }

            _formatReady.Set();
            _captureStarted.Set();
            if (mmcssEnabled) Mmcss.Revert();
            if (eventHandle != IntPtr.Zero) NativeMethods.CloseHandle(eventHandle);
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (customFormatPtr != IntPtr.Zero) Marshal.FreeHGlobal(customFormatPtr);

            ReleaseCom(captureClientObj);
            ReleaseCom(clientObj);
            ReleaseCom(device);
            ReleaseCom(enumeratorObj);

            // Final wake so the writer thread can notice EOF and drain the tail.
            if (_dataAvailable.CurrentCount == 0) _dataAvailable.Release();
        }
    }

    private void ReportFailure(Exception exception)
    {
        if (Interlocked.CompareExchange(ref _threadException, exception, null) != null) return;

        _formatReady.Set();
        _captureStarted.Set();
        try
        {
            Faulted?.Invoke(exception);
        }
        catch
        {
            // A status observer must never prevent the capture thread from
            // releasing its COM objects and waking the writer.
        }
    }

    private static void ReleaseCom(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    public void Dispose() => StopForFinalization();
}
