# Live WASAPI validation

Date: 2026-08-14  
Host: Windows 11 Pro Insider Preview, build 26220, x64  
Test signal: deterministic 1 kHz, 48 kHz stereo PCM16 WAV, two seconds at 25% amplitude  
Raw-audio retention: none; the harness deleted its tone and capture directory before reporting success

## Executed tests

| Path | Render endpoint | Captured format | Duration | Peak | 1 kHz magnitude | 1 kHz / 700 Hz | Overruns | Runtime discontinuities | Timestamp gaps | Result |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| Default-endpoint loopback | Lautsprecher (Superlux E205U), endpoint ID hashed in output | 48 kHz, stereo, 32-bit float, valid 32, mask `0x3`, extensible | 2.910 s | 0.694679 | 0.171894 | 254.89 | 0 | 0 | 0 | Pass |
| Current-process loopback | Process-loopback virtual device targeting the harness PID | 48 kHz, stereo, 32-bit float | 2.850 s | 0.250000 | 0.175434 | effectively infinite | 0 | 0 | 0 | Pass |

The endpoint stream returned one raw `AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY` flag on frame zero and no later discontinuity. The harness reports the raw count and first affected frame separately, then classifies only later flags as runtime discontinuities. Microsoft defines the flag as lack of correlation with a prior packet, possibly from a stream-state transition or timing glitch; classifying this repeatable frame-zero instance as startup-only is an evidence-based inference, not a claim that all discontinuity flags are harmless. See [Microsoft's buffer-flag documentation](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/ne-audioclient-_audclnt_bufferflags).

Both captures contained the intended 1 kHz signal with strong rejection of the 700 Hz comparison frequency. Neither path inserted silence or reported ring-buffer overruns or packet-position gaps.

## Reproduction

```powershell
dotnet restore tests\WasapiRecorderPrototype.LiveTests\WasapiRecorderPrototype.LiveTests.csproj
dotnet run --project tests\WasapiRecorderPrototype.LiveTests\WasapiRecorderPrototype.LiveTests.csproj -c Release --no-restore
```

The harness plays two short audible tones through the current default render endpoint. It hashes the endpoint ID, retains the friendly name for routing evidence, analyzes the app's finalized WAV output, and deletes all generated audio before emitting a passing report.

## Evidence boundary

Verified on this host:

- Default-render endpoint loopback through one physical USB audio endpoint.
- Process-specific loopback targeting a controlled process on build 26220.
- Actual `WAVEFORMATEXTENSIBLE` negotiation and parsing on the endpoint path.
- Audio-content sanity, final WAV parsing, overrun/discontinuity/timestamp-gap counters, and post-test deletion.

Not verified:

- Windows 10 build 19041 system loopback.
- Windows build 20348 process loopback.
- A non-Insider Windows 11 build.
- Installed HDMI/DisplayPort, Bluetooth, and VB-Cable endpoints. They were inventoried but were not the default route and were not changed automatically.
- Device switch/invalidation, unplug/replug, Bluetooth profile changes, high-load capture, or long-duration soak behavior.
- 44.1 kHz, mono, or multichannel live endpoint formats; those formats currently have contract-level tests only.

Hyper-V services are installed and running, but `Get-VM` returned zero visible VMs. Minimum-build validation therefore requires suitable 19041 and 20348 machines or VM images plus audio-routing support; it cannot be inferred from the build-26220 result.
