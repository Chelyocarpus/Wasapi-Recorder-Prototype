namespace WasapiRecorder;

/// <summary>
/// Tracks capture-packet positions in audio frames. The device position from
/// IAudioCaptureClient.GetBuffer identifies the first frame in that packet,
/// which makes it a safe basis for detecting a gap between packets. Invalid or
/// non-monotonic timestamps rebase tracking without inventing silence.
/// </summary>
internal sealed class CapturePositionTracker
{
    private ulong? _expectedNextFrame;

    public ulong ObservePacket(ulong devicePosition, uint packetFrames, bool timestampValid)
    {
        if (!timestampValid)
        {
            _expectedNextFrame = null;
            return 0;
        }

        ulong missingFrames = 0;
        if (_expectedNextFrame is ulong expected && devicePosition > expected)
        {
            missingFrames = devicePosition - expected;
        }

        _expectedNextFrame = devicePosition <= ulong.MaxValue - packetFrames
            ? devicePosition + packetFrames
            : null;
        return missingFrames;
    }
}
