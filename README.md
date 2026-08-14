# WASAPI Loopback Recorder (Prototype)

A lightweight, performance-oriented Windows desktop app that records system audio and tags the result with now-playing metadata from anything that reports to Windows' media session manager (GSMTC). Built as a .NET 9 WinForms prototype on raw WASAPI COM interop, with no NAudio or CSCore dependency.

> [!IMPORTANT]
> Requires Windows 10 version 2004 (build 19041) or later for system loopback. Explicit single-app capture requires Windows build 20348 or later and fails closed on older builds.

## Contents

- [Requirements](#requirements)
- [Usage](#usage)
- [Architecture](#architecture)
- [Source files](#source-files)
- [Design rules](#design-rules)
- [Cleaning up leftover files](#cleaning-up-leftover-files)
- [Known limitations](#known-limitations)
- [Compatibility evidence](#compatibility-evidence)

## Requirements

Common to all:

- Windows 10 2004+ (build 19041) for system loopback; build 20348+ for explicit single-app capture
- `ffmpeg` on `PATH`

**Running a self-contained exe** (published with `--self-contained true`, see [Usage](#usage)):

- Nothing extra, the runtime is bundled in the exe

**Running a prebuilt exe** (framework-dependent, the default build):

- .NET 9 Desktop Runtime

**Developing** (building/running from source):

- .NET 9 SDK (includes the runtime, so no separate install needed)

## Usage

```sh
dotnet run
```

To produce a standalone exe that doesn't require the .NET runtime on the target machine:

```sh
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

A window opens. Confirm an output folder (defaults to `D:\Music\WasapiRecordings`), pick an MP3 quality, and click **Start Recording**.

> [!NOTE]
> Every control on this screen is saved to `settings.ini` next to the exe (output folder, quality, delete-WAV checkbox, Source) and restored on the next launch. Delete the file to reset to defaults.

| Control | Effect |
|---|---|
| **Quality** | MP3 bitrate: 128 / 160 / 192 / 256 / 320 kbps |
| **Delete WAV after successful MP3 encode** | Off by default. Deletes the lossless source once ffmpeg confirms a clean encode. |
| **Source** | Captures one specific app's audio instead of the whole system mix. See [Source picker](#source-picker). |

### Output layout

Each session writes its working files, WAV, `.meta.json`, cover art, into a timestamped subfolder. The finished MP3 goes straight into the output root you picked, not the subfolder, since that's the file you'll go looking for.

Filenames follow `Artist - Title.mp3`, sanitized for the filesystem and checked against anything already in the root. A repeat recording becomes `Artist - Title (2).mp3` rather than overwriting the first.

> [!NOTE]
> If GSMTC hasn't reported metadata yet (the first moment of a recording), the file falls back to `segment_NNN` naming until the first `MediaPropertiesChanged` event arrives.

### Source picker

The **Source** dropdown uses readable application names such as **Spotify**, **Firefox**, and **Microsoft Edge**. The technical GSMTC identifier remains hidden but is still used internally for settings and exact process targeting. It refreshes each time you open it. Resolution is layered: registered Windows app metadata, process/window application identities, and—for opaque desktop media identities such as Spotify's Chromium-generated id—an unambiguous artist/title match against visible windows. The owning executable's signed product description supplies the label and process name.

Leave it on **All system audio (automatic metadata)** to capture the full system mix and tag with whatever Windows considers current. Pin it to one app to isolate that app's audio: record Spotify while a browser tab plays something else, or the reverse.

Picking a source controls two things at once: which app's metadata drives the tagging, and which app's audio gets captured. [Architecture](#architecture) covers how the isolation works.

> [!WARNING]
> If an explicitly selected app cannot be resolved to a running process, recording is rejected before a session is created. The recorder never silently broadens that choice to the full system mix. Start the selected app and retry, or deliberately choose **Auto** if system capture is intended.

## Architecture

```
WASAPI capture thread (MMCSS "Pro Audio")
   -> default-device loopback (whole system mix), or
      process-loopback on one resolved PID plus its child processes
   -> GetBuffer / memcpy / ReleaseBuffer only
   -> RingBuffer (lock-free SPSC, ~10-60s of audio)
        -> WAV writer thread (pre-opened file, header patched per split/stop)
             -> bounded single FFmpeg worker + ID3 tags (after each finalized track)

GSMTC session manager (owned by MainForm, lives for the whole app session)
   -> event-driven (SessionsChanged / CurrentSessionChanged / MediaPropertiesChanged)
   -> optionally pinned to one SourceAppUserModelId (the Source dropdown)
   -> debounced (250ms) cache update
   -> slow safety poll (1.5s while recording, 7s idle)
   -> splits to a new WAV/MP3 segment on a cached title/artist change
```

## Source files

| File | Responsibility |
|---|---|
| `RingBuffer.cs` | Lock-free single-producer/single-consumer byte ring buffer. Never blocks; drops and counts overruns when full. |
| `NativeAudio.cs` | Raw WASAPI COM interop (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`) plus correctly packed wave-format structures, no NAudio or CSCore dependency. |
| `WaveFormatParser.cs` | Validates WASAPI's uncompressed format contract and interprets `WAVEFORMATEXTENSIBLE` from its subtype, valid bits, and channel mask rather than container width guesses. |
| `Mmcss.cs` | Calls `AvSetMmThreadCharacteristicsW("Pro Audio")` for the capture thread. |
| `CaptureThread.cs` | The dedicated capture thread. Negotiates format first, then waits for an explicit `BeginCapture()` signal before touching the live stream. It detects confirmed gaps from consecutive packet positions returned by `IAudioCaptureClient::GetBuffer`; invalid or non-monotonic timestamps never synthesize silence. Endpoint loopback parses the complete extensible subtype/mask/valid-bit contract. Process loopback requests a fixed 48 kHz stereo float output with explicit audio-engine channel/rate conversion. |
| `ProcessLoopback.cs` | Native interop for process-specific loopback capture (`ActivateAudioInterfaceAsync`, `AUDIOCLIENT_ACTIVATION_PARAMS`, the `IActivateAudioInterfaceCompletionHandler` callback). Makes the Source picker isolate audio, not just metadata. |
| `ProcessAudioTarget.cs` | Resolves a GSMTC `SourceAppUserModelId` (e.g. `"Spotify.exe"`) to a running process id for `ProcessLoopback` to target. Classic Win32 apps only; an unresolvable explicit source fails closed instead of falling back to full-mix loopback. |
| `WavWriter.cs` | Drains the ring buffer on its own thread. Pre-opens the file with a format-appropriate RIFF header (classic or `WAVEFORMATEXTENSIBLE`) and patches the real size on finalize. It preserves valid bits and channel masks, rejects classic-RIFF overflow at the last complete frame, and makes a writer failure stop/finalize the recording. Track changes enqueue an absolute frame marker; the writer splits a buffered chunk at that exact boundary before opening the next WAV. |
| `GsmtcTracker.cs` | Event-driven GSMTC session and metadata cache, debounced, with a slow poll as a backstop. Owned by `MainForm` for the app's whole lifetime, not per recording, so the source list exists before the first recording starts. `SetPreferredSource(id)` pins tracking to one app; `GetAvailableSourceIds()` lists what's currently available. `CaptureMetadataAsync()` reads the cache only; `SaveThumbnailAsync()` does the actual thumbnail I/O separately, once the caller knows the filename it wants. None of this runs on the hot event path. |
| `MetadataSnapshot.cs` | JSON snapshot model matching the GSMTC-to-ID3 schema, saved next to each segment. |
| `Mp3Encoder.cs` | Verifies `ffmpeg` before capture begins, then encodes finalized track segments at the chosen bitrate with metadata and cover art. FFmpeg runs below normal priority. A nonzero exit, launch failure, missing output, or empty output is an actionable error; partial MP3s are removed. |
| `PostCaptureEncodeQueue.cs` | One bounded background worker. A track split starts encoding as soon as its WAV and metadata are finalized; jobs remain strictly sequential, so track changes never create concurrent FFmpeg processes. |
| `Recorder.cs` | Orchestrator. Builds each segment's `Artist - Title` filename from the GSMTC snapshot before opening the WAV file, handles a track change mid-recording by closing the current segment and starting a new one, and runs one idempotent finalization path for manual stops, capture faults, and writer faults. It tracks overrun and discontinuity counters and prints the end-of-recording summary. Takes a shared `GsmtcTracker`, the output root, bitrate, delete-WAV flag, and source app id; resolves the source to a PID via `ProcessAudioTarget` without owning or disposing the tracker. |
| `Cleanup.cs` | Startup, repair-only pass for app-marked session folders. It parses RIFF chunks before fixing sizes and never scans arbitrary WAV trees; see [Cleaning up leftover files](#cleaning-up-leftover-files). |
| `AppSettings.cs` | Loads and saves `settings.ini` next to the exe: output folder, bitrate, delete-WAV flag, preferred source. Plain key/value INI, no external dependency. |
| `MainForm.cs` / `Program.cs` | The WinForms shell: output folder picker, quality dropdown, delete-WAV checkbox, Source dropdown, Start/Stop button, live now-playing and overrun readouts, log. Owns the long-lived `GsmtcTracker`, loads/saves `AppSettings`, and runs `Cleanup.RepairOrphanedWavHeaders` once in the background on startup. |

## Design rules

- **Track-end encoding is isolated and bounded.** Once a split WAV and its metadata are finalized, one background worker starts FFmpeg at below-normal priority while capture continues into the next WAV. The queue holds at most eight waiting segments and never runs concurrent encoders. Stop waits for the final segment and all queued conversions.
- **The capture loop performs bounded packet work only.** It gets/releases packets, copies PCM or zeroes, and updates counters. No disk I/O, GSMTC calls, or logging runs inside `CaptureThread.Run()`'s hot loop.
- **The ring buffer never blocks the producer.** `RingBuffer.TryWrite` drops data and counts an overrun instead of stalling the capture thread.
- **The capture thread runs at MMCSS priority.** `CaptureThread` calls `AvSetMmThreadCharacteristicsW("Pro Audio")`, falling back to `"Audio"`.
- **A separate thread writes to disk.** `WavWriter` drains the ring buffer independently, so a disk hiccup never touches the capture thread.
- **Timing problems surface explicitly.** Ring-buffer overruns, WASAPI discontinuities, packet-position gaps, inserted silence, and unfilled gap frames appear in the end-of-run summary.
- **Nothing writes to stdout on the hot path.** Console logging happens only at start, stop, and track-split.
- **The output file opens before capture starts.** `CaptureThread.Start()` negotiates format but doesn't call `IAudioClient::Start()` until `Recorder` has opened the WAV file and started the writer thread.
- **Thumbnail I/O does not delay capture startup.** The matching cached thumbnail handle is captured with the metadata, then artwork and JSON persistence run in parallel after the WAV writer is ready.
- **Capture faults are terminal and visible.** A WASAPI worker failure clears the recording state immediately, notifies the UI, and starts the same finalization path as a manual stop so the writer still patches the WAV header and GSMTC returns to its idle polling state.
- **Track splits use the PCM timeline.** The GSMTC callback marks the ring buffer's accepted-frame counter immediately. The writer cannot consume past that marker until the next destination is ready, so backlog is not assigned according to metadata-I/O timing.
- **GSMTC never touches the capture thread.** All GSMTC interaction lives in `GsmtcTracker` and `Recorder`, driven by WinRT events and a slow poll, decoupled from audio entirely.

## Cleaning up leftover files

Each new recording session contains a versioned `.wasapi-recorder-session` marker. On startup, repair examines only immediate session folders carrying that exact marker and only WAV files directly inside them. It rejects reparse-point directories/files, malformed RIFF layouts, unsupported formats, unaligned PCM data, and files larger than classic RIFF can represent.

The parser walks chunks to find `fmt ` and `data`; it does not assume a 44-byte header or a data-size field at byte 40. Sessions created by older app versions do not have the marker and are intentionally left untouched because the app cannot prove ownership safely.

## Known limitations

- Loopback-only: records what's playing, either the default render device or one targeted process. No microphone input, no exclusive mode.
- The "Auto" path follows a single default render device. A device change/invalidation stops and finalizes the recording with an error; it does not switch devices and resume automatically.
- `RingBuffer` sizes itself assuming a 48kHz/stereo/float mix before the real format is known. Windows almost always mixes at that rate, but it isn't guaranteed.
- `ffmpeg` failures include the exit code and a bounded stderr summary in the UI/log. There is no automatic retry or alternate encoder.
- Output uses classic RIFF/WAV, not RF64/WAVE64. If one segment reaches the frame-aligned RIFF size ceiling just below 4 GiB, the writer stops capture, patches the representable header, and reports an error; it does not wrap the size fields or silently create an invalid file.
- System loopback requires Windows 10 2004 (build 19041) or later. Process-specific loopback requires build 20348 or later and has no automatic system-mix fallback.
- Packaged/AUMID source resolution requires Windows to expose the same AUMID on a queryable running process. Protected, already-exited, or otherwise inaccessible targets are rejected before capture rather than falling back to the system mix.
- `ProcessAudioTarget` picks the earliest-started same-named process as the target's root, which can pick the wrong process for an app with an unusual startup order. A real parent-process lookup would need a WMI query or `NtQueryInformationProcess`, neither implemented here.

## Compatibility evidence

- The project targets and builds against `net9.0-windows10.0.19041.0`. Process-loopback entry is additionally guarded at runtime for Windows build 20348 or later.
- Automated smoke tests cover common 44.1 kHz PCM parsing, 48 kHz classic float WAV, extensible multichannel float headers, extensible PCM-versus-float subtype parsing, channel masks/valid bits, conversion flags, exact split boundaries, cleanup parsing, and RIFF overflow rejection.
- Live validation on Windows build 26220 passed default-endpoint loopback through a physical USB Superlux E205U endpoint and process-specific loopback through a controlled tone-producing process, with zero overruns, runtime discontinuities, or timestamp gaps. See [the live WASAPI validation report](docs/LIVE_WASAPI_VALIDATION.md).
- This is one-host/one-physical-route evidence, not a full Windows hardware compatibility matrix. Builds 19041 and 20348, the installed HDMI/Bluetooth routes, device changes, load/soak behavior, and representative 44.1 kHz, mono, and multichannel live formats remain unverified.
