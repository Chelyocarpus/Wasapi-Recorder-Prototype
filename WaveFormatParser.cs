using System.Runtime.InteropServices;

namespace WasapiRecorder;

/// <summary>
/// Converts the unmanaged format returned by WASAPI into the exact
/// uncompressed stream contract used by the ring buffer and WAV writer.
/// WAVEFORMATEXTENSIBLE's subtype, valid-bit count, and channel mask are
/// authoritative; container width alone never identifies float samples.
/// </summary>
internal static class WaveFormatParser
{
    public static AudioFormat Parse(IntPtr formatPointer)
    {
        if (formatPointer == IntPtr.Zero) throw new ArgumentNullException(nameof(formatPointer));

        WAVEFORMATEX wave = Marshal.PtrToStructure<WAVEFORMATEX>(formatPointer);
        bool isFloat;
        int validBits = wave.wBitsPerSample;
        uint channelMask = 0;
        bool useExtensible = false;

        switch (wave.wFormatTag)
        {
            case WAVEFORMATEX.WAVE_FORMAT_PCM:
                isFloat = false;
                break;
            case WAVEFORMATEX.WAVE_FORMAT_IEEE_FLOAT:
                isFloat = true;
                break;
            case WAVEFORMATEX.WAVE_FORMAT_EXTENSIBLE:
                if (wave.cbSize < 22)
                {
                    throw new NotSupportedException("WAVEFORMATEXTENSIBLE is shorter than its required 22-byte extension.");
                }

                WAVEFORMATEXTENSIBLE extensible = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(formatPointer);
                if (extensible.SubFormat == ComGuids.KSDATAFORMAT_SUBTYPE_PCM)
                {
                    isFloat = false;
                }
                else if (extensible.SubFormat == ComGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT)
                {
                    isFloat = true;
                }
                else
                {
                    throw new NotSupportedException($"Unsupported WAVEFORMATEXTENSIBLE subtype {extensible.SubFormat}.");
                }

                validBits = extensible.wValidBitsPerSample;
                channelMask = extensible.dwChannelMask;
                useExtensible = true;
                break;
            default:
                throw new NotSupportedException($"Unsupported WASAPI wave format tag 0x{wave.wFormatTag:X4}.");
        }

        Validate(wave, validBits, isFloat);
        return new AudioFormat(
            checked((int)wave.nSamplesPerSec),
            wave.nChannels,
            wave.wBitsPerSample,
            wave.nBlockAlign,
            isFloat,
            validBits,
            channelMask,
            useExtensible);
    }

    private static void Validate(WAVEFORMATEX wave, int validBits, bool isFloat)
    {
        if (wave.nChannels == 0 || wave.nSamplesPerSec == 0 || wave.wBitsPerSample == 0)
        {
            throw new NotSupportedException("WASAPI returned an incomplete audio format.");
        }
        if (wave.wBitsPerSample % 8 != 0)
        {
            throw new NotSupportedException("The sample container width must be byte-aligned.");
        }
        if (validBits <= 0 || validBits > wave.wBitsPerSample)
        {
            throw new NotSupportedException("The valid-bit count exceeds or omits the sample container width.");
        }
        if (isFloat && validBits != wave.wBitsPerSample)
        {
            throw new NotSupportedException("Floating-point formats must use the full sample container width.");
        }

        int expectedBlockAlign = checked(wave.nChannels * (wave.wBitsPerSample / 8));
        ulong expectedByteRate = (ulong)wave.nSamplesPerSec * (uint)expectedBlockAlign;
        if (wave.nBlockAlign != expectedBlockAlign || wave.nAvgBytesPerSec != expectedByteRate)
        {
            throw new NotSupportedException("WASAPI returned inconsistent block-alignment or byte-rate fields.");
        }
    }
}
