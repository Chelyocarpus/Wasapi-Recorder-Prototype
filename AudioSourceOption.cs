using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.ApplicationModel;

namespace WasapiRecorder;

/// <summary>
/// A user-facing source choice whose stable GSMTC identifier remains separate
/// from the text rendered by WinForms. Settings and capture always use
/// SourceAppId; raw executable/AUMID strings never need to be shown.
/// </summary>
internal sealed record AudioSourceOption(string? SourceAppId, string DisplayName, string? ProcessName = null)
{
    public static AudioSourceOption Auto { get; } = new(null, "All system audio (automatic metadata)");

    public static AudioSourceOption FromSourceId(string sourceAppId, TrackInfo? currentTrack = null)
    {
        if (currentTrack != null &&
            string.Equals(currentTrack.SourceAppId, sourceAppId, StringComparison.OrdinalIgnoreCase) &&
            MediaWindowProcessTarget.TryResolve(
                currentTrack.Title,
                currentTrack.Artist,
                out string? processName,
                out string? displayName))
        {
            return new(sourceAppId, displayName!, processName);
        }

        return new(sourceAppId, AudioSourceDisplayName.GetDisplayName(sourceAppId));
    }

    public override string ToString() => DisplayName;
}

/// <summary>
/// Bridges the current GSMTC track to a desktop window in the same way a
/// window/process picker does: compare the media title with visible window
/// titles, then read the owning executable's signed product description.
/// Ambiguous matches are rejected instead of guessing.
/// </summary>
internal static class MediaWindowProcessTarget
{
    public static bool TryResolve(
        string? title,
        string? artist,
        out string? processName,
        out string? displayName)
    {
        processName = null;
        displayName = null;
        if (string.IsNullOrWhiteSpace(title)) return false;

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return false;
        }

        int bestScore = 0;
        bool ambiguous = false;
        string? bestProcessName = null;
        string? bestDisplayName = null;
        try
        {
            foreach (Process process in processes)
            {
                string windowTitle;
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;
                    windowTitle = process.MainWindowTitle;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }

                int score = ScoreWindowTitle(windowTitle, title, artist);
                if (score == 0) continue;

                string candidateProcessName = process.ProcessName;
                string candidateDisplayName = TryGetProcessDisplayName(process) ??
                                              AudioSourceDisplayName.GetDisplayName(candidateProcessName + ".exe");
                if (score > bestScore)
                {
                    bestScore = score;
                    bestProcessName = candidateProcessName;
                    bestDisplayName = candidateDisplayName;
                    ambiguous = false;
                }
                else if (score == bestScore &&
                         !string.Equals(bestProcessName, candidateProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    ambiguous = true;
                }
            }
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }

        if (bestScore == 0 || ambiguous) return false;
        processName = bestProcessName;
        displayName = bestDisplayName;
        return true;
    }

    internal static int ScoreWindowTitle(string windowTitle, string title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return 0;
        string expected = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} - {title}";
        if (string.Equals(windowTitle, expected, StringComparison.OrdinalIgnoreCase)) return 3;
        if (string.Equals(windowTitle, title, StringComparison.OrdinalIgnoreCase)) return 3;
        if (windowTitle.Contains(title, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(artist) &&
            windowTitle.Contains(artist, StringComparison.OrdinalIgnoreCase)) return 2;
        return title.Length >= 4 && windowTitle.Contains(title, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static string? TryGetProcessDisplayName(Process process)
    {
        try
        {
            string? path = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path)) return null;
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            return !string.IsNullOrWhiteSpace(version.FileDescription)
                ? version.FileDescription
                : version.ProductName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }
}

internal static partial class AudioSourceDisplayName
{
    private static readonly IReadOnlyDictionary<string, string> KnownApplications =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Spotify"] = "Spotify",
            ["firefox"] = "Firefox",
            ["chrome"] = "Google Chrome",
            ["msedge"] = "Microsoft Edge",
            ["brave"] = "Brave",
            ["opera"] = "Opera",
            ["vlc"] = "VLC media player",
            ["wmplayer"] = "Windows Media Player",
            ["Music.UI"] = "Media Player",
            ["iTunes"] = "iTunes",
            ["TIDAL"] = "TIDAL",
            ["AIMP"] = "AIMP",
            ["foobar2000"] = "foobar2000",
        };

    public static string GetDisplayName(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return "Unknown application";

        string identifier = sourceAppId.Trim();
        string executableName = Path.GetFileNameWithoutExtension(identifier);
        if (identifier.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            if (KnownApplications.TryGetValue(executableName, out string? knownName)) return knownName;
            string? productName = TryGetProductName(executableName);
            if (!string.IsNullOrWhiteSpace(productName)) return Clean(productName);
            return Humanize(executableName);
        }

        // AUMIDs are identifiers, not labels. Ask the Windows Apps folder
        // first so stale GSMTC sessions can still show their registered app
        // name even when the process has already exited.
        string? registeredName = TryGetAppInfoDisplayName(identifier) ??
                                 WindowsAppCatalog.TryGetDisplayName(identifier);
        if (!string.IsNullOrWhiteSpace(registeredName)) return Clean(registeredName);

        // Some desktop apps (and browser-hosted media sessions) do not have
        // an Apps-folder entry for the exact GSMTC id. When one is running,
        // use its signed file description/product name instead of displaying
        // the AUMID.
        if (ProcessAudioTarget.TryResolveProcessId(identifier, out uint processId, out _) &&
            TryGetProductName(processId) is { Length: > 0 } processProductName)
        {
            return Clean(processProductName);
        }

        if (identifier.StartsWith("Chromium.", StringComparison.OrdinalIgnoreCase))
        {
            return "Media application";
        }

        // Packaged sources use a PackageFamilyName!ApplicationId AUMID.
        // Prefer a meaningful application id; many packages use the generic
        // value "App", in which case the package name is more informative.
        int bang = identifier.LastIndexOf('!');
        string candidate = bang >= 0 ? identifier[(bang + 1)..] : identifier;
        if (candidate.Equals("App", StringComparison.OrdinalIgnoreCase) && bang > 0)
        {
            candidate = identifier[..bang];
        }
        int publisherSuffix = candidate.IndexOf('_');
        if (publisherSuffix > 0) candidate = candidate[..publisherSuffix];
        if (KnownApplications.TryGetValue(candidate, out string? packagedName)) return packagedName;
        return Humanize(candidate);
    }

    private static string? TryGetAppInfoDisplayName(string applicationUserModelId)
    {
        try
        {
            AppInfo appInfo = AppInfo.GetFromAppUserModelId(applicationUserModelId);
            string? displayName = appInfo.DisplayInfo.DisplayName;
            return string.IsNullOrWhiteSpace(displayName) ? null : displayName;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? TryGetProductName(string executableName)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(executableName);
        }
        catch
        {
            return null;
        }

        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
                    string? description = version.FileDescription;
                    if (!string.IsNullOrWhiteSpace(description)) return description;
                    if (!string.IsNullOrWhiteSpace(version.ProductName)) return version.ProductName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Process exited, is elevated, or does not expose version data.
                }
            }
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }
        return null;
    }

    private static string? TryGetProductName(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById(checked((int)processId));
            string? path = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path)) return null;
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            return !string.IsNullOrWhiteSpace(version.FileDescription)
                ? version.FileDescription
                : version.ProductName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                   System.ComponentModel.Win32Exception or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    private static string Humanize(string value)
    {
        string words = WordBoundaryRegex().Replace(value, "$1 $2");
        words = SeparatorRegex().Replace(words, " ").Trim();
        if (words.Length == 0) return "Unknown application";
        if (words.All(character => !char.IsLetter(character) || char.IsLower(character)))
        {
            words = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(words);
        }
        return Clean(words);
    }

    private static string Clean(string value)
    {
        string clean = WhitespaceRegex().Replace(value, " ").Trim();
        return clean.Length <= 80 ? clean : clean[..77] + "...";
    }

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex WordBoundaryRegex();

    [GeneratedRegex("[^\\p{L}\\p{N}]+")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRegex();
}

/// <summary>
/// Builds a process-local, read-only map of registered Windows application
/// identifiers to their shell display names. Lookup failures are non-fatal:
/// callers retain process metadata and conservative family-name fallbacks.
/// </summary>
internal static class WindowsAppCatalog
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> DisplayNames =
        new(LoadDisplayNames, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string? TryGetDisplayName(string applicationUserModelId)
        => DisplayNames.Value.TryGetValue(applicationUserModelId, out string? name) ? name : null;

    private static IReadOnlyDictionary<string, string> LoadDisplayNames()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        object? shell = null;
        object? folder = null;
        object? items = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return names;

            shell = Activator.CreateInstance(shellType);
            if (shell == null) return names;
            folder = ((dynamic)shell).Namespace("shell:AppsFolder");
            if (folder == null) return names;
            items = ((dynamic)folder).Items();
            if (items == null) return names;

            int count = (int)((dynamic)items).Count;
            for (int index = 0; index < count; index++)
            {
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(index);
                    if (item == null) continue;
                    string? id = ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
                    string? name = ((dynamic)item).Name as string;
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                    {
                        names.TryAdd(id, name);
                    }
                }
                catch
                {
                    // A malformed/unavailable shell item must not hide the
                    // other registered applications.
                }
                finally
                {
                    ReleaseComObject(item);
                }
            }
        }
        catch
        {
            // Shell automation can be unavailable in stripped-down Windows
            // environments. Source enumeration must still remain usable.
        }
        finally
        {
            ReleaseComObject(items);
            ReleaseComObject(folder);
            ReleaseComObject(shell);
        }
        return names;
    }

    private static void ReleaseComObject(object? value)
    {
        if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
