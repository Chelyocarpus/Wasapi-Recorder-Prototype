namespace WasapiRecorder;

/// <summary>
/// User-facing preferences (output folder, quality, ...), persisted as a
/// plain INI file next to the exe rather than %AppData% -- this keeps the
/// app portable: copy the folder, the settings travel with it.
/// </summary>
public sealed class AppSettings
{
    public const string DefaultOutputDirectory = @"D:\Music\WasapiRecordings";

    public string OutputDirectory { get; set; } = DefaultOutputDirectory;
    public int BitrateKbps { get; set; } = 320;
    public bool DeleteWavAfterEncode { get; set; }

    /// <summary>Null/empty means "Auto (currently playing)".</summary>
    public string? PreferredSource { get; set; }

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.ini");

    public static AppSettings Load()
    {
        var settings = new AppSettings();
        if (!File.Exists(FilePath)) return settings;

        try
        {
            foreach (string rawLine in File.ReadAllLines(FilePath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] is ';' or '#' or '[') continue;

                int eq = line.IndexOf('=');
                if (eq < 0) continue;

                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();

                switch (key)
                {
                    case nameof(OutputDirectory):
                        if (value.Length > 0) settings.OutputDirectory = value;
                        break;
                    case nameof(BitrateKbps):
                        if (int.TryParse(value, out int kbps)) settings.BitrateKbps = kbps;
                        break;
                    case nameof(DeleteWavAfterEncode):
                        if (bool.TryParse(value, out bool delete)) settings.DeleteWavAfterEncode = delete;
                        break;
                    case nameof(PreferredSource):
                        settings.PreferredSource = value.Length > 0 ? value : null;
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Corrupt or unreadable settings file -- fall back to defaults rather than crash.
        }

        return settings;
    }

    /// <summary>
    /// Returns whether the write actually succeeded. A settings-save
    /// failure (e.g. running from a read-only folder) shouldn't crash or
    /// block the app, but it also shouldn't fail silently with no way for
    /// the caller to notice the choice never made it to disk.
    /// </summary>
    public bool Save(out string? error)
    {
        string[] lines =
        {
            "[Recorder]",
            $"{nameof(OutputDirectory)}={OutputDirectory}",
            $"{nameof(BitrateKbps)}={BitrateKbps}",
            $"{nameof(DeleteWavAfterEncode)}={DeleteWavAfterEncode}",
            $"{nameof(PreferredSource)}={PreferredSource}",
        };

        try
        {
            File.WriteAllLines(FilePath, lines);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }
}
