namespace WasapiRecorder;

/// <summary>
/// Repairs WAV files left behind by an unclean shutdown (process killed,
/// crash, power loss) between the placeholder header being written and the
/// real header being patched in. Such a file plays as "0 seconds" in most
/// software even though the PCM data is intact on disk, because the header
/// still declares a zero data size.
///
/// This is intentionally repair-only, never delete-only: recorded audio is
/// exactly the thing this whole app exists to not lose, so an automated
/// pass never removes a file with real content in it. The only files this
/// app ever deletes automatically are ones it creates and discards within
/// the same run, before the user could have listened to them --
/// see <see cref="Recorder.QueueOrDiscardSegment"/> (degenerate/near-empty
/// segments) and the "delete WAV after successful MP3 encode" option
/// (deletes only after ffmpeg has already produced a good replacement).
/// </summary>
public static class Cleanup
{
    private const int HeaderSize = 44;

    /// <summary>
    /// Scans rootDirectory recursively for .wav files whose RIFF header
    /// doesn't match their actual size and rewrites the header in place.
    /// Files currently open by an active recorder are skipped automatically
    /// (the exclusive-access probe below fails harmlessly and moves on).
    /// </summary>
    public static (int repaired, int scanned) RepairOrphanedWavHeaders(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory)) return (0, 0);

        int scanned = 0, repaired = 0;
        foreach (string wavPath in Directory.EnumerateFiles(rootDirectory, "*.wav", SearchOption.AllDirectories))
        {
            scanned++;
            try
            {
                if (TryRepairHeader(wavPath)) repaired++;
            }
            catch (IOException)
            {
                // In use (e.g. an active recording) or otherwise locked -- skip.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return (repaired, scanned);
    }

    private static bool TryRepairHeader(string wavPath)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (fs.Length < HeaderSize) return false; // not even a full header; leave it alone

        Span<byte> header = stackalloc byte[HeaderSize];
        if (fs.Read(header) != HeaderSize) return false;

        bool looksLikeWav =
            header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
            header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E';
        if (!looksLikeWav) return false;

        long actualDataBytes = fs.Length - HeaderSize;
        if (actualDataBytes <= 0) return false;

        uint declaredDataBytes = BitConverter.ToUInt32(header[40..44]);
        if (declaredDataBytes == (uint)actualDataBytes) return false; // header already correct

        uint riffSize = (uint)(36 + actualDataBytes);
        BitConverter.TryWriteBytes(header[4..8], riffSize);
        BitConverter.TryWriteBytes(header[40..44], (uint)actualDataBytes);

        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header);
        return true;
    }
}
