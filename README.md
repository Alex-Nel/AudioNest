# AudioNest

A digital audio workstation with non-destructive multitrack editing.

## Features

- **Non-destructive multitrack editing:** waveforms, split/trim/move, grouped
  selection, cut/copy/paste, snapping, and undo/redo without rewriting source audio.
- **Disk-backed playback:** small clips use memory; larger sources and prepared
  plugin audio stream from a temporary local cache. Press Esc to cancel a file job.
- **Clip and track mixing:** mono/stereo tracks, mute/solo, independent volume and
  stereo balance, live mix controls, and input/output peak meters.
- **Built-in effects:** gain, compressor, limiter, peak normalizer, multiband noise
  reduction or automatic RNNoise speech cleanup, amplifier, reverb, echo, and distortion, with exact-value entry,
  bypass, and drag-reorderable clip/track chains.
- **Reusable effect packages:** named chains with grouped controls, independent
  instances, reset/update, and `.audiopack` import/export.
- **VST 2/VST 3 effects:** isolated scanning, native or generic editors, saved
  instance state, and latency-compensated cached processing shared by playback/export.
- **Recording and formats:** stereo or mono capture with a live waveform;
  WAV/MP3/AAC/M4A/OGG/FLAC import, WAV/MP3/AAC/OGG/FLAC export, and undoable
  project-rate conversion from 8–192 kHz.
- **Audio device preferences:** Edit → Input/Output Devices… selects recording input and
  playback output independently, with System default and persistent app-wide choices.
- **Individual clip export:** right-click a timeline clip → **Export clip…** to
  export its trimmed audio with clip and track effects, without mixing other clips.
- **Portable projects:** versioned project files with a sibling media folder,
  deduplicated audio, and embedded applied effect-package/plugin settings.
- **Adaptable interface:** dark/light themes, resizable tracks and panels,
  keyboard shortcuts, and a native macOS menu bar.

## Architecture

Start with [docs/CODE_GUIDE.md](docs/CODE_GUIDE.md) for a module map, file guide and an edit-to-audio walkthrough. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for dependency rules and extension guidance, [docs/ROADMAP.md](docs/ROADMAP.md) for feature status, and [AUDIT.md](AUDIT.md) for the implementation/change/verification record.

| Layer | Assemblies |
|---|---|
| Hardware abstraction | `AudioNest.Hardware`, `AudioNest.Hardware.SoundFlow` |
| Real-time audio engine | `AudioNest.Audio` |
| Plugin registration / native hosting / preparation | `AudioNest.Plugins` |
| Project / domain | `AudioNest.Domain`, `AudioNest.Application`, `AudioNest.Persistence` |
| Presentation | `AudioNest.Desktop` |



## Verify

Requires the **.NET 10 SDK**. Run from the repository root:

```sh
dotnet restore AudioNest.sln
dotnet build AudioNest.sln -c Release
dotnet test AudioNest.sln -c Release --filter "Category!=AudioAllocation"
dotnet test AudioNest.sln -c Release --filter "Category=AudioAllocation" --settings tests/AudioNest.Tests/Allocation.runsettings
```

Tests cover editing/history, effects/mixing, rendering, transport, persistence,
codecs, and headless desktop flows; they do **not** capture a real microphone or
play through speakers. See [docs/TESTING.md](docs/TESTING.md) for hardware checks.
`scripts/Test-NativePlugins.ps1` additionally builds pinned VST fixtures and runs
native plugin tests and a Windows Native AOT editor-window smoke test.



## Run

Install the **.NET 10 SDK**, then:

```sh
dotnet restore AudioNest.sln
dotnet run --project src/AudioNest.Desktop
```

Compatible on Windows, macOS, and Linux.
Microphone capture needs OS permission and an available input device.

Choose **Edit → Input/Output Devices…** to select recording and playback devices.
Each has a separate **Mono / Stereo** selector. Both default to **Stereo**.
Input mode sets the channel count for new recordings. Mono output averages the
left and right channels after track mixing, for playback only. It does not
change recordings, track layouts, or exports.

With stereo output, mono tracks play centered and stereo tracks preserve left
and right. Recording in stereo on a mono track keeps both channels in the saved
take. Switching the track to stereo restores their separation, even after reopening
the project. A mono recording on a stereo track starts with identical channels.

**Apply** saves choices for every project and future launches; **Cancel** leaves
them unchanged. **Refresh** rescans connected devices without starting playback or
recording. **System default** uses the OS-selected device.

Changing output pauses playback without moving the playhead; press Play to use
the new output. Input-only changes apply to the next recording. Device settings
are disabled while recording or busy. Missing saved devices remain selected and
show an error rather than silently switching to another microphone; reconnect,
Refresh, or explicitly choose System default. Preferences are stored separately
from projects in the app's local `AudioNest/Settings/audio-devices.json`.

## Publish

Regular self-contained builds include .NET runtime.
Native AOT builds get better performance. Neither requires users to install .NET.
Run the correct command for your platform and architecture.

### Normal build

```sh
# Windows (x64 and ARM64)
dotnet publish src/AudioNest.Desktop -c Release -r win-x64 --self-contained true -o artifacts/regular/win-x64
dotnet publish src/AudioNest.Desktop -c Release -r win-arm64 --self-contained true -o artifacts/regular/win-arm64

# macOS (Intel / Apple Silicon)
dotnet publish src/AudioNest.Desktop -c Release -r osx-x64 --self-contained true -o artifacts/regular/osx-x64
dotnet publish src/AudioNest.Desktop -c Release -r osx-arm64 --self-contained true -o artifacts/regular/osx-arm64

# Linux (x64 and ARM64)
dotnet publish src/AudioNest.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/regular/linux-x64
dotnet publish src/AudioNest.Desktop -c Release -r linux-arm64 --self-contained true -o artifacts/regular/linux-arm64
```

### AOT build

Publish on the **target OS** with its
[native compiler prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)
installed; cross-OS AOT compilation is not supported.

```sh
# Windows (x64 and ARM64)
dotnet publish src/AudioNest.Desktop -c Release -r win-x64 -p:PublishAot=true -o artifacts/aot/win-x64
dotnet publish src/AudioNest.Desktop -c Release -r win-arm64 -p:PublishAot=true -o artifacts/aot/win-arm64

# macOS (Intel / Apple Silicon)
dotnet publish src/AudioNest.Desktop -c Release -r osx-x64 -p:PublishAot=true -o artifacts/aot/osx-x64
dotnet publish src/AudioNest.Desktop -c Release -r osx-arm64 -p:PublishAot=true -o artifacts/aot/osx-arm64

# Linux (x64 and ARM64)
dotnet publish src/AudioNest.Desktop -c Release -r linux-x64 -p:PublishAot=true -o artifacts/aot/linux-x64
dotnet publish src/AudioNest.Desktop -c Release -r linux-arm64 -p:PublishAot=true -o artifacts/aot/linux-arm64
```

Distribute the **whole publish directory**, including native libraries and license
notices. Publishing does not create installers, signed/notarized macOS `.app`
bundles, or a complete release-compliance package.

## Current limits

Clip export starts at zero with no timeline-leading silence and lasts exactly the
trimmed clip length (lossy formats may add encoder padding). It includes clip/track
volume, balance, channel layout, ordered effects, packages and applied plugin
settings. Mute/solo are ignored for this explicit export; bypassed effects stay
bypassed. Track effects are processed from fresh state using only this clip, so
overlaps/earlier clips cannot influence dynamics or normalization. Effect tails
stop at the clip's end. The usual export dialog defaults to MP3 and suggests the
clip's name; whole-project export remains available from File → Export….

**Effects → Add Noise Reduction** defaults to **Multiband**. Hover over each
parameter name for help. Choose **RNNoise** for automatic local speech cleanup.
It can also suppress music and other wanted sounds, so use it on voice clips
or tracks. Switching back restores the manual settings. Preparation is
cancellable with Esc. Distribute the native library alongside the app
(`rnnoise.dll` on Windows x64/arm64, `librnnoise.so` on Linux x64/arm64, and
`librnnoise.dylib` on macOS Intel and Apple Silicon). The matching library
is bundled automatically on those targets. See [RNNoise build notes](third_party/RNNoise/README.md).

Choose a timeline tool from **Tools** or the toolbar. **Selection (V)** moves
and trims clips. **Track select forward (A)** selects clips starting at or after
the clicked clip on that track. Drag to move them together. **Razor (C)** splits
a clip. With **Hand (H)**, left-drag to pan across time and tracks. Right-drag
right or up to zoom in, left or down to zoom out, anchored at the press point.
Zoom reaches 48,000 pixels per second (one pixel per frame at 48 kHz).
At that level, hold **Alt** to bypass snapping for single-frame edits.

**Loop** beside Snap (**Tools → Loop**) is on by default.
Playback stops at the last clip and **Space** restarts from the beginning.
Turn it off to keep playing through silence and pause or resume beyond the
last clip. This does not extend the project or exported audio.

You can pause playback with **Space** or use **Stop** during a save or export.
The job continues independently; **Esc** cancels the job. **Save as…** and
**Export** protect the project's working audio, sources retained by undo/redo
or the clipboard, and content-addressed audio in portable media folders.
Choose separate filenames for projects and exports.

Select multiple files in **Import audio** to place them end-to-end in picker
order on the selected track, starting at the playhead. Undo removes the whole
batch. If a file fails to load, the project stays unchanged. AudioNest can
decode up to two files concurrently when importing or opening a project.

Importing a byte-identical file again, even under a different name, creates
a new full-length clip sharing the current project's original and decoded audio.
Each clip has independent placement, trims, volume and effects.

Deleting or cutting the last clip that uses a source automatically removes
that source from the project. Undo restores both, and cut clips can still be
pasted. No files are deleted. Use **Save as…** with a new project name to
create a portable copy containing only the media still in use.

Cancelling a background plugin refresh keeps the previous audio playing.
Use **Tools → Refresh plugins** to retry with the current plugin catalog.
If processed audio sounds stale, choose **Tools → Reprocess timeline audio**.
This rebuilds effects and normalization from the current decoded media, resets
live effect state and keeps your edits, history and cursor. Press **Esc** to
cancel and keep the previous audio. It does not reread original files.

Playback and mixdown defer effects on muted clips, muted tracks and tracks
excluded by Solo. Their clips still count toward the timeline length. When
you bring a track back into the mix, AudioNest reuses unchanged renders
where possible and prepares any edits before switching playback. Reprocessing
discards cached results for excluded tracks and leaves them deferred.

When you edit the timeline, AudioNest reuses unchanged clip data, effect
settings and timeline indexes. Each playback plan keeps its own working
buffers and effect state so preparing a change leaves live playback intact.
When playback switches plans, unchanged Echo, Reverb and Multiband effects
can take over their existing buffers between audio blocks. This preserves
tails and filter history while reducing the work needed during a live edit.

AudioNest can prepare independent normalization scans, RNNoise clips and
tracks in parallel. For a single longer RNNoise render it can process the
left and right channels concurrently.
Export can also process built-in effects on separate tracks or overlapping
clips in parallel. Each job uses up to four CPU threads, depending on the
machine. Effect order and mix order stay fixed. Live playback uses prepared
audio and never waits for these workers.

During playback and export, AudioNest skips gaps on a track once all its
effects have settled. Echo and reverb tails continue to play, and dynamics
and Multiband noise reduction keep updating until their state stops changing.
There is no loudness threshold for skipping quiet audio.

When the normalizer is the first active effect on a clip, AudioNest can
reuse exact waveform peaks, accounting for trims, clip volume and mono
mixing. Track normalization and normalization after other effects still
measure the complete processed signal.

When a VST or RNNoise chain needs temporary disk storage, AudioNest batches
reads and writes and processes compatible built-in effects in a single pass.

### Parallel VST processing

In **Tools → Plugin Manager**, select a VST2 or VST3 effect and choose
**Test compatibility**. AudioNest tests independent instances in a separate
process using synthetic stereo audio at 48 kHz and the plugin's default
settings. It compares the output with a serial render. This test cannot
guarantee stability for every preset or sample rate. Actual renders run
inside AudioNest, so an incompatible plugin can crash the application.

- **Automatic** (default): process serially until the test passes. Retest
  after an update changes the plugin binary's size or modification time.
- **Enabled**: bypass the test. Use only for plugins you trust to run concurrently.
- **Disabled**: keep chains containing this effect serial. The effect stays active.

Clear **Parallel VST processing** to run all plugins serially. These choices
are local and apply the next time audio needs processing. To rebuild cached
audio now, use **Tools → Reprocess timeline audio**. Independent clips run
before dependent tracks. Each chain stays in order, and each plugin processes
its audio from start to finish. macOS keeps native processing on the UI
thread; systems with fewer than three logical processors also stay serial.

Keep the `.audionest` file and its sibling `.media` folder together. AudioNest
checks the SHA-256 filenames of portable originals on open and save. If a copy
is damaged and the original session still has its intact source, save again
from that session to repair the copy. Otherwise restore the file from backup.

- New projects default to 48 kHz stereo; the project rate is editable from 8–192 kHz.
  Imported rates/channels are normalized by
  the hardware adapter. Export uses default codec settings (no bitrate/quality UI).
  Imports have no fixed duration limit. Files decode before editing. Allow about
  22 MiB per minute at 48 kHz stereo for each disk-backed source, rate variant
  or plugin bake, in addition to the original media and any temporary conversion.
  **WAV** covers classic RIFF and large RF64 files under the same `.wav`
  extension. Exports and recordings use classic WAV when possible and switch
  automatically to RF64 when the 32-bit size fields would overflow (about
  4 GiB). For large files, use a filesystem and other audio tools that
  support those sizes and RF64. AudioNest also reads PCM and float BW64 WAVs.
  Compressed exports check free space as they grow. FLAC exports store an
  exact frame count, up to 68,719,476,735 frames (about 398 hours at 48 kHz).
  For longer mixes choose WAV. MP3 and AAC can include encoder delay and
  padding, so their decoded length may differ slightly from the timeline.
- **View → Audio Diagnostics…** shows playback load, read-ahead, memory,
  cache, recording and processing statistics while you work. Reset counters
  before reproducing a problem, then copy the report. It omits device IDs,
  project names and paths. See [Audio health](docs/AUDIO_HEALTH.md) for
  measurement details and repeatable benchmarks.
- **Edit → Audio Cache…** shows disk usage, clears cached audio and sets the
  maximum retained size (8 GiB by default; enter 0 to disable). AudioNest
  reuses decoded disk-backed audio and waveforms across projects under
  `AudioNest/Cache/Decoded` in local application data. It checks original
  file contents on reopen and removes the least recently used entries first.
  Files unused for 30 days expire during cleanup. Clearing is immediate;
  active clips remain playable and release space when closed. Temporary
  processing files and open audio can use additional space. Always keep
  the original media: projects never depend on the cache.
- AudioNest can reuse up to four intermediate results per clip or track when
  you edit later effects in a chain. These temporary checkpoints share a
  24 MiB allowance within the PCM memory budget and up to 512 MiB on disk
  across windows. Disk writes are also limited by free space and 10% of the
  configured decode cache limit. Oversized results are skipped. **Audio
  Diagnostics** reports usage and estimated processing skipped before copy
  costs. Plugins that generate random audio may sound different after a rebuild.
- The final mix is still safety-clamped, not loudness-normalized. Unchanged dynamics retain envelopes across live mix edits.
- Newly edited/bypassed effects and seeks restart their envelopes without pre-roll or parameter crossfades.
- Monitoring, overdub playback, and recording-time effects are unavailable.
  If importing a take fails,
  its original WAV remains in the working-media folder. After an interruption,
  AudioNest checks unfinished takes on startup and lists recovered WAVs for
  import. Only complete frames written to disk can be recovered.
- Pitch/tempo/speed processing, learned-profile/AI denoising, convolution reverb,
  and oversampled distortion are **not implemented**. Extension contracts are not claims of those capabilities.
- Undo/redo retains 200 metadata edits and is not persisted across sessions.
- Working media is intentionally retained; clean it manually only after saving
  and verifying all projects that need it.

Dependencies retain their respective licenses. SoundFlow is MIT-licensed; its
FFmpeg codec includes LGPL dependencies. See [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md)
for packaging obligations and bundled notices. Its upstream
maintainer has announced limited support through February 2027.
