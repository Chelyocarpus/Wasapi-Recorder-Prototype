using System.Diagnostics;

namespace WasapiRecorder;

/// <summary>
/// Post-record only. Never called while the capture thread is running --
/// libmp3lame's encode cost is unpredictable enough (occasional multi-ms to
/// multi-tens-of-ms spikes under load) that doing it live risks stealing
/// CPU from the WASAPI callback and dropping frames. By the time this runs,
/// the WAV is a finished, static file on disk.
/// </summary>
public static class Mp3Encoder
{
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
        process.Start();

        // Standard output/error must be drained concurrently, not after
        // WaitForExit -- ffmpeg writes progress to stderr and an unread
        // pipe buffer filling up will deadlock the child process. This is
        // fine here because it's a background post-record task, not the
        // live capture path.
        var stdErrTask = process.StandardError.ReadToEndAsync();
        var stdOutTask = process.StandardOutput.ReadToEndAsync();

        await process.WaitForExitAsync();
        await Task.WhenAll(stdErrTask, stdOutTask);

        return process.ExitCode == 0;
    }

    private static void AddMetadata(ProcessStartInfo psi, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        psi.ArgumentList.Add("-metadata");
        psi.ArgumentList.Add($"{key}={value}");
    }
}
