using System.Diagnostics;
using System.Text;

namespace WasapiRecorder;

/// <summary>
/// Resolves a GSMTC SourceAppUserModelId (e.g. "Spotify.exe") to a running
/// process id for process-specific loopback capture.
///
/// Classic Win32 identifiers are matched by executable name. Packaged/UWP
/// AUMIDs are matched by enumerating processes with limited query rights and
/// asking Windows for each process's application user model ID. An
/// unresolvable explicit source must be rejected by the caller; it must never
/// fall back to system-mix capture.
/// </summary>
internal static class ProcessAudioTarget
{
    public static bool TryResolveProcessId(string? sourceAppUserModelId, out uint processId, out string? processName)
    {
        processId = 0;
        processName = null;

        if (string.IsNullOrWhiteSpace(sourceAppUserModelId)) return false;
        if (!sourceAppUserModelId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return TryResolveApplicationUserModelId(sourceAppUserModelId, out processId, out processName);
        }

        string name = Path.GetFileNameWithoutExtension(sourceAppUserModelId);
        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName(name);
        }
        catch
        {
            return false;
        }
        if (candidates.Length == 0) return false;

        // Apps like Spotify (Chromium-based) run several processes under the
        // same executable name -- a main process plus helper/renderer
        // children. We want the root, not a child, so that "include process
        // tree" below correctly pulls in all of them. There's no cheap,
        // reliable parent-process lookup via System.Diagnostics.Process, so
        // the earliest-started instance is used as a practical stand-in:
        // the main process almost always exists before it spawns helpers.
        Process? root = null;
        DateTime earliestStart = DateTime.MaxValue;
        foreach (var candidate in candidates)
        {
            try
            {
                if (candidate.StartTime < earliestStart)
                {
                    earliestStart = candidate.StartTime;
                    root = candidate;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already exited, or access denied (e.g. elevated process) -- skip.
            }
        }
        root ??= candidates[0];

        processId = (uint)root.Id;
        processName = root.ProcessName;
        foreach (Process candidate in candidates) candidate.Dispose();
        return true;
    }

    private static bool TryResolveApplicationUserModelId(
        string sourceAppUserModelId,
        out uint processId,
        out string? processName)
    {
        processId = 0;
        processName = null;
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return false;
        }

        uint selectedId = 0;
        string? selectedName = null;
        DateTime earliestStart = DateTime.MaxValue;
        try
        {
            foreach (Process process in processes)
            {
                if (!TryGetApplicationUserModelId((uint)process.Id, out string? candidateId) ||
                    !string.Equals(candidateId, sourceAppUserModelId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime startTime;
                try
                {
                    startTime = process.StartTime;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    startTime = DateTime.MaxValue;
                }

                if (selectedId == 0 || startTime < earliestStart)
                {
                    selectedId = (uint)process.Id;
                    selectedName = process.ProcessName;
                    earliestStart = startTime;
                }
            }
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }

        if (selectedId == 0)
        {
            return TryResolveWindowApplicationUserModelId(
                sourceAppUserModelId,
                out processId,
                out processName);
        }
        processId = selectedId;
        processName = selectedName;
        return true;
    }

    private static bool TryResolveWindowApplicationUserModelId(
        string sourceAppUserModelId,
        out uint processId,
        out string? processName)
    {
        uint selectedId = 0;
        string? selectedName = null;
        DateTime earliestStart = DateTime.MaxValue;
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            processId = 0;
            processName = null;
            return false;
        }

        try
        {
            foreach (Process process in processes)
            {
                IntPtr windowHandle;
                try
                {
                    windowHandle = process.MainWindowHandle;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }
                if (windowHandle == IntPtr.Zero ||
                    !TryGetWindowApplicationUserModelId(windowHandle, out string? candidateId) ||
                    !string.Equals(candidateId, sourceAppUserModelId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime startTime;
                try
                {
                    startTime = process.StartTime;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    startTime = DateTime.MaxValue;
                }

                if (selectedId == 0 || startTime < earliestStart)
                {
                    selectedId = (uint)process.Id;
                    selectedName = process.ProcessName;
                    earliestStart = startTime;
                }
            }
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }

        if (selectedId == 0)
        {
            processId = 0;
            processName = null;
            return false;
        }

        // Chromium-style desktop apps can put the identity on a window while
        // running several same-named sibling processes. Target the earliest
        // process as the likely root so INCLUDE_TARGET_PROCESS_TREE captures
        // the renderer/audio children as well.
        if (!string.IsNullOrWhiteSpace(selectedName) &&
            TryResolveProcessId(selectedName + ".exe", out uint rootId, out string? rootName))
        {
            processId = rootId;
            processName = rootName;
            return true;
        }

        processId = selectedId;
        processName = selectedName;
        return true;
    }

    private static bool TryGetWindowApplicationUserModelId(
        IntPtr windowHandle,
        out string? applicationUserModelId)
    {
        applicationUserModelId = null;
        Guid interfaceId = typeof(IPropertyStore).GUID;
        int result = NativeMethods.SHGetPropertyStoreForWindow(windowHandle, ref interfaceId, out IPropertyStore store);
        if (result < 0 || store == null) return false;

        PROPVARIANT value = default;
        try
        {
            PROPERTYKEY key = NativeMethods.PKEY_AppUserModel_ID;
            store.GetValue(ref key, out value);
            if (value.variantType != NativeMethods.VT_LPWSTR || value.pointerValue == IntPtr.Zero) return false;

            string? id = System.Runtime.InteropServices.Marshal.PtrToStringUni(value.pointerValue);
            if (string.IsNullOrWhiteSpace(id)) return false;
            applicationUserModelId = id;
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false;
        }
        finally
        {
            NativeMethods.PropVariantClear(ref value);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(store);
        }
    }

    internal static bool TryGetApplicationUserModelId(uint processId, out string? applicationUserModelId)
    {
        applicationUserModelId = null;
        IntPtr processHandle = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            inheritHandle: false,
            processId);
        if (processHandle == IntPtr.Zero) return false;

        try
        {
            uint length = 0;
            int result = NativeMethods.GetApplicationUserModelId(processHandle, ref length, null);
            if (result != NativeMethods.ERROR_INSUFFICIENT_BUFFER || length is 0 or > 1024) return false;

            var buffer = new StringBuilder(checked((int)length));
            result = NativeMethods.GetApplicationUserModelId(processHandle, ref length, buffer);
            if (result != NativeMethods.ERROR_SUCCESS) return false;

            string value = buffer.ToString();
            if (string.IsNullOrWhiteSpace(value)) return false;
            applicationUserModelId = value;
            return true;
        }
        finally
        {
            NativeMethods.CloseHandle(processHandle);
        }
    }
}
