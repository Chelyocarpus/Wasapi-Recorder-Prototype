using System.Diagnostics;

namespace WasapiRecorder;

/// <summary>
/// Resolves a GSMTC SourceAppUserModelId (e.g. "Spotify.exe") to a running
/// process id for process-specific loopback capture.
///
/// Scoped deliberately to classic Win32 apps (anything reporting a plain
/// "*.exe" source id) -- covers exactly the cases named as motivating this
/// feature (Spotify desktop, Firefox, Chrome, VLC, ...). Packaged/UWP apps
/// report an AUMID instead of an exe name, which doesn't map to a running
/// process without a separate enumerate-every-process-and-call-
/// GetApplicationUserModelId sweep; unresolvable sources fall back to full
/// system-mix loopback with a logged warning rather than silently guessing.
/// </summary>
internal static class ProcessAudioTarget
{
    public static bool TryResolveProcessId(string? sourceAppUserModelId, out uint processId, out string? processName)
    {
        processId = 0;
        processName = null;

        if (string.IsNullOrWhiteSpace(sourceAppUserModelId)) return false;
        if (!sourceAppUserModelId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;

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
        return true;
    }
}
