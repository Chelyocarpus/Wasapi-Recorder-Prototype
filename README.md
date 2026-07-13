# WASAPI Loopback Recorder (Prototype)

A lightweight, performance-oriented Windows desktop app that records system audio and tags the result with now-playing metadata from anything that reports to Windows' media session manager (GSMTC). Built as a .NET 9 WinForms prototype on raw WASAPI COM interop, with no NAudio or CSCore dependency.

> [!IMPORTANT]
> Requires Windows 10 version 2004 (build 19041) or later. Isolating a single app's audio depends on an API introduced in that release, with no fallback for older builds.

## Contents

- [Requirements](#requirements)
- [Usage](#usage)
- [Architecture](#architecture)
- [Source files](#source-files)
- [Design rules](#design-rules)
- [Cleaning up leftover files](#cleaning-up-leftover-files)
- [Known limitations](#known-limitations)

## Requirements

Common to all:

- Windows 10 2004+ (build 19041) or Windows 11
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

The **Source** dropdown lists every app currently reporting now-playing info to Windows: `Spotify.exe`, `firefox.exe`, or a UWP package id. It refreshes each time you open it.

Leave it on **Auto (currently playing)** to capture the full system mix and tag with whatever Windows considers current. Pin it to one app to isolate that app's audio: record Spotify while a browser tab plays something else, or the reverse.

Picking a source controls two things at once: which app's metadata drives the tagging, and which app's audio gets captured. [Architecture](#architecture) covers how the isolation works.

> [!WARNING]
> If the picked app isn't reporting media yet, recording waits and falls back to `segment_NNN` naming until playback starts. If the app can't be resolved to a running process at all, recording captures the full system mix instead. Check the log either way.

## Architecture

```
WASAPI capture thread (MMCSS "Pro Audio")
   -> default-device loopback (whole system mix), or
      process-loopback on one resolved PID plus its child processes
   -> GetBuffer / memcpy / ReleaseBuffer only
   -> RingBuffer (lock-free SPSC, ~10-60s of audio)
        -> WAV writer thread (pre-opened file, header patched on stop)
             -> ffmpeg MP3 encode + ID3 tags (per segment, after stop)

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
| `NativeAudio.cs` | Raw WASAPI COM interop (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`, `IAudioClock`), no NAudio or CSCore dependency. |
| `Mmcss.cs` | Calls `AvSetMmThreadCharacteristicsW("Pro Audio")` for the capture thread. |
| `CaptureThread.cs` | The dedicated capture thread. Negotiates format first, then waits for an explicit `BeginCapture()` signal before touching the live stream. The loop body only calls GetBuffer/copy/ReleaseBuffer. Detects gaps via `IAudioClock` when available and inserts silence to keep file duration honest. Branches setup between default-device loopback and process-specific loopback. |
| `ProcessLoopback.cs` | Native interop for process-specific loopback capture (`ActivateAudioInterfaceAsync`, `AUDIOCLIENT_ACTIVATION_PARAMS`, the `IActivateAudioInterfaceCompletionHandler` callback). Makes the Source picker isolate audio, not just metadata. |
| `ProcessAudioTarget.cs` | Resolves a GSMTC `SourceAppUserModelId` (e.g. `"Spotify.exe"`) to a running process id for `ProcessLoopback` to target. Classic Win32 apps only; falls back to full-mix loopback with a logged warning for packaged/UWP sources. |
| `WavWriter.cs` | Drains the ring buffer on its own thread. Pre-opens the file with a placeholder 44-byte header and patches the real size on finalize. `SwitchTo()` moves to a new file without stopping capture. |
| `GsmtcTracker.cs` | Event-driven GSMTC session and metadata cache, debounced, with a slow poll as a backstop. Owned by `MainForm` for the app's whole lifetime, not per recording, so the source list exists before the first recording starts. `SetPreferredSource(id)` pins tracking to one app; `GetAvailableSourceIds()` lists what's currently available. `CaptureMetadataAsync()` reads the cache only; `SaveThumbnailAsync()` does the actual thumbnail I/O separately, once the caller knows the filename it wants. None of this runs on the hot event path. |
| `MetadataSnapshot.cs` | JSON snapshot model matching the GSMTC-to-ID3 schema, saved next to each segment. |
| `Mp3Encoder.cs` | Post-record only. Shells out to `ffmpeg` at the chosen bitrate with `-metadata` flags built from the snapshot, plus embedded cover art when a thumbnail exists. |
| `Recorder.cs` | Orchestrator. Builds each segment's `Artist - Title` filename from the GSMTC snapshot before opening the WAV file, handles a track change mid-recording by closing the current segment and starting a new one, discards degenerate segments, tracks overrun and discontinuity counters, and prints the end-of-recording summary. Takes a shared `GsmtcTracker`, the output root, bitrate, delete-WAV flag, and source app id; resolves the source to a PID via `ProcessAudioTarget` without owning or disposing the tracker. |
| `Cleanup.cs` | Startup, repair-only pass that fixes WAV headers left unpatched by an unclean shutdown. Never deletes a file with real content; see [Cleaning up leftover files](#cleaning-up-leftover-files). |
| `AppSettings.cs` | Loads and saves `settings.ini` next to the exe: output folder, bitrate, delete-WAV flag, preferred source. Plain key/value INI, no external dependency. |
| `MainForm.cs` / `Program.cs` | The WinForms shell: output folder picker, quality dropdown, delete-WAV checkbox, Source dropdown, Start/Stop button, live now-playing and overrun readouts, log. Owns the long-lived `GsmtcTracker`, loads/saves `AppSettings`, and runs `Cleanup.RepairOrphanedWavHeaders` once in the background on startup. |

## Design rules

- **No MP3 encoding in the live capture path.** `Mp3Encoder` runs only after a segment's WAV file is fully finalized, on a track split or on stop.
- **The capture loop does nothing but GetBuffer, copy, ReleaseBuffer.** No disk I/O, no GSMTC calls, no logging inside `CaptureThread.Run()`'s hot loop.
- **The ring buffer never blocks the producer.** `RingBuffer.TryWrite` drops data and counts an overrun instead of stalling the capture thread.
- **The capture thread runs at MMCSS priority.** `CaptureThread` calls `AvSetMmThreadCharacteristicsW("Pro Audio")`, falling back to `"Audio"`.
- **A separate thread writes to disk.** `WavWriter` drains the ring buffer independently, so a disk hiccup never touches the capture thread.
- **Overruns surface explicitly.** `RingBuffer.OverrunCount` and `CaptureThread.DiscontinuityCount` appear in the end-of-run summary.
- **Nothing writes to stdout on the hot path.** Console logging happens only at start, stop, and track-split.
- **The output file opens before capture starts.** `CaptureThread.Start()` negotiates format but doesn't call `IAudioClient::Start()` until `Recorder` has opened the WAV file and started the writer thread.
- **GSMTC never touches the capture thread.** All GSMTC interaction lives in `GsmtcTracker` and `Recorder`, driven by WinRT events and a slow poll, decoupled from audio entirely.

## Known limitations

- Loopback-only: records what's playing, either the default render device or one targeted process. No microphone input, no exclusive mode.
- The "Auto" path follows a single default render device, with no handling for a device change mid-recording.
- `RingBuffer` sizes itself assuming a 48kHz/stereo/float mix before the real format is known. Windows almost always mixes at that rate, but it isn't guaranteed.
- `ffmpeg` failures surface as a plain boolean in the summary, with no retry or backoff.
- Requires Windows 10 2004 (build 19041) or later. Process-specific loopback capture depends on it, with no fallback.
- Source resolution only handles classic Win32 (`*.exe`) GSMTC source ids. Packaged and UWP apps fall back to full-mix loopback.
- `ProcessAudioTarget` picks the earliest-started same-named process as the target's root, which can pick the wrong process for an app with an unusual startup order. A real parent-process lookup would need a WMI query or `NtQueryInformationProcess`, neither implemented here.
