using System.Runtime.InteropServices;

namespace WasapiRecorder;

// Process-specific WASAPI loopback capture (Windows build 20348+).
//
// Plain WASAPI loopback (NativeAudio.cs / the default path in CaptureThread)
// captures the whole default render device's mix -- every app's audio,
// combined. There is no way to filter that after the fact. Isolating one
// app requires a completely different activation path: instead of
// IMMDevice::Activate on the default render endpoint, you activate a
// special virtual device ("VAD\Process_Loopback") with an
// AUDIOCLIENT_ACTIVATION_PARAMS blob naming a target process id, via the
// async ActivateAudioInterfaceAsync API + a callback interface we have to
// implement ourselves. Everything downstream (Initialize/GetBuffer/etc.) is
// the same IAudioClient/IAudioCaptureClient as the default path.

[Flags]
internal enum PROCESS_LOOPBACK_MODE
{
    PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0,
    PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1,
}

internal enum AUDIOCLIENT_ACTIVATION_TYPE
{
    AUDIOCLIENT_ACTIVATION_TYPE_DEFAULT = 0,
    AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1,
}

[StructLayout(LayoutKind.Sequential)]
internal struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
{
    public uint TargetProcessId;
    public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
}

// The real Win32 struct has ActivationType followed by a union whose only
// member (today) is AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS; a plain sequential
// struct reproduces the same layout since every field is naturally 4-byte
// aligned already.
[StructLayout(LayoutKind.Sequential)]
internal struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
    public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
}

// Minimal PROPVARIANT laid out just far enough to carry a VT_BLOB, which is
// all ActivateAudioInterfaceAsync needs from us. vt at offset 0 (+6 bytes of
// reserved header), then the BLOB union member (cbSize + pointer) starting
// at offset 8, matching the real PROPVARIANT's x64 layout.
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PROPVARIANT_BLOB
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(8)] public uint blobSize;
    [FieldOffset(16)] public IntPtr blobData;

    public const ushort VT_BLOB = 65;
}

[ComImport]
[Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport]
[Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

/// <summary>
/// Bridges the callback-based ActivateAudioInterfaceAsync into a simple
/// blocking wait -- the capture thread's setup is otherwise entirely
/// synchronous, so a Task/async bridge here would be the odd one out.
/// </summary>
internal sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler
{
    private readonly ManualResetEventSlim _completed = new(false);
    public IActivateAudioInterfaceAsyncOperation? Operation { get; private set; }

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
    {
        Operation = activateOperation;
        _completed.Set();
    }

    public void Wait(TimeSpan timeout)
    {
        if (!_completed.Wait(timeout))
        {
            throw new TimeoutException("Process-loopback audio activation did not complete in time.");
        }
    }
}

internal static class ProcessLoopback
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";

    [DllImport("Mmdevapi.dll", PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In] ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    /// <summary>
    /// Activates an IAudioClient scoped to one process (and, if
    /// includeProcessTree, its children) instead of the whole default
    /// render device. Returns the raw COM object; caller casts to
    /// IAudioClient. Blocks until the (fast, local) async activation
    /// completes.
    /// </summary>
    public static object ActivateProcessLoopbackAudioClient(uint processId, bool includeProcessTree)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            throw new PlatformNotSupportedException(
                "Single-app process loopback capture requires Windows build 20348 or later. " +
                "No system-mix fallback was used.");
        }

        var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = processId,
                ProcessLoopbackMode = includeProcessTree
                    ? PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                    : PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
            },
        };

        int paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT_BLOB>());
        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);
            Marshal.StructureToPtr(
                new PROPVARIANT_BLOB { vt = PROPVARIANT_BLOB.VT_BLOB, blobSize = (uint)paramsSize, blobData = paramsPtr },
                propVariantPtr,
                false);

            var handler = new ActivationCompletionHandler();
            var iid = ComGuids.IID_IAudioClient;

            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback, ref iid, propVariantPtr, handler, out _);
            Marshal.ThrowExceptionForHR(hr);

            handler.Wait(TimeSpan.FromSeconds(5));
            var completedOp = handler.Operation
                ?? throw new InvalidOperationException("Process-loopback activation completed without a result.");

            completedOp.GetActivateResult(out int activateResult, out object audioClientObj);
            Marshal.ThrowExceptionForHR(activateResult);
            return audioClientObj;
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
            Marshal.FreeHGlobal(propVariantPtr);
        }
    }
}
