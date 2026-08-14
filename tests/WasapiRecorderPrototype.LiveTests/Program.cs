using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WasapiRecorder;

namespace WasapiRecorderPrototype.LiveTests;

internal static class Program
{
    private const uint SoundFilename = 0x00020000;
    private const uint SoundSync = 0x00000000;
    private const uint SoundNoDefault = 0x00000002;

    private sealed class CaptureState
    {
        public volatile bool Running;
    }

    private sealed record EndpointEvidence(string FriendlyName, string IdHash);
    private sealed record CaptureEvidence(
        string Mode,
        string Format,
        double DurationSeconds,
        long DataBytes,
        double Peak,
        double Rms,
        double ToneMagnitude1Khz,
        double OffToneMagnitude700Hz,
        double ToneToOffToneRatio,
        long Overruns,
        long Discontinuities,
        long? FirstDiscontinuityFrame,
        long RuntimeDiscontinuities,
        long TimestampGaps,
        long SilenceFramesInserted,
        bool Passed);

    private static int Main()
    {
        string temporaryRoot = Path.Combine(Path.GetTempPath(), "WasapiRecorderLiveTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            string tonePath = Path.Combine(temporaryRoot, "controlled-1khz.wav");
            WriteToneWave(tonePath, sampleRate: 48_000, frequencyHz: 1_000, durationSeconds: 2, amplitude: 0.25);

            EndpointEvidence endpoint = GetDefaultRenderEndpointEvidence();
            CaptureEvidence endpointCapture = RunCapture("default-endpoint-loopback", null, tonePath, temporaryRoot);
            CaptureEvidence processCapture = RunCapture("current-process-loopback", (uint)Environment.ProcessId, tonePath, temporaryRoot);
            Directory.Delete(temporaryRoot, recursive: true);

            var report = new
            {
                Timestamp = DateTimeOffset.Now,
                OperatingSystem = Environment.OSVersion.VersionString,
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                DefaultRenderEndpoint = endpoint,
                Captures = new[] { endpointCapture, processCapture },
                RawAudioRetained = false,
                Passed = endpointCapture.Passed && processCapture.Passed,
            };
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return report.Passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, recursive: true);
            }
            catch
            {
                // Best-effort retry after a failed test. A successful report
                // is emitted only after the first deletion already succeeded.
            }
        }
    }

    private static CaptureEvidence RunCapture(string mode, uint? processId, string tonePath, string temporaryRoot)
    {
        var ring = new RingBuffer(64 * 1024 * 1024);
        using var dataAvailable = new SemaphoreSlim(0, 1);
        using var capture = new CaptureThread(ring, dataAvailable, processId, includeProcessTree: true);
        var state = new CaptureState();
        string capturePath = Path.Combine(temporaryRoot, mode + ".wav");

        capture.Start();
        AudioFormat format = capture.Format ?? throw new InvalidOperationException("WASAPI did not publish a capture format.");
        using var writer = new WavWriter(ring, dataAvailable, format, () => state.Running);
        writer.Start(capturePath);

        state.Running = true;
        capture.BeginCapture();
        Thread.Sleep(400);
        if (!PlaySound(tonePath, IntPtr.Zero, SoundFilename | SoundSync | SoundNoDefault))
        {
            throw new InvalidOperationException($"Controlled tone playback failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }
        Thread.Sleep(400);

        try
        {
            capture.Stop();
        }
        finally
        {
            state.Running = false;
        }
        writer.Stop();

        byte[] wave = File.ReadAllBytes(capturePath);
        ReadOnlySpan<byte> pcm = FindWaveData(wave);
        SignalMetrics signal = MeasureFirstChannel(pcm, format);
        double duration = (double)pcm.Length / format.BlockAlign / format.SampleRate;
        double ratio = signal.OffToneMagnitude > 0
            ? signal.ToneMagnitude / signal.OffToneMagnitude
            : double.PositiveInfinity;
        bool startupTransitionOnly = capture.DiscontinuityCount == 0 ||
            (capture.DiscontinuityCount == 1 && capture.FirstDiscontinuityFrame == 0);
        long runtimeDiscontinuities = startupTransitionOnly ? 0 : capture.DiscontinuityCount;
        bool passed = duration >= 1.5 &&
            signal.Peak >= 0.01 &&
            signal.ToneMagnitude >= 0.005 &&
            ratio >= 4.0 &&
            ring.OverrunCount == 0 &&
            runtimeDiscontinuities == 0;

        return new CaptureEvidence(
            mode,
            Describe(format),
            Math.Round(duration, 3),
            pcm.Length,
            Math.Round(signal.Peak, 6),
            Math.Round(signal.Rms, 6),
            Math.Round(signal.ToneMagnitude, 6),
            Math.Round(signal.OffToneMagnitude, 6),
            double.IsPositiveInfinity(ratio) ? ratio : Math.Round(ratio, 2),
            ring.OverrunCount,
            capture.DiscontinuityCount,
            capture.FirstDiscontinuityFrame,
            runtimeDiscontinuities,
            capture.TimestampGapCount,
            capture.SilenceFramesInserted,
            passed);
    }

    private sealed record SignalMetrics(double Peak, double Rms, double ToneMagnitude, double OffToneMagnitude);

    private static SignalMetrics MeasureFirstChannel(ReadOnlySpan<byte> pcm, AudioFormat format)
    {
        int frameCount = pcm.Length / format.BlockAlign;
        double sumSquares = 0;
        double peak = 0;
        double toneReal = 0, toneImaginary = 0;
        double offReal = 0, offImaginary = 0;
        double toneStep = 2 * Math.PI * 1_000 / format.SampleRate;
        double offStep = 2 * Math.PI * 700 / format.SampleRate;

        for (int frame = 0; frame < frameCount; frame++)
        {
            double sample = ReadSample(pcm.Slice(frame * format.BlockAlign), format);
            if (!double.IsFinite(sample)) throw new InvalidDataException("Captured PCM contains a non-finite sample.");
            peak = Math.Max(peak, Math.Abs(sample));
            sumSquares += sample * sample;
            toneReal += sample * Math.Cos(toneStep * frame);
            toneImaginary -= sample * Math.Sin(toneStep * frame);
            offReal += sample * Math.Cos(offStep * frame);
            offImaginary -= sample * Math.Sin(offStep * frame);
        }

        double scale = frameCount == 0 ? 0 : 2.0 / frameCount;
        return new SignalMetrics(
            peak,
            frameCount == 0 ? 0 : Math.Sqrt(sumSquares / frameCount),
            scale * Math.Sqrt(toneReal * toneReal + toneImaginary * toneImaginary),
            scale * Math.Sqrt(offReal * offReal + offImaginary * offImaginary));
    }

    private static double ReadSample(ReadOnlySpan<byte> frame, AudioFormat format)
    {
        if (format.IsFloat)
        {
            return format.BitsPerSample switch
            {
                32 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(frame[..4])),
                64 => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(frame[..8])),
                _ => throw new NotSupportedException($"Cannot analyze {format.BitsPerSample}-bit float PCM."),
            };
        }

        return format.BitsPerSample switch
        {
            8 => (frame[0] - 128) / 128.0,
            16 => BinaryPrimitives.ReadInt16LittleEndian(frame[..2]) / 32768.0,
            24 => ReadPcm24(frame[..3]) / 8_388_608.0,
            32 => BinaryPrimitives.ReadInt32LittleEndian(frame[..4]) / 2_147_483_648.0,
            _ => throw new NotSupportedException($"Cannot analyze {format.BitsPerSample}-bit integer PCM."),
        };
    }

    private static int ReadPcm24(ReadOnlySpan<byte> sample)
    {
        int value = sample[0] | sample[1] << 8 | sample[2] << 16;
        return (value & 0x00800000) != 0 ? value | unchecked((int)0xFF000000) : value;
    }

    private static ReadOnlySpan<byte> FindWaveData(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 12 || !wave[..4].SequenceEqual("RIFF"u8) || !wave[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Capture output is not RIFF/WAVE.");

        int cursor = 12;
        while (cursor <= wave.Length - 8)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wave.Slice(cursor + 4, 4));
            int dataStart = cursor + 8;
            if (size > wave.Length - dataStart) throw new InvalidDataException("WAV chunk exceeds the capture file.");
            if (wave.Slice(cursor, 4).SequenceEqual("data"u8)) return wave.Slice(dataStart, checked((int)size));
            cursor = checked(dataStart + (int)size + ((int)size & 1));
        }
        throw new InvalidDataException("Capture WAV has no data chunk.");
    }

    private static string Describe(AudioFormat format)
        => $"{format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample}-bit " +
           $"{(format.IsFloat ? "float" : "PCM")}, valid={format.EffectiveValidBitsPerSample}, " +
           $"mask=0x{format.ChannelMask:X}, extensible={format.UseExtensibleWaveFormat}";

    private static void WriteToneWave(string path, int sampleRate, int frequencyHz, int durationSeconds, double amplitude)
    {
        int frames = sampleRate * durationSeconds;
        const int channels = 2;
        const int blockAlign = channels * 2;
        byte[] wave = new byte[44 + frames * blockAlign];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4, 4), (uint)(wave.Length - 8));
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(28, 4), (uint)(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(32, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40, 4), (uint)(frames * blockAlign));
        for (int frame = 0; frame < frames; frame++)
        {
            short sample = (short)Math.Round(Math.Sin(2 * Math.PI * frequencyHz * frame / sampleRate) * amplitude * short.MaxValue);
            int offset = 44 + frame * blockAlign;
            BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(offset, 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(offset + 2, 2), sample);
        }
        File.WriteAllBytes(path, wave);
    }

    private static EndpointEvidence GetDefaultRenderEndpointEvidence()
    {
        object? enumeratorObject = null;
        IMMDevice? device = null;
        IPropertyStore? properties = null;
        try
        {
            Guid classId = ComGuids.CLSID_MMDeviceEnumerator;
            Guid interfaceId = ComGuids.IID_IMMDeviceEnumerator;
            Marshal.ThrowExceptionForHR(NativeMethods.CoCreateInstance(
                ref classId, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref interfaceId, out enumeratorObject));
            var enumerator = (IMMDeviceEnumerator)enumeratorObject;
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);
            device.GetId(out string endpointId);
            device.OpenPropertyStore(NativeMethods.STGM_READ, out properties);
            var friendlyNameKey = new PROPERTYKEY
            {
                formatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
                propertyId = 14,
            };
            properties.GetValue(ref friendlyNameKey, out PROPVARIANT value);
            try
            {
                const ushort VariantTypeStringPointer = 31;
                string friendlyName = value.variantType == VariantTypeStringPointer
                    ? Marshal.PtrToStringUni(value.pointerValue) ?? "Unknown default render endpoint"
                    : "Unknown default render endpoint";
                return new EndpointEvidence(friendlyName, Hash(endpointId));
            }
            finally
            {
                Marshal.ThrowExceptionForHR(NativeMethods.PropVariantClear(ref value));
            }
        }
        finally
        {
            if (properties != null && Marshal.IsComObject(properties)) Marshal.ReleaseComObject(properties);
            if (device != null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
            if (enumeratorObject != null && Marshal.IsComObject(enumeratorObject)) Marshal.ReleaseComObject(enumeratorObject);
        }
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);
}
