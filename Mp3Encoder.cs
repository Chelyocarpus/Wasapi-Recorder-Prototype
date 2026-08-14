using System.Diagnostics;

namespace WasapiRecorder;

/// <summary>
/// Encodes only finalized, static WAV segments. Track-end encoding can run
/// while the next track is being captured, but Recorder feeds this through
/// one bounded sequential worker and this process is lowered to below-normal
/// priority so it cannot create concurrent encoder contention.
/// </summary>
public static class Mp3Encoder
{
    internal static ProcessPriorityClass EncoderProcessPriority => ProcessPriorityClass.BelowNormal;

    public static async Task<string> VerifyAvailableAsync(string ffmpegPath = "ffmpeg")
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-version");

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            try
            {
                process.PriorityClass = EncoderProcessPriority;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process can exit before priority is applied. Encoding
                // correctness does not depend on this best-effort safeguard.
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Could not start ffmpeg ('{ffmpegPath}'). Install a working FFmpeg build and ensure it is on PATH.",
                ex);
        }

        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stdErrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        string standardOutput = await stdOutTask.ConfigureAwait(false);
        string standardError = await stdErrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffmpeg availability check exited with code {process.ExitCode}. {SummarizeError(standardError)}");
        }

        string? version = standardOutput.Split(
                new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return version ?? "ffmpeg (version not reported)";
    }

    public static async Task<bool> EncodeAsync(string wavPath, string mp3Path, MetadataSnapshot meta, int bitrateKbps, string ffmpegPath = "ffmpeg")
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        bool hasCover = !string.IsNullOrEmpty(meta.ThumbnailPath) && File.Exists(meta.ThumbnailPath);

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(wavPath);

        if (hasCover)
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(meta.ThumbnailPath!);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:v");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("mjpeg");
            psi.ArgumentList.Add("-id3v2_version");
            psi.ArgumentList.Add("3");
        }

        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("libmp3lame");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add($"{bitrateKbps}k");

        AddMetadata(psi, "title", meta.Title);
        AddMetadata(psi, "artist", meta.Artist);
        AddMetadata(psi, "album", meta.AlbumTitle);
        AddMetadata(psi, "album_artist", meta.AlbumArtist);
        if (meta.TrackNumber is int trackNumber) AddMetadata(psi, "track", trackNumber.ToString());
        if (meta.Genres.Count > 0) AddMetadata(psi, "genre", string.Join("; ", meta.Genres));
        AddMetadata(psi, "sourceAppId", meta.SourceAppId);

        if (hasCover)
        {
            psi.ArgumentList.Add("-metadata:s:v");
            psi.ArgumentList.Add("title=Album cover");
            psi.ArgumentList.Add("-metadata:s:v");
            psi.ArgumentList.Add("comment=Cover (front)");
        }

        psi.ArgumentList.Add(mp3Path);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            try
            {
                process.PriorityClass = EncoderProcessPriority;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Best effort only. A very short encode can exit before its
                // priority is changed; output validation still applies.
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Could not start ffmpeg ('{ffmpegPath}'). Install a working FFmpeg build and ensure it is on PATH.",
                ex);
        }

        // Standard output/error must be drained concurrently, not after
        // WaitForExit -- ffmpeg writes progress to stderr and an unread
        // pipe buffer filling up will deadlock the child process. This is
        // fine here because it runs on the bounded background encoder worker,
        // never the live capture path.
        var stdErrTask = process.StandardError.ReadToEndAsync();
        var stdOutTask = process.StandardOutput.ReadToEndAsync();

        await process.WaitForExitAsync().ConfigureAwait(false);
        await Task.WhenAll(stdErrTask, stdOutTask);

        string standardError = await stdErrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            TryDeletePartialOutput(mp3Path);
            throw new InvalidOperationException(
                $"ffmpeg exited with code {process.ExitCode} while encoding '{Path.GetFileName(wavPath)}'. " +
                SummarizeError(standardError));
        }

        var output = new FileInfo(mp3Path);
        if (!output.Exists || output.Length == 0)
        {
            TryDeletePartialOutput(mp3Path);
            throw new InvalidOperationException(
                $"ffmpeg reported success but did not create a non-empty MP3 for '{Path.GetFileName(wavPath)}'.");
        }

        return true;
    }

    private static string SummarizeError(string standardError)
    {
        string[] lines = standardError.Split(
            new[] { '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return "ffmpeg produced no error details.";
        return string.Join(" | ", lines.TakeLast(8));
    }

    private static void TryDeletePartialOutput(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AddMetadata(ProcessStartInfo psi, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        psi.ArgumentList.Add("-metadata");
        psi.ArgumentList.Add($"{key}={value}");
    }
}
