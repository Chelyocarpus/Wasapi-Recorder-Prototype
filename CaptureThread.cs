using System.Runtime.InteropServices;

namespace WasapiRecorder;

/// <summary>Immutable description of the PCM format the capture thread negotiated.</summary>
public sealed record AudioFormat(int SampleRate, int Channels, int BitsPerSample, int BlockAlign, bool IsFloat);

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

    private long _totalFramesCaptured;
    private long _silenceFramesInserted;
    private long _discontinuityCount;

    public AudioFormat? Format { get; private set; }
    public long TotalFramesCaptured => Interlocked.Read(ref _totalFramesCaptured);
    public long SilenceFramesInserted => Interlocked.Read(ref _silenceFramesInserted);
    public long DiscontinuityCount => Interlocked.Read(ref _discontinuityCount);

    private readonly ManualResetEventSlim _formatReady = new(false);
    private readonly ManualResetEventSlim _beginCaptureSignal = new(false);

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
        if (_threadException != null)
        {
            throw new InvalidOperationException("WASAPI capture thread failed to start.", _threadException);
        }
    }

    /// <summary>Releases the capture thread to call IAudioClient::Start() and begin the hot loop.</summary>
    public void BeginCapture() => _beginCaptureSignal.Set();

    public void Stop()
    {
        _stopRequested = true;
        _beginCaptureSignal.Set(); // in case Stop() is called before BeginCapture()
        _thread?.Join(TimeSpan.FromSeconds(5));
        if (_threadException != null)
        {
            throw new InvalidOperationException("WASAPI capture thread failed.", _threadException);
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
        object? clockObj = null;
        IAudioClock? audioClock = null;
        IntPtr mixFormatPtr = IntPtr.Zero;    // freed via FreeCoTaskMem (COM-allocated by GetMixFormat)
        IntPtr customFormatPtr = IntPtr.Zero; // freed via FreeHGlobal (ours, process-loopback path only)
        bool mmcssEnabled = false;
        ulong clockFreq = 0;

        try
        {
            if (_targetProcessId is uint targetPid)
            {
                // Process-specific loopback: no IMMDeviceEnumerator/IMMDevice
                // involved at all -- the virtual "VAD\Process_Loopback"
                // device hands back an IAudioClient scoped to one process
                // (+ children) directly. This mode doesn't support
                // GetMixFormat, so the format is fixed here instead of
                // negotiated.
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
                    AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                    hnsBufferDuration,
                    0,
                    customFormatPtr,
                    IntPtr.Zero);
            }
            else
            {
                var enumeratorGuid = ComGuids.CLSID_MMDeviceEnumerator;
                var enumeratorIid = ComGuids.IID_IMMDeviceEnumerator;
                NativeMethods.CoCreateInstance(ref enumeratorGuid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref enumeratorIid, out enumeratorObj);
                var enumerator = (IMMDeviceEnumerator)enumeratorObj!;

                // Loopback capture: we open the default RENDER endpoint (speakers)
                // and tell WASAPI to hand us what's being played, not a mic input.
                enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);

                var clientIid = ComGuids.IID_IAudioClient;
                device!.Activate(ref clientIid, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                audioClient = (IAudioClient)clientObj;

                audioClient.GetMixFormat(out mixFormatPtr);
                var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(mixFormatPtr);
                bool isFloat = wfx.wFormatTag == WAVEFORMATEX.WAVE_FORMAT_IEEE_FLOAT
                    || (wfx.wFormatTag == WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE && wfx.wBitsPerSample == 32);

                Format = new AudioFormat(
                    SampleRate: (int)wfx.nSamplesPerSec,
                    Channels: wfx.nChannels,
                    BitsPerSample: wfx.wBitsPerSample,
                    BlockAlign: wfx.nBlockAlign,
                    IsFloat: isFloat);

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

            // IAudioClock is used only to keep file duration honest via
            // silence-padding (see the capture loop below); it's a "nice to
            // have", not load-bearing, and process-loopback-activated
            // clients are not guaranteed to support it -- degrade quietly
            // to "no gap-filling" rather than fail the whole recording.
            try
            {
                var clockIid = ComGuids.IID_IAudioClock;
                audioClient.GetService(ref clockIid, out clockObj);
                audioClock = (IAudioClock)clockObj;
                audioClock.GetFrequency(out clockFreq);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                // Some activations (process-loopback in particular) don't
                // support IAudioClock; GetService's failure can surface as
                // either a COM HRESULT or a marshaling InvalidCastException
                // depending on exactly how the interface query fails.
                audioClock = null;
                clockObj = null;
            }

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

            int blockAlign = Format.BlockAlign;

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
                        Interlocked.Increment(ref _discontinuityCount);
                    }

                    // Keep the file's wall-clock duration honest: compare frames
                    // we've actually captured against what the device clock says
                    // should have elapsed, and pad the gap with silence. Skipped
                    // entirely if this activation didn't support IAudioClock.
                    if (audioClock != null)
                    {
                        audioClock.GetPosition(out ulong clockPos, out _);
                        long expectedFrames = (long)((double)clockPos / clockFreq * Format.SampleRate);
                        long captured = Interlocked.Read(ref _totalFramesCaptured);
                        if (expectedFrames > captured)
                        {
                            long gapFrames = expectedFrames - captured;
                            WriteSilence(gapFrames, blockAlign);
                            Interlocked.Add(ref _silenceFramesInserted, gapFrames);
                            Interlocked.Add(ref _totalFramesCaptured, gapFrames);
                        }
                    }

                    int byteCount = (int)numFrames * blockAlign;
                    if (flags.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT) || pData == IntPtr.Zero)
                    {
                        WriteSilence(numFrames, blockAlign);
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
        }
        catch (Exception ex)
        {
            _threadException = ex;
            _formatReady.Set();
        }
        finally
        {
            if (mmcssEnabled) Mmcss.Revert();
            if (eventHandle != IntPtr.Zero) NativeMethods.CloseHandle(eventHandle);
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (customFormatPtr != IntPtr.Zero) Marshal.FreeHGlobal(customFormatPtr);

            ReleaseCom(clockObj);
            ReleaseCom(captureClientObj);
            ReleaseCom(clientObj);
            ReleaseCom(device);
            ReleaseCom(enumeratorObj);

            // Final wake so the writer thread can notice EOF and drain the tail.
            if (_dataAvailable.CurrentCount == 0) _dataAvailable.Release();
        }
    }

    private static readonly byte[] SilenceScratch = new byte[64 * 1024];

    private void WriteSilence(long frames, int blockAlign)
    {
        long bytesRemaining = frames * blockAlign;
        while (bytesRemaining > 0)
        {
            int chunk = (int)Math.Min(bytesRemaining, SilenceScratch.Length);
            _ringBuffer.TryWrite(SilenceScratch.AsSpan(0, chunk));
            bytesRemaining -= chunk;
        }
    }

    private static void ReleaseCom(object? o)
    {
        if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
    }

    public void Dispose() => Stop();
}
