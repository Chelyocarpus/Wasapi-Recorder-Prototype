using System.Buffers.Binary;
using System.Text;

namespace WasapiRecorder;

/// <summary>
/// Repairs WAV files left behind by an unclean shutdown. Repair is deliberately
/// limited to session directories marked by this application, and every target
/// is parsed as RIFF/WAVE before any bytes are changed.
/// </summary>
public static class Cleanup
{
    internal const string SessionMarkerFileName = ".wasapi-recorder-session";
    private const string SessionMarkerContents = "WasapiRecorderSession/1\n";
    private const int RiffHeaderSize = 12;
    private const int ChunkHeaderSize = 8;
    private const int MinimumWaveFormatSize = 16;
    private const int ExtensibleWaveFormatSize = 40;

    /// <summary>
    /// Marks a newly-created working directory as owned by this recorder.
    /// Cleanup will never modify WAV files outside a directory containing this
    /// exact marker and version.
    /// </summary>
    internal static void CreateSessionMarker(string sessionDirectory)
    {
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(
            Path.Combine(sessionDirectory, SessionMarkerFileName),
            SessionMarkerContents,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// Scans only immediate, app-marked session directories under
    /// <paramref name="rootDirectory"/>. Files currently open by an active
    /// recorder and malformed or unsupported WAV layouts are left untouched.
    /// </summary>
    public static (int repaired, int scanned) RepairOrphanedWavHeaders(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory)) return (0, 0);

        int scanned = 0, repaired = 0;
        foreach (string sessionDirectory in Directory.EnumerateDirectories(rootDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!HasValidSessionMarker(sessionDirectory)) continue;

            string[] wavPaths;
            try
            {
                wavPaths = Directory.GetFiles(sessionDirectory, "*.wav", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string wavPath in wavPaths)
            {
                try
                {
                    if (IsReparsePoint(wavPath)) continue;
                    scanned++;
                    if (TryRepairHeader(wavPath)) repaired++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use (for example, an active recording), inaccessible,
                    // or concurrently removed: leave it untouched.
                }
            }
        }
        return (repaired, scanned);
    }

    private static bool HasValidSessionMarker(string sessionDirectory)
    {
        try
        {
            if (IsReparsePoint(sessionDirectory)) return false;
            string markerPath = Path.Combine(sessionDirectory, SessionMarkerFileName);
            return File.Exists(markerPath)
                   && !IsReparsePoint(markerPath)
                   && File.ReadAllText(markerPath) == SessionMarkerContents;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryRepairHeader(string wavPath)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (fs.Length < RiffHeaderSize || fs.Length - 8 > uint.MaxValue) return false;

        Span<byte> riffHeader = stackalloc byte[RiffHeaderSize];
        if (!ReadExactly(fs, riffHeader)) return false;
        if (!HasFourCc(riffHeader, 0, "RIFF") || !HasFourCc(riffHeader, 8, "WAVE")) return false;

        long cursor = RiffHeaderSize;
        ushort blockAlign = 0;
        long dataSizeOffset = -1;
        long dataStart = -1;

        Span<byte> chunkHeader = stackalloc byte[ChunkHeaderSize];
        Span<byte> waveFormat = stackalloc byte[ExtensibleWaveFormatSize];
        while (cursor <= fs.Length - ChunkHeaderSize)
        {
            fs.Position = cursor;
            if (!ReadExactly(fs, chunkHeader)) return false;

            uint declaredChunkBytes = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            long chunkDataStart = cursor + ChunkHeaderSize;

            if (HasFourCc(chunkHeader, 0, "fmt "))
            {
                if (declaredChunkBytes < MinimumWaveFormatSize ||
                    chunkDataStart + MinimumWaveFormatSize > fs.Length)
                {
                    return false;
                }

                fs.Position = chunkDataStart;
                if (!ReadExactly(fs, waveFormat[..MinimumWaveFormatSize]))
                {
                    return false;
                }
                ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(waveFormat[0..2]);
                int inspectedBytes = MinimumWaveFormatSize;
                if (formatTag == WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE)
                {
                    if (declaredChunkBytes < ExtensibleWaveFormatSize ||
                        chunkDataStart + ExtensibleWaveFormatSize > fs.Length ||
                        !ReadExactly(fs, waveFormat[MinimumWaveFormatSize..ExtensibleWaveFormatSize]))
                    {
                        return false;
                    }
                    inspectedBytes = ExtensibleWaveFormatSize;
                }
                if (!TryValidateWaveFormat(waveFormat[..inspectedBytes], out blockAlign)) return false;
            }
            else if (HasFourCc(chunkHeader, 0, "data"))
            {
                if (blockAlign == 0) return false; // app-owned WAVs always place fmt before data
                dataSizeOffset = cursor + 4;
                dataStart = chunkDataStart;
                break;
            }

            long paddedChunkBytes = (long)declaredChunkBytes + (declaredChunkBytes & 1u);
            if (paddedChunkBytes > fs.Length - chunkDataStart) return false;
            cursor = chunkDataStart + paddedChunkBytes;
        }

        if (dataSizeOffset < 0 || dataStart < 0) return false;

        // Version 1 recorder sessions always write data as the final chunk.
        // The marker establishes that ownership/format contract; the RIFF walk
        // above establishes the actual location instead of assuming byte 40.
        long actualDataBytes = fs.Length - dataStart;
        if (actualDataBytes <= 0 || actualDataBytes > uint.MaxValue || actualDataBytes % blockAlign != 0)
        {
            return false;
        }

        uint actualRiffSize = checked((uint)(fs.Length - 8));
        uint actualDataSize = checked((uint)actualDataBytes);
        uint declaredRiffSize = BinaryPrimitives.ReadUInt32LittleEndian(riffHeader[4..8]);

        fs.Position = dataSizeOffset;
        Span<byte> sizeBytes = stackalloc byte[4];
        if (!ReadExactly(fs, sizeBytes)) return false;
        uint declaredDataSize = BinaryPrimitives.ReadUInt32LittleEndian(sizeBytes);

        if (declaredRiffSize == actualRiffSize && declaredDataSize == actualDataSize) return false;

        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, actualRiffSize);
        fs.Position = 4;
        fs.Write(sizeBytes);

        BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, actualDataSize);
        fs.Position = dataSizeOffset;
        fs.Write(sizeBytes);
        fs.Flush(flushToDisk: true);
        return true;
    }

    private static bool TryValidateWaveFormat(ReadOnlySpan<byte> format, out ushort blockAlign)
    {
        ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(format[0..2]);
        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..4]);
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..8]);
        uint averageBytesPerSecond = BinaryPrimitives.ReadUInt32LittleEndian(format[8..12]);
        blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(format[12..14]);
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(format[14..16]);

        bool supportedTag = formatTag is WAVEFORMATEX.WAVE_FORMAT_PCM or WAVEFORMATEX.WAVE_FORMAT_IEEE_FLOAT;
        if (formatTag == WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE)
        {
            if (format.Length < ExtensibleWaveFormatSize ||
                BinaryPrimitives.ReadUInt16LittleEndian(format[16..18]) < 22)
            {
                blockAlign = 0;
                return false;
            }
            ushort validBits = BinaryPrimitives.ReadUInt16LittleEndian(format[18..20]);
            Guid subtype = new(format[24..40]);
            supportedTag = subtype == ComGuids.KSDATAFORMAT_SUBTYPE_PCM ||
                subtype == ComGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            if (validBits == 0 || validBits > bitsPerSample)
            {
                blockAlign = 0;
                return false;
            }
        }
        if (!supportedTag || channels == 0 || sampleRate == 0 || blockAlign == 0 ||
            bitsPerSample == 0 || bitsPerSample % 8 != 0)
        {
            blockAlign = 0;
            return false;
        }

        uint expectedBlockAlign = (uint)channels * (bitsPerSample / 8u);
        if (blockAlign != expectedBlockAlign || (ulong)sampleRate * blockAlign != averageBytesPerSecond)
        {
            blockAlign = 0;
            return false;
        }

        return true;
    }

    private static bool ReadExactly(Stream stream, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read == 0) return false;
            totalRead += read;
        }
        return true;
    }

    private static bool HasFourCc(ReadOnlySpan<byte> bytes, int offset, string value)
        => bytes.Length >= offset + 4
           && bytes[offset] == value[0]
           && bytes[offset + 1] == value[1]
           && bytes[offset + 2] == value[2]
           && bytes[offset + 3] == value[3];

    private static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
