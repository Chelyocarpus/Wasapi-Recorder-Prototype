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
    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000,
    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000,
}

[Flags]
internal enum AUDCLNT_BUFFERFLAGS : uint
{
    NONE = 0,
    AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1,
    AUDCLNT_BUFFERFLAGS_SILENT = 0x2,
    AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4,
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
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

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;
    public Guid SubFormat;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid formatId;
    public uint propertyId;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PROPVARIANT
{
    [FieldOffset(0)] public ushort variantType;
    [FieldOffset(8)] public IntPtr pointerValue;
}

internal static class ComGuids
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

    void GetDefaultAudioEndpoint(
        EDataFlow dataFlow,
        ERole role,
        [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppEndpoint);

    void GetDevice(string pwstrId, [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppDevice);

    void RegisterEndpointNotificationCallback(IntPtr pClient);

    void UnregisterEndpointNotificationCallback(IntPtr pClient);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    void Activate(
        [In] ref Guid iid,
        uint dwClsCtx,
        IntPtr pActivationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

    void OpenPropertyStore(uint stgmAccess, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore ppProperties);

    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

    void GetState(out uint pdwState);
}

[ComImport]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    void GetCount(out uint propertyCount);
    void GetAt(uint propertyIndex, out PROPERTYKEY key);
    void GetValue([In] ref PROPERTYKEY key, out PROPVARIANT value);
    void SetValue([In] ref PROPERTYKEY key, [In] ref PROPVARIANT value);
    void Commit();
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    void Initialize(
        AUDCLNT_SHAREMODE shareMode,
        AUDCLNT_STREAMFLAGS streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        IntPtr pFormat,
        IntPtr audioSessionGuid);

    void GetBufferSize(out uint pNumBufferFrames);

    void GetStreamLatency(out long phnsLatency);

    void GetCurrentPadding(out uint pNumPaddingFrames);

    void IsFormatSupported(
        AUDCLNT_SHAREMODE shareMode,
        IntPtr pFormat,
        out IntPtr ppClosestMatch);

    void GetMixFormat(out IntPtr ppDeviceFormat);

    void GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

    void Start();

    void Stop();

    void Reset();

    void SetEventHandle(IntPtr eventHandle);

    void GetService([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    void GetBuffer(
        out IntPtr ppData,
        out uint pNumFramesToRead,
        out AUDCLNT_BUFFERFLAGS pdwFlags,
        out ulong pu64DevicePosition,
        out ulong pu64QPCPosition);

    void ReleaseBuffer(uint numFramesRead);

    void GetNextPacketSize(out uint pNumFramesInNextPacket);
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
    public const uint STGM_READ = 0;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const int ERROR_SUCCESS = 0;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public const ushort VT_LPWSTR = 31;

    public static readonly PROPERTYKEY PKEY_AppUserModel_ID = new()
    {
        formatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        propertyId = 5,
    };

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PROPVARIANT propVariant);

    [DllImport("shell32.dll", PreserveSig = true)]
    public static extern int SHGetPropertyStoreForWindow(
        IntPtr windowHandle,
        [In] ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetApplicationUserModelId(
        IntPtr processHandle,
        ref uint applicationUserModelIdLength,
        [Out] System.Text.StringBuilder? applicationUserModelId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 258;
}
