using System.Runtime.InteropServices;

namespace WasapiRecorder;

/// <summary>
/// Puts the calling thread into the MMCSS "Pro Audio" (falls back to
/// "Audio") scheduling class so the capture thread gets predictable,
/// boosted, glitch-resistant scheduling -- same mechanism WASAPI's own
/// engine threads use.
/// </summary>
internal static class Mmcss
{
    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);

    private const int AVRT_PRIORITY_CRITICAL = 2;

    [ThreadStatic]
    private static IntPtr _handle;

    /// <summary>Call once, from the capture thread itself, right after it starts.</summary>
    public static bool Enable()
    {
        uint taskIndex = 0;
        IntPtr handle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
        if (handle == IntPtr.Zero)
        {
            taskIndex = 0;
            handle = AvSetMmThreadCharacteristicsW("Audio", ref taskIndex);
        }
        if (handle == IntPtr.Zero) return false;

        AvSetMmThreadPriority(handle, AVRT_PRIORITY_CRITICAL);
        _handle = handle;
        return true;
    }

    /// <summary>Call once, from the same thread, right before it exits.</summary>
    public static void Revert()
    {
        if (_handle != IntPtr.Zero)
        {
            AvRevertMmThreadCharacteristics(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
