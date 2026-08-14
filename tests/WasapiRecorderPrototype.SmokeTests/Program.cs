using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using WasapiRecorder;

namespace WasapiRecorderPrototype.SmokeTests;

internal static class Program
{
    private static int Main()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("Cleanup ignores unmarked WAV trees", CleanupIgnoresUnmarkedWavTrees),
            ("Cleanup finds and repairs a noncanonical data chunk", CleanupRepairsParsedDataChunk),
            ("Cleanup is idempotent after repair", CleanupRepairIsIdempotent),
            ("Packet positions report only real forward gaps", PacketPositionsReportOnlyForwardGaps),
            ("Invalid packet timestamps reset continuity", InvalidPacketTimestampsResetContinuity),
            ("Constant process-loopback positions do not invent gaps", ConstantPositionsDoNotInventGaps),
            ("Core Audio COM methods translate HRESULT failures", CoreAudioComMethodsTranslateHResults),
            ("Window property variant uses the native x64 layout", WindowPropertyVariantUsesNativeLayout),
            ("Recorder stop is idempotent before capture starts", RecorderStopIsIdempotentBeforeStart),
            ("Explicit app capture fails closed when PID resolution fails", ExplicitAppCaptureFailsClosed),
            ("Audio source labels hide raw GSMTC identifiers", AudioSourceLabelsHideRawIdentifiers),
            ("Media window titles identify the owning application", MediaWindowTitlesIdentifyOwningApplication),
            ("Track-end encoder worker starts promptly and serializes work", TrackEndEncoderWorkerStartsAndSerializesWork),
            ("MP3 encoder surfaces launch failures", Mp3EncoderSurfacesLaunchFailures),
            ("Process loopback requests explicit engine conversion", ProcessLoopbackRequestsExplicitEngineConversion),
            ("Common 44.1 kHz PCM format is accepted", CommonPcmFormatIsAccepted),
            ("Extensible PCM subtype is not mistaken for float", ExtensiblePcmSubtypeIsNotMistakenForFloat),
            ("Unsupported extensible subtype is rejected", UnsupportedExtensibleSubtypeIsRejected),
            ("WAV writer switches at the marked frame boundary", WavWriterSwitchesAtMarkedFrameBoundary),
            ("WAV writer preserves extensible format metadata", WavWriterPreservesExtensibleFormatMetadata),
            ("WAV writer rejects classic RIFF overflow", WavWriterRejectsClassicRiffOverflow),
        };

        try
        {
            foreach (var test in tests)
            {
                test.Run();
                Console.WriteLine($"PASS: {test.Name}");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }
    }

    private static void CleanupIgnoresUnmarkedWavTrees()
    {
        WithTemporaryRoot(root =>
        {
            string unrelated = Directory.CreateDirectory(Path.Combine(root, "My Music")).FullName;
            string wavPath = Path.Combine(unrelated, "existing.wav");
            File.WriteAllBytes(wavPath, BuildWave(includeJunkChunk: true, placeholderSizes: false));
            byte[] before = File.ReadAllBytes(wavPath);

            var result = Cleanup.RepairOrphanedWavHeaders(root);

            Assert(result == (0, 0), $"Expected no eligible files, got {result}.");
            Assert(before.SequenceEqual(File.ReadAllBytes(wavPath)), "Unmarked WAV was modified.");
        });
    }

    private static void CleanupRepairsParsedDataChunk()
    {
        WithTemporaryRoot(root =>
        {
            string session = Directory.CreateDirectory(Path.Combine(root, "session")).FullName;
            Cleanup.CreateSessionMarker(session);
            string wavPath = Path.Combine(session, "capture.wav");
            File.WriteAllBytes(wavPath, BuildWave(includeJunkChunk: true, placeholderSizes: true));

            var result = Cleanup.RepairOrphanedWavHeaders(root);
            byte[] repaired = File.ReadAllBytes(wavPath);
            int dataSizeOffset = FindChunkSizeOffset(repaired, "data");

            Assert(result == (1, 1), $"Expected one repaired file, got {result}.");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(repaired.AsSpan(4, 4)) == repaired.Length - 8,
                "RIFF size was not repaired.");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(repaired.AsSpan(dataSizeOffset, 4)) == 16,
                "Parsed data-chunk size was not repaired.");
            Assert(dataSizeOffset != 40, "Fixture did not exercise a noncanonical data offset.");
        });
    }

    private static void CleanupRepairIsIdempotent()
    {
        WithTemporaryRoot(root =>
        {
            string session = Directory.CreateDirectory(Path.Combine(root, "session")).FullName;
            Cleanup.CreateSessionMarker(session);
            string wavPath = Path.Combine(session, "capture.wav");
            File.WriteAllBytes(wavPath, BuildWave(includeJunkChunk: false, placeholderSizes: true));

            Assert(Cleanup.RepairOrphanedWavHeaders(root) == (1, 1), "First repair did not run.");
            byte[] once = File.ReadAllBytes(wavPath);
            Assert(Cleanup.RepairOrphanedWavHeaders(root) == (0, 1), "Second repair was not a no-op.");
            Assert(once.SequenceEqual(File.ReadAllBytes(wavPath)), "Idempotent repair changed bytes.");
        });
    }

    private static void PacketPositionsReportOnlyForwardGaps()
    {
        var tracker = new CapturePositionTracker();
        Assert(tracker.ObservePacket(0, 480, timestampValid: true) == 0, "First packet invented a gap.");
        Assert(tracker.ObservePacket(480, 480, timestampValid: true) == 0, "Contiguous packet invented a gap.");
        Assert(tracker.ObservePacket(1_200, 480, timestampValid: true) == 240, "Real packet gap was not measured.");
        Assert(tracker.ObservePacket(1_100, 100, timestampValid: true) == 0, "Backward timestamp invented a gap.");
    }

    private static void InvalidPacketTimestampsResetContinuity()
    {
        var tracker = new CapturePositionTracker();
        tracker.ObservePacket(0, 480, timestampValid: true);
        Assert(tracker.ObservePacket(50_000, 480, timestampValid: false) == 0, "Invalid timestamp produced a gap.");
        Assert(tracker.ObservePacket(50_000, 480, timestampValid: true) == 0, "First valid timestamp after reset produced a gap.");
    }

    private static void ConstantPositionsDoNotInventGaps()
    {
        var tracker = new CapturePositionTracker();
        for (int i = 0; i < 20; i++)
        {
            Assert(tracker.ObservePacket(0, 480, timestampValid: true) == 0,
                "Constant process-loopback position invented a gap.");
        }
    }

    private static void CoreAudioComMethodsTranslateHResults()
    {
        Type[] interfaces =
        {
            typeof(IMMDeviceEnumerator),
            typeof(IMMDevice),
            typeof(IPropertyStore),
            typeof(IAudioClient),
            typeof(IAudioCaptureClient),
            typeof(IActivateAudioInterfaceAsyncOperation),
            typeof(IActivateAudioInterfaceCompletionHandler),
        };

        foreach (Type interfaceType in interfaces)
        {
            foreach (MethodInfo method in interfaceType.GetMethods())
            {
                Assert(method.ReturnType == typeof(void),
                    $"{interfaceType.Name}.{method.Name} exposes an HRESULT as a managed return value.");
                Assert(!method.GetMethodImplementationFlags().HasFlag(MethodImplAttributes.PreserveSig),
                    $"{interfaceType.Name}.{method.Name} suppresses automatic HRESULT translation.");
            }
        }
    }

    private static void WindowPropertyVariantUsesNativeLayout()
    {
        Assert(Marshal.SizeOf<PROPVARIANT>() == 24,
            $"PROPVARIANT interop size is {Marshal.SizeOf<PROPVARIANT>()}, expected 24 for the x64-only app.");
        Assert(NativeMethods.PKEY_AppUserModel_ID.formatId ==
               new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3") &&
               NativeMethods.PKEY_AppUserModel_ID.propertyId == 5,
            "PKEY_AppUserModel_ID does not match the Windows property-system contract.");
    }

    private static void RecorderStopIsIdempotentBeforeStart()
    {
        WithTemporaryRoot(root =>
        {
            var tracker = new GsmtcTracker();
            var recorder = new Recorder(tracker, root);
            try
            {
                Task firstStop = recorder.StopAsync();
                Task secondStop = recorder.StopAsync();

                Assert(ReferenceEquals(firstStop, secondStop), "Repeated StopAsync calls did not share one cleanup task.");
                firstStop.GetAwaiter().GetResult();
            }
            finally
            {
                recorder.DisposeAsync().AsTask().GetAwaiter().GetResult();
                tracker.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    private static void ExplicitAppCaptureFailsClosed()
    {
        WithTemporaryRoot(root =>
        {
            var tracker = new GsmtcTracker();
            try
            {
                bool rejected = false;
                try
                {
                    _ = new Recorder(
                        tracker,
                        root,
                        sourceAppId: "Contoso.UnresolvableRecorderTest_123!App");
                }
                catch (InvalidOperationException ex)
                {
                    rejected = ex.Message.Contains("No recording was started", StringComparison.Ordinal);
                }

                Assert(rejected, "Unresolvable explicit source was not rejected with a fail-closed error.");
                Assert(!Directory.EnumerateDirectories(root).Any(),
                    "Fail-closed source resolution created a recording session directory.");
            }
            finally
            {
                tracker.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    private static void AudioSourceLabelsHideRawIdentifiers()
    {
        AudioSourceOption spotify = AudioSourceOption.FromSourceId("Spotify.exe");
        Assert(spotify.SourceAppId == "Spotify.exe", "Readable option did not preserve the stable source identifier.");
        Assert(spotify.ToString() == "Spotify", $"Unexpected Spotify label: {spotify}.");
        Assert(!spotify.ToString().Contains(".exe", StringComparison.OrdinalIgnoreCase),
            "Executable suffix leaked into the user-facing label.");

        string packaged = AudioSourceDisplayName.GetDisplayName(
            "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic");
        Assert(packaged == "Microsoft Zune Music", $"Packaged source was not humanized: {packaged}.");
        Assert(!packaged.Contains('!') && !packaged.Contains('_'), "AUMID punctuation leaked into the user-facing label.");
        Assert(AudioSourceOption.Auto.ToString() == "All system audio (automatic metadata)",
            "Automatic source does not explain that it records the system mix.");

        string opaque = AudioSourceDisplayName.GetDisplayName("Chromium.SQMKDU6YP47IOPXUYE7XS6SN3I");
        Assert(opaque == "Media application", $"Opaque Chromium identity leaked into its label: {opaque}.");
    }

    private static void MediaWindowTitlesIdentifyOwningApplication()
    {
        Assert(MediaWindowProcessTarget.ScoreWindowTitle("Rabbit Junk - Reveal", "Reveal", "Rabbit Junk") == 3,
            "An exact artist/title window did not receive the strongest match score.");
        Assert(MediaWindowProcessTarget.ScoreWindowTitle("Unrelated window", "Reveal", "Rabbit Junk") == 0,
            "An unrelated window was accepted as the media process.");
    }

    private static void TrackEndEncoderWorkerStartsAndSerializesWork()
    {
        var queue = new PostCaptureEncodeQueue();
        int invoked = 0;
        int active = 0;
        int maximumActive = 0;
        using var firstStarted = new ManualResetEventSlim();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Func<Task<bool>> work = async () =>
        {
            int invocation = Interlocked.Increment(ref invoked);
            int nowActive = Interlocked.Increment(ref active);
            maximumActive = Math.Max(maximumActive, nowActive);
            if (invocation == 1)
            {
                firstStarted.Set();
                await releaseFirst.Task.ConfigureAwait(false);
            }
            Interlocked.Decrement(ref active);
            return true;
        };

        queue.Enqueue("first.wav", work);
        queue.Enqueue("second.wav", work);
        Assert(firstStarted.Wait(TimeSpan.FromSeconds(2)),
            "A finalized track did not start encoding promptly while capture could continue.");
        Assert(invoked == 1, "The second encoder job started concurrently with the first.");
        releaseFirst.SetResult();

        IReadOnlyList<PostCaptureEncodeQueue.Outcome> outcomes = queue.CompleteAndDrainAsync()
            .GetAwaiter().GetResult();
        Assert(invoked == 2, $"Expected two track-end invocations, got {invoked}.");
        Assert(maximumActive == 1, $"Encoder queue ran {maximumActive} jobs concurrently.");
        Assert(Mp3Encoder.EncoderProcessPriority == System.Diagnostics.ProcessPriorityClass.BelowNormal,
            "Track-end FFmpeg processes are not configured for below-normal priority.");
        Assert(outcomes.All(outcome => outcome.Success && outcome.Exception == null),
            "A deferred encoder job did not complete successfully.");
    }

    private static void Mp3EncoderSurfacesLaunchFailures()
    {
        string impossibleEncoder = Path.Combine(
            Path.GetTempPath(),
            "wasapi-recorder-missing-ffmpeg-" + Guid.NewGuid().ToString("N") + ".exe");
        var metadata = new MetadataSnapshot();

        InvalidOperationException error = AssertThrows<InvalidOperationException>(() =>
            Mp3Encoder.EncodeAsync("missing-input.wav", "missing-output.mp3", metadata, 160, impossibleEncoder)
                .GetAwaiter()
                .GetResult());
        Assert(error.Message.Contains("Could not start ffmpeg", StringComparison.Ordinal),
            $"Encoder launch failure was not actionable: {error.Message}");
    }

    private static void ProcessLoopbackRequestsExplicitEngineConversion()
    {
        AUDCLNT_STREAMFLAGS flags = CaptureThread.ProcessLoopbackStreamFlags;
        Assert(flags.HasFlag(AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM),
            "Process loopback omitted AUTOCONVERTPCM.");
        Assert(flags.HasFlag(AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY),
            "Process loopback omitted the requested high-quality sample-rate converter.");
    }

    private static void ExtensiblePcmSubtypeIsNotMistakenForFloat()
    {
        Assert(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>() == 40,
            $"WAVEFORMATEXTENSIBLE interop size is {Marshal.SizeOf<WAVEFORMATEXTENSIBLE>()}, expected 40.");
        AudioFormat pcm = ParseExtensibleFormat(ComGuids.KSDATAFORMAT_SUBTYPE_PCM, validBits: 24, channelMask: 0x33);
        Assert(!pcm.IsFloat, "32-bit extensible PCM was misclassified as float.");
        Assert(pcm.BitsPerSample == 32 && pcm.EffectiveValidBitsPerSample == 24,
            "Container and valid-bit widths were not retained.");
        Assert(pcm.ChannelMask == 0x33 && pcm.UseExtensibleWaveFormat,
            "Extensible channel metadata was discarded.");

        AudioFormat floatingPoint = ParseExtensibleFormat(
            ComGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT, validBits: 32, channelMask: 0x3);
        Assert(floatingPoint.IsFloat, "Extensible IEEE float subtype was not recognized.");
    }

    private static void CommonPcmFormatIsAccepted()
    {
        var native = new WAVEFORMATEX
        {
            wFormatTag = WAVEFORMATEX.WAVE_FORMAT_PCM,
            nChannels = 1,
            nSamplesPerSec = 44_100,
            nAvgBytesPerSec = 88_200,
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0,
        };
        IntPtr pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
        try
        {
            Marshal.StructureToPtr(native, pointer, false);
            AudioFormat format = WaveFormatParser.Parse(pointer);
            Assert(format == new AudioFormat(44_100, 1, 16, 2, IsFloat: false, ValidBitsPerSample: 16),
                "44.1 kHz mono PCM format was not retained exactly.");
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static void UnsupportedExtensibleSubtypeIsRejected()
    {
        bool rejected = false;
        try
        {
            _ = ParseExtensibleFormat(new Guid("00000055-0000-0010-8000-00AA00389B71"), 32, 0x3);
        }
        catch (NotSupportedException)
        {
            rejected = true;
        }
        Assert(rejected, "An unsupported extensible subtype was accepted as PCM.");
    }

    private static AudioFormat ParseExtensibleFormat(Guid subtype, ushort validBits, uint channelMask)
    {
        var native = new WAVEFORMATEXTENSIBLE
        {
            Format = new WAVEFORMATEX
            {
                wFormatTag = WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE,
                nChannels = 2,
                nSamplesPerSec = 48_000,
                nAvgBytesPerSec = 384_000,
                nBlockAlign = 8,
                wBitsPerSample = 32,
                cbSize = 22,
            },
            wValidBitsPerSample = validBits,
            dwChannelMask = channelMask,
            SubFormat = subtype,
        };

        IntPtr pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>());
        try
        {
            Marshal.StructureToPtr(native, pointer, false);
            return WaveFormatParser.Parse(pointer);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static void WavWriterSwitchesAtMarkedFrameBoundary()
    {
        WithTemporaryRoot(root =>
        {
            var ring = new RingBuffer(4 * 1024);
            using var dataAvailable = new SemaphoreSlim(0, 1);
            var format = new AudioFormat(48_000, 1, 32, 4, IsFloat: true);
            bool captureRunning = true;
            using var writer = new WavWriter(ring, dataAvailable, format, () => captureRunning);

            string firstPath = Path.Combine(root, "first.wav");
            string secondPath = Path.Combine(root, "second.wav");
            byte[] firstFrames = Enumerable.Repeat((byte)0x11, 10 * format.BlockAlign).ToArray();
            byte[] secondFrames = Enumerable.Repeat((byte)0x22, 12 * format.BlockAlign).ToArray();

            writer.Start(firstPath);
            Assert(ring.TryWrite(firstFrames), "Could not queue the first test frames.");

            WavWriter.SplitMarker marker = writer.MarkSplitBoundary();
            Assert(marker.BoundaryFrame == 10, $"Expected split frame 10, got {marker.BoundaryFrame}.");
            writer.CompleteSplit(marker, secondPath);

            Assert(ring.TryWrite(secondFrames), "Could not queue the second test frames.");
            captureRunning = false;
            writer.Stop();

            WavWriter.CompletedSegment firstSegment = marker.Completion.GetAwaiter().GetResult();
            Assert(firstSegment.BytesWritten == firstFrames.Length,
                $"First segment contains {firstSegment.BytesWritten} bytes instead of {firstFrames.Length}.");
            Assert(ReadWaveData(firstPath).SequenceEqual(firstFrames),
                "Frames after the marker leaked into the first WAV.");
            Assert(ReadWaveData(secondPath).SequenceEqual(secondFrames),
                "Frames before the marker leaked into the second WAV.");
        });
    }

    private static void WavWriterPreservesExtensibleFormatMetadata()
    {
        WithTemporaryRoot(root =>
        {
            var ring = new RingBuffer(4 * 1024);
            using var dataAvailable = new SemaphoreSlim(0, 1);
            var format = new AudioFormat(
                48_000, 6, 32, 24, IsFloat: true,
                ValidBitsPerSample: 32, ChannelMask: 0x3F, UseExtensibleWaveFormat: true);
            bool captureRunning = true;
            using var writer = new WavWriter(ring, dataAvailable, format, () => captureRunning);
            string path = Path.Combine(root, "extensible.wav");
            byte[] frames = Enumerable.Repeat((byte)0x44, format.BlockAlign * 4).ToArray();

            writer.Start(path);
            Assert(ring.TryWrite(frames), "Could not queue extensible-format test frames.");
            captureRunning = false;
            writer.Stop();

            byte[] wave = File.ReadAllBytes(path);
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(16, 4)) == 40, "Extensible fmt chunk is not 40 bytes.");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(20, 2)) == WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE,
                "WAVE_FORMAT_EXTENSIBLE tag was not written.");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(38, 2)) == 32, "Valid-bit width was not written.");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(40, 4)) == 0x3F, "Channel mask was not written.");
            Assert(new Guid(wave.AsSpan(44, 16)) == ComGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT,
                "Extensible float subtype was not written.");
            Assert(ReadWaveData(path).SequenceEqual(frames), "Extensible WAV data was written at the wrong offset.");
        });
    }

    private static void WavWriterRejectsClassicRiffOverflow()
    {
        var classic = new AudioFormat(48_000, 2, 32, 8, IsFloat: true);
        var extensible = classic with { ChannelMask = 0x3, UseExtensibleWaveFormat = true };
        long classicRemainder = uint.MaxValue - (WavWriter.GetMaximumDataBytes(classic) + WavWriter.GetHeaderSize(classic) - 8);
        long extensibleRemainder = uint.MaxValue - (WavWriter.GetMaximumDataBytes(extensible) + WavWriter.GetHeaderSize(extensible) - 8);
        Assert(classicRemainder >= 0 && classicRemainder < classic.BlockAlign,
            "Classic-header RIFF limit is not aligned to a complete audio frame.");
        Assert(extensibleRemainder >= 0 && extensibleRemainder < extensible.BlockAlign,
            "Extensible-header RIFF limit is not aligned to a complete audio frame.");

        WavWriter.ValidateDataLength(extensible, WavWriter.GetMaximumDataBytes(extensible));
        bool rejected = false;
        try
        {
            WavWriter.ValidateDataLength(extensible, WavWriter.GetMaximumDataBytes(extensible) + 1);
        }
        catch (IOException)
        {
            rejected = true;
        }
        Assert(rejected, "A WAV data length that would wrap RIFF sizes was accepted.");
    }

    private static byte[] ReadWaveData(string path)
    {
        byte[] wave = File.ReadAllBytes(path);
        Assert(wave.Length >= 44, $"{Path.GetFileName(path)} has no complete WAV header.");
        int dataSizeOffset = FindChunkSizeOffset(wave, "data");
        int dataOffset = dataSizeOffset + 4;
        int dataLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(wave.AsSpan(dataSizeOffset, 4)));
        Assert(dataOffset + dataLength <= wave.Length, "WAV data chunk exceeds the file.");
        return wave.AsSpan(dataOffset, dataLength).ToArray();
    }

    private static byte[] BuildWave(bool includeJunkChunk, bool placeholderSizes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(0u);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        writer.Write(48_000u);
        writer.Write(192_000u);
        writer.Write((ushort)4);
        writer.Write((ushort)16);

        if (includeJunkChunk)
        {
            writer.Write(Encoding.ASCII.GetBytes("JUNK"));
            writer.Write(4u);
            writer.Write(0x12345678u);
        }

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(placeholderSizes ? 0u : 16u);
        writer.Write(new byte[16]);
        writer.Flush();

        byte[] wave = stream.ToArray();
        if (!placeholderSizes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4, 4), (uint)(wave.Length - 8));
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4, 4), 36u);
        }
        return wave;
    }

    private static int FindChunkSizeOffset(ReadOnlySpan<byte> wave, string chunkId)
    {
        ReadOnlySpan<byte> id = Encoding.ASCII.GetBytes(chunkId);
        for (int i = 12; i <= wave.Length - 8; i++)
        {
            if (wave.Slice(i, 4).SequenceEqual(id)) return i + 4;
        }
        throw new InvalidOperationException($"Chunk {chunkId} not found.");
    }

    private static void WithTemporaryRoot(Action<string> action)
    {
        string root = Path.Combine(Path.GetTempPath(), "WasapiRecorderSmokeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            action(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static TException AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}, but no exception was thrown.");
    }
}
