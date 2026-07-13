using System.Runtime.InteropServices;

namespace WasapiRecorder;

// Minimal raw Core Audio (WASAPI) COM interop surface -- just enough to open
// the default render device in loopback mode and pull PCM packets. No NAudio
// / CSCore dependency on purpose: this prototype should be inspectable end
// to end with no hidden library behavior in the hot path.

internal enum EDataFlow
{
    eRender = 0,
    eCapture = 1,
    eAll = 2,
}

internal enum ERole
{
    eConsole = 0,
    eMultimedia = 1,
    eCommunications = 2,
}

internal enum AUDCLNT_SHAREMODE
{
    AUDCLNT_SHAREMODE_SHARED = 0,
    AUDCLNT_SHAREMODE_EXCLUSIVE = 1,
}

[Flags]
internal enum AUDCLNT_STREAMFLAGS : uint
{
    NONE = 0,
    AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000,
    AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000,
}

[Flags]
internal enum AUDCLNT_BUFFERFLAGS : uint
{
    NONE = 0,
    AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1,
    AUDCLNT_BUFFERFLAGS_SILENT = 0x2,
    AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4,
}

[StructLayout(LayoutKind.Sequential)]
internal struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;

    public const ushort WAVE_FORMAT_PCM = 1;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;
}

internal static class ComGuids
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    public static readonly Guid IID_IAudioClock = new("CD63314F-3FBA-4a1b-812C-EF96358728E7");
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

    int GetDefaultAudioEndpoint(
        EDataFlow dataFlow,
        ERole role,
        [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppEndpoint);

    int GetDevice(string pwstrId, [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppDevice);

    int RegisterEndpointNotificationCallback(IntPtr pClient);

    int UnregisterEndpointNotificationCallback(IntPtr pClient);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    int Activate(
        [In] ref Guid iid,
        uint dwClsCtx,
        IntPtr pActivationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

    int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

    int GetState(out uint pdwState);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    int Initialize(
        AUDCLNT_SHAREMODE shareMode,
        AUDCLNT_STREAMFLAGS streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        IntPtr pFormat,
        IntPtr audioSessionGuid);

    int GetBufferSize(out uint pNumBufferFrames);

    int GetStreamLatency(out long phnsLatency);

    int GetCurrentPadding(out uint pNumPaddingFrames);

    int IsFormatSupported(
        AUDCLNT_SHAREMODE shareMode,
        IntPtr pFormat,
        out IntPtr ppClosestMatch);

    int GetMixFormat(out IntPtr ppDeviceFormat);

    int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

    int Start();

    int Stop();

    int Reset();

    int SetEventHandle(IntPtr eventHandle);

    int GetService([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    int GetBuffer(
        out IntPtr ppData,
        out uint pNumFramesToRead,
        out AUDCLNT_BUFFERFLAGS pdwFlags,
        out ulong pu64DevicePosition,
        out ulong pu64QPCPosition);

    int ReleaseBuffer(uint numFramesRead);

    int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[ComImport]
[Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClock
{
    int GetFrequency(out ulong pu64Frequency);

    int GetPosition(out ulong pu64Position, out ulong pu64QPCPosition);

    int GetCharacteristics(out uint pdwCharacteristics);
}

internal static class NativeMethods
{
    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(
        [In] ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        [In] ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    public const uint CLSCTX_ALL = 1 | 2 | 4 | 16;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 258;
}
