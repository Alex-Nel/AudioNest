# Testing

For the module/file map and edit-to-audio flow, see [CODE_GUIDE.md](CODE_GUIDE.md).
Readability-only refactors should retain the existing behavioral assertions,
including failed-preparation rollback, reference-identity reuse, callback allocation
limits, capture cancellation and atomic saves. Run the full native-enabled suite,
format checks and Native AOT smoke/startup checks rather than relying on compilation alone.

## Engine boundaries

See [Audio health](AUDIO_HEALTH.md) for diagnostics semantics, performance
comparisons, resource checkpoints, accelerated stress and opt-in device testing.

`AudioEngineTests` uses a generated source with independent real-time/offline
readers to check 64-bit positions, balanced reservations, whole-callback silence
and echo continuity across retry and live replacement. It checks device-release
failures during edits/history/open, save during playback, retained command guards,
superseded jobs, clipboard source identity and cancellation during encoder
finalization. `ClipExportTests` checks that detached exports with and without
plugins preserve playback's prepared audio. `CodecTests` compares
sequential decoder frames with the RAM import path and checks file release.
Run `Category=AudioAllocation` separately with `Allocation.runsettings`.

`SessionOwnershipTests` exercises RAM and disk variants across library replacement,
single-use media publication, delayed project loads and saves, rollback of failed
imports, custom workspace propagation to drafts, and header/selection identity
through reorder and undo. The delayed store deliberately completes after an edit;
revision checks must work even if the store cannot cancel an in-flight read.

## Disk streaming

`StreamingTests` forces spill with small byte budgets. It compares RAM and
disk through playback and offline DSP, exercises delayed/failing page reads
and superseded seeks, and checks leases, cancellation, history, editor state,
and recording limits. Desktop imports cover 599/600/601 seconds. A generated
601-second WAV exercises desktop import, undo/redo, save, reopen and tail export.
Tests also block a read across Stop and disposal, replay after automatic worker
retirement, inject a low-space error during capture, and recover a partial
stereo frame while another take is still open. For manual recovery testing,
terminate the desktop during a disposable recording, restart, import the WAV
listed at startup and check the tail. Restart again to check it is not relisted.
`CodecTests` compares all five round trips with sequential disk ingestion.
The native smoke compares asynchronous VST2/VST3 disk bakes with the RAM renderer.

`LargeWaveTests` checks both sides of the RIFF size boundary for PCM16 and
float32, counts above 2³² frames, RF64/BW64 decoding, truncation and legacy
take recovery. For a full-size check, allow at least 13 GiB of free space for
the output and decoded PCM. Place one stereo frame (0.25, -0.5) at frame
1,073,741,841 in an otherwise empty project. Export WAV and decode through
`AudioLibrary`. The Windows x64 Release probe produced 4,294,967,448 bytes,
1,073,741,842 decoded frames and the expected last sample in each channel.
It also recovered a marked float32 stereo take containing 536,870,913 frames
and one partial byte, preserving both final samples.

`CompressedBoundaryTests` covers FLAC counts, unknown duration, resampling,
truncated input, rejected mixdown and errors swallowed by native callbacks.
`LongCodecTests` exercises MP3, AAC, FLAC and Ogg encoding, disk import,
tail reads and backward access. By default it uses short signals. To run the
full 2,147,495,993-frame case, set `AUDIONEST_LONG_CODEC_DIR` to a dedicated
writable directory with at least 13 GiB free per concurrent test. For example:

```powershell
$env:AUDIONEST_LONG_CODEC_DIR = 'D:\AudioScratch'
try {
    dotnet test tests/AudioNest.Tests -c Release --filter 'FullyQualifiedName~LongCodecTests'
} finally { Remove-Item Env:AUDIONEST_LONG_CODEC_DIR }
```

The large lossless cases use noise to force encoded output above 4 GiB.
MP3 and AAC use a tone at the end of silence and allow bounded codec padding.
For M4A, compare decoding an AAC fixture against a copy with a 4 GiB extended
`free` box before `mdat` and corresponding `co64` offsets. The audio samples
must match exactly. This checks container addressing separately from duration.

`AudioCacheTests` verifies cross-session reuse for relocated media, corruption
recovery, same-size source edits, format changes, concurrent publication,
cancellation, quota eviction, age expiry, disabled/unavailable storage, and
clearing while an audio handle is live. The headless Edit-menu test exercises
usage, validation, clearing and limit persistence without changing project history.
For a manual check, reopen a saved long session, clear **Edit → Audio Cache…**
during playback, then seek and export. Close and reopen to rebuild from originals.

Windows x64 Release cache probe: a generated five-minute stereo PCM16 WAV
at 48 kHz, SoundFlow warmed up, fresh library per load, same process and
warm OS file cache. Three loads each measured a median 359 ms with retention
disabled and 61 ms on verified hits. The initial cache fill took 826 ms.
These are `DecodeAsync` times, excluding project I/O, UI and effect preparation;
device speed, codec and cold filesystem reads can change the tradeoff.

The scalability tests compare shuffled, overlapping disk clips against a
scalar reference in project order, including silent gaps and backward seeks.
Allocation checks use 2,048 out-of-order disk clips with track processing.
Waveform checks compare adjacent mono/stereo columns to RAM across read
boundaries and source changes. Preparation tests cover reuse and invalidation.

Windows x64 Release microbenchmark, before/after clip scheduling and vectorized
mixing: one track, reverse-ordered contiguous 256-frame clips, one active at a
time, shared RAM stereo source, volume 0.84 and pan 0.25. Tiered compilation
disabled; median of five 6,000-block `RenderPlan.Render` loops after 2,000
warmup blocks. Both versions allocated zero managed bytes in a separate
2,000-block loop. These numbers exclude disk, device and graph preparation.

| Clips | Previous µs/block | Updated µs/block |
|---:|---:|---:|
| 8 | 2.159 | 1.199 |
| 128 | 2.410 | 1.214 |
| 2,048 | 9.335 | 1.261 |
| 10,000 | 30.342 | 1.308 |

Windows x64 development probe (i7-8700, Samsung 870 QVO SATA SSD): generated
48 kHz float stereo, eight offset voices sharing a source, 30 seeks, then
1,200 paced 256-frame fake-device callbacks per duration. Managed data is
live heap after collection; build time includes PCM and peaks, not decoding.

| Source | Cache bytes | Build | Managed | Working set | Seek p95 | Callback p99 |
|---|---:|---:|---:|---:|---:|---:|
| 10 min | 232,319,616 | 0.44 s | 5.32 MiB | 39.6 MiB | 16.1 ms | 0.066 ms |
| 1 hour | 1,393,919,904 | 2.25 s | 5.32 MiB | 43.1 MiB | 16.7 ms | 0.064 ms |
| 4 hours | 5,575,679,376 | 79.41 s | 5.39 MiB | 45.4 MiB | 17.8 ms | 0.124 ms |

No misses were observed in these short runs. They predate the seek-worker
reuse optimization. Repeat on physical devices for 30 minutes under export
load, then run multi-hour playback, sustained capture, disk-full recovery,
and the remaining [platform matrix](DISK_STREAMING_PLAN.md#verification-and-acceptance).

## Track channel layout

`TrackLayoutTests` checks pointer/keyboard selection, exclusive checked state,
selection refresh without writes, track-only visibility, unchanged clip controls,
undo/redo and invalid/no-op history. It verifies rendering with asymmetric stereo
input, centered mono, saved pan restoration, unchanged media/effects, save/reopen,
live playback continuity, recording guards, pending slider/effect cancellation,
plugin cache invalidation and failed-preparation rollback including selector state.
Screenshots cover both themes at normal and 200-pixel inspector widths.
Native AOT package smoke also activates the track selector and undoes its edit.
Physical audio, third-party plugin behavior and other-platform/DPI acceptance remain manual.

## Effect Package acceptance

- Save a focused clip/track's chain, deselect some effects, cancel/save, and verify
  the target's existing structure and dirty state do not change. Save a chain
  containing packages and verify its exported definition is flat, not nested.
- Apply the same package twice after an existing effect. Edit/reorder/remove a
  child in one copy and verify the library/other copy are unchanged. Move the
  whole package by its header. Drag child headers within/between packages and in/
  out of the root chain, including empty/collapsed groups. Check insertion-line
  indentation and target-border highlight, gutter/header-edge outside drops,
  exact one-step history, preserved editor/collapse/individual bypass, and no nesting.
- Toggle group bypass without changing child bypass states or the Modified badge.
  Collapse the group and children, change focus, remove/undo, and reopen a project.
  New/Open resets expansion; collapse creates no history/dirty state.
- Check all package actions: add built-in/plugin, Reset (Cancel/confirm), Save as
  new, Update saved (Cancel/confirm), Ungroup, Remove. Undo/redo whole-group edits.
  Disabled-group ungrouping must remain silent/bypassed in the same order.
- Manage packages: search name/description, New/Edit using the existing controls,
  duplicate, delete, import/export, and separate library undo/redo. Cancel a draft.
  No library operation may rewrite the project's applied configurations.
- Delete/rename a saved definition and reopen a project with its applied copies.
  Confirm embedded settings survive; reset without the library uses the embedded
  baseline. Missing plugins retain their settings/position and report unavailable.
- Compare order-sensitive grouped/ungrouped audio, normalizer prefixes crossing
  package boundaries, delay tails, mono behavior, playback/export parity, sample
  rate history, clipboard/split independence, and no-allocation live processing.
- Corrupt/oversized/unsupported/nested package files must fail without partial
  library updates; failed graph preparation cannot publish project/history changes.
  Verify Windows Native AOT save/load/import/export and package windows; check
  other platforms, DPI, narrow inspectors and native plugin editors manually.

`EffectPackageTests` covers the principal domain, library, DSP, persistence,
interaction, draft/confirmation, playback/history and failure-isolation flows.
`PackageManagerRefinementTests` covers the two-pane action/search geometry,
theme-aware separators/box/note, saved/filter-aware pointer ordering, selection,
cancellation/capture loss/closing, edge scrolling, write-failure rollback/error,
menu order, history, and generous side-panel limits/restoration/keyboard resizing.
It also checks bold Description/Effects headings without a repeated package name,
vertical action centering, the shared note/Close row, conditional error space,
and scrolling long descriptions/effect lists at minimum window size in both themes.
Manually drag package rows in a long filtered list; check the guide/source shading
and edge scrolling, reopen to confirm order, and verify project history is untouched.
`PackageInspectorRefinementTests` adds header checkbox position/collapse behavior,
boxed packages/description strips at narrow/wide widths in both themes, actual
pointer transfers, cancellation/staleness, scope validation, bypass/device/history
safety, failed-transfer preparation, preview cancellation and `.audiopack`/legacy
round trips. New exports should show Audio package (`*.audiopack`) in the picker.
`InspectorPrecisionTests` covers exact entry for every built-in parameter at root
and in packages (clip/track scopes), display-unit conversion, culture, invalid
entry, Enter/blur/Escape, no-op focus, repeated typing, stale edits and one-step
history. It checks package inner-edge divider geometry, header gaps, removed
descriptions and 26-pixel numeric fields in both themes at 200/310/520-pixel widths.
Native smoke also checks equal plugin top/side padding, the bold host Note prefix,
compact footer gap, and exact numeric editing in the detached package editor.
Inspector drag tests verify the hint exactly covers the destination divider for
root and package top/middle/bottom boundaries, empty/collapsed groups and transfers.
`InspectorDividerBehaviorTests` also drops directly on the dividers. Typed-value
tests check finite range clamping on Enter/blur for every built-in parameter,
extreme finite input, unit conversion, cancellation and one-step undo/redo.
`PackageEditorRefinementTests` checks editor/inspector and button color matching,
live theme changes, the effects frame and footer alignment at 400/560/900-pixel
widths, immediate menu selection for every built-in, draft undo/redo/isolation,
empty/refreshed/stale plugin choices, menu Escape, Save/Cancel and validation.
Native AOT smoke adds real plugin-menu insertion and footer history checks.
`DialogThemeAndPluginManagerTests` verifies shared dark/light dialog backgrounds,
live theme changes and unchanged explicit main/editor surfaces. It opens real
About/shortcuts and package/export confirmations as well as sample-rate/export,
plugin/package managers and save-package dialogs. Plugin-manager cases cover
separators, aligned status columns, long names, all availability states, selected
diagnostics, framed-list geometry and reserved location space, no repeated enable
status below the path, footer order, no-selection/empty states, toggle/remove and
preservation of installed files/project metadata at 620/850/1100-pixel widths.

## Automated checks

`AudioDeviceSettingsTests` covers independent persistent input/output preferences,
System default, restart/New/Open/history/rate/export isolation, missing/ambiguous/
reordered devices, refresh and draft cancellation, enumeration/empty-list errors,
recording/busy guards, selected playback/capture routing, output-switch position/
pause semantics, input-only continuity, invalid/oversized settings, atomic write
failure and no hardware access on startup/dialog display. Headless menu/dialog
tests capture both themes. `AudioDeviceIdentityTests` verifies native identity
copying independent of pointer location, padding and display-name changes, plus
legacy name fallback. Native AOT package smoke also applies the actual device
dialog and reloads its settings JSON, using a fake backend that cannot open devices.

`ClipExportTests` checks isolated source-region snapshots, zero-based duration,
clip/track mix and ordered effects, centered mono, bypass, packages/plugins,
clip-only track normalization, exact delay cutoff, independent dynamics/playback,
history/selection safety, safe suggested filenames, captured context targets,
dialog cancellation, stale clips, busy/recording guards and failed-export
destination preservation. `CodecTests` round-trips isolated processed clips in
all five native formats, checking trimmed duration and signal level.

`HelpWindowTests` checks one shortcut per row, separated combined shortcuts,
aligned ASCII hyphens, platform modifier names, wrapping/scrolling and removed
usage notes at 520/720/1000-pixel widths in both themes. About checks verify the
high-resolution logo/name/tagline order and sizing, removed implementation text,
modal Close/Escape and application/window icons. Asset hashes confirm the original
ICO/PNG are embedded unchanged; native smoke opens both help windows under AOT.

`ClipHeaderVisualTests` samples rendered pixels for the darker title band,
separator and upper label placement in both themes/selection states at default
and expanded track heights. It also checks header click/drag selection, unchanged
playhead and single-step movement undo; screenshots are under `ui-artifacts/`.
Over-full-scale cases exercise extreme positive/negative stored samples and loud
live recording peaks in both themes and at different track heights, checking that
title/separator/bottom-border pixels are preserved while body waveforms remain visible.
Stacked-track cases measure equal clear top/bottom gaps in both themes and
selection states at multiple row heights, plus top-edge and bottom-gap hit testing.

```sh
dotnet test AudioNest.sln -c Release --filter "Category!=AudioAllocation"
dotnet test AudioNest.sln -c Release --filter "Category=AudioAllocation" --settings tests/AudioNest.Tests/Allocation.runsettings
```

The suite uses a fake hardware backend for transport and recording tests and
Avalonia Headless for desktop workflows. `NativeCodec` tests exercise actual
SoundFlow WAV decoding/resampling and all five export/import round trips without
starting a playback or capture device.
Test working media is isolated in per-test temporary directories.
Both commands together run the entire suite. Exact allocation budgets run in a
separate testhost to avoid a known background-GC counter bug; the application and
remaining tests retain default GC behavior. See [ALLOCATION_TESTS.md](ALLOCATION_TESTS.md).

```sh
dotnet test AudioNest.sln -c Release --filter "Category!=NativeCodec&Category!=AudioAllocation"
dotnet test AudioNest.sln -c Release --filter "Category=AudioAllocation" --settings tests/AudioNest.Tests/Allocation.runsettings
```

Use the filter only for environments that cannot load native dependencies; it
does **not** verify SoundFlow deployment.

### Cross-platform CI

CI has four explicitly named native platform jobs from one shared matrix:

| Job | Runner | Runtime identifier |
|---|---|---|
| Windows x64 | `windows-latest` | `win-x64` |
| Linux x64 | `ubuntu-latest` | `linux-x64` |
| macOS Intel x64 | `macos-15-intel` | `osx-x64` |
| macOS Apple Silicon ARM64 | `macos-15` | `osx-arm64` |

Each job builds and tests **Debug and Release** as separate steps, rather than
creating more matrix jobs. Failures in one configuration/platform do not suppress
the other configuration/platforms (unless the run is canceled). Windows Native
AOT publication remains a required step in the Windows x64 job, not an unlabeled
fifth platform job. Other platforms' AOT publication is not yet a CI gate.
Windows/Linux ARM64 jobs can be added once those targets have runtime acceptance
coverage; publish commands alone are not evidence of that support.

All platforms build the same pinned PluginUI hosting sources in
`third_party/PluginUI`. The upstream 0.5.0 NuGet DLLs target
x64 and caused misleading `FileNotFoundException` errors on ARM64 even when
present; they must not reappear through package references.

`PluginCompatibilityTests` verifies the actual output DLLs are IL-only PE32/I386
with no 32-bit requirement/preference or native entry point (the AnyCPU CLR
encoding, **not** a native x86 dependency). It also loads both assemblies and
constructs an empty plugin registry, without requiring native plugins or an audio
device. Run these checks independently with:

```powershell
dotnet test tests/AudioNest.Tests -c Release --filter Category=PluginCompatibility
```

The checks run in the functional suite on every platform and as a separate diagnostic
step before each configuration's tests; a focused failure does not suppress those tests.
Each configuration runs complementary `Category!=AudioAllocation` and
`Category=AudioAllocation` partitions. All existing cases run, and either partition
failing fails the job. The physical endurance case explicitly skips unless
selected by `Test-AudioDevice.ps1`. Only the allocation
partition uses `Allocation.runsettings` to disable concurrent/background GC in its
testhost. Both partitions retain normal JIT/tiering settings. Reports are
`tests.trx` (functional) and `allocation-tests.trx` (budgets).

Each job verifies the native host/.NET architecture and retains build, test, and
compatibility logs plus TRX files under `artifacts/ci/<rid>/<configuration>/`,
uploaded as `ci-<rid>` even on failure. Both macOS jobs also retain assembly/native
library inventories, checking `x86_64` on Intel and `arm64` on Apple Silicon.
Inspect native Mach-O libraries with `lipo "$library" -verify_arch arm64` (or
`x86_64`); the input must precede the variable-length architecture list. A failed
check must not stop the inventory before remaining libraries/configurations have
been inspected. Missing native libraries must fail, not silently pass.

The platform check names replace the old runner/configuration and `native-aot`
check names. Update any branch-protection required checks accordingly.

Passing these dependency checks does not certify macOS VST bundle resolution,
ABI calls, audio devices, Cocoa plugin windows, or ARM64 Native AOT distribution.
Cross-builds on Windows cannot replace executing the suite on Apple Silicon.

#### Diagnosing callback allocations

Do not add an allocation allowance, disable a platform, or warm away a failure
before identifying it. All original zero-byte assertions remain. The investigation
and testhost-only counter workaround are documented in
[ALLOCATION_TESTS.md](ALLOCATION_TESTS.md), including upstream sources and limitations.

CI now collects evidence on **any platform** after either Debug or Release tests
fail. A manual workflow run with `audio_allocations` enabled adds Release capture
on all four platform jobs, even on a pass. The corresponding `ci-<rid>` artifact
gains `<configuration>/allocations/` containing:

- A package-free empty/positive-allocation/background-pressure counter probe,
  run with default GC and with concurrent GC disabled. Both exit codes are retained.
- Three fresh-process focused runs, traced focused/unpartitioned full-suite runs,
  and focused nonconcurrent-GC and no-tiering comparisons.
- CSV files for the original handoff, seven fresh handoffs, separate copy/render
  windows, and original/repeated prepared-render batches. Both historically failing
  test methods are included. Environment sidecars identify the **actual testhost**
  runtime, OS, architecture, GC mode, and tiering switches.
- Measurement events in `.nettrace` files for correlation with sampled GC stacks.
  Preparation, assertions, events, formatting, and I/O stay outside byte-count
  windows; sample comparisons remain in place.

For a local focused run (PowerShell example; use the native RID for the host):

```powershell
$env:AUDIONEST_ALLOCATION_DIAGNOSTICS = "$PWD/artifacts/allocation-diagnostics"
dotnet test tests/AudioNest.Tests -c Release -r win-x64 --filter FullyQualifiedName~CreativeEffectsTests.BypassAndLiveGraphHandoffPreserveExpectedAudio
Remove-Item Env:AUDIONEST_ALLOCATION_DIAGNOSTICS
```

Each CSV names its effect and process ID, and records the managed thread ID.
Open the matching testhost `.nettrace` in PerfView or Visual Studio, select
`AudioNest-AudioAllocationDiagnostics` start/stop events for that effect/phase,
and inspect allocation stacks on the same event thread under `AudioTransport`,
`RenderPlan`, or the effect processor. The event markers themselves can allocate
**outside** the byte-count window; do not attribute marker/logging stacks to audio.

Counter deltas are not guaranteed to represent objects: the affected runtime's
background-GC bookkeeping can produce phantom bytes even in spin-only windows.
GC trace events are also **sampled** and can miss small real allocations. A missing
stack or passing rerun is not proof. Keep default-GC evidence separate from the
deterministic budget gate and preserve failed baseline results; diagnostic reruns
never turn the original failure into a pass.

Original icon files are copied into the test output's `test-assets/` directory
for embedded-resource hash checks. Tests must not infer repository paths from a
fixed number of parent directories: RID-specific builds add another output
directory, and custom artifact layouts can change the depth entirely.

Persistence failure tests must not rely on `FileShare.Read` preventing atomic
file replacement: Unix permits renaming over open files. `BlockedFileReplacement`
temporarily substitutes a nonempty directory at the destination, preserving the
original file separately. This forces the final replacement to fail on every
OS, then restores the file for rollback assertions and retry checks. Tests cover
failed move, undo, redo, and pointer-driven reorder without skipping Unix runs.

### Native VST fixtures (Windows x64)

```powershell
.\scripts\Test-NativePlugins.ps1
# To exercise the published application's scan helper:
.\scripts\Test-NativePlugins.ps1 -Scanner .\artifacts\aot\win-x64\AudioNest.Desktop.exe
```

The script checks out the pinned upstream PluginUI test-fixture sources into a
dedicated temporary workspace, publishes real VST 2 and VST 3 native modules,
sets `AUDIONEST_VST_FIXTURES`, and runs the full suite. Without that variable,
three `NativePlugins` tests are explicitly skipped. No plugins are registered
in the user's AudioNest installation.

The tests cover isolated scans including invalid binaries, filtering a MIDI-only
class, actual VST3 latency compensation including the last input sample, native
state/chunk restoration and instance independence, repeated native lifetimes,
and VST2 editor creation/release. The upstream VST2 fixture reports a 32-sample
latency without actually delaying its audio; its test explicitly accounts for
that fixture behavior rather than asserting false alignment.

The script also publishes `tests/AudioNest.PluginSmoke` with Native AOT and runs
real desktop windows: VST2 native-host attachment, VST3 generic parameter UI,
Cancel/Apply, restored settings, processing, and deterministic editor/session
teardown. It also verifies package library import/export, embedded project/plugin
state, grouped controls, the detached package editor and manager, reset, ungroup
and undo. It never opens an audio device. These controlled fixtures are not a
substitute for vendor-plugin acceptance.

Managed/headless tests cover manager persistence/filtering, Plugins menu position
and target guards, inspector availability, clip/track processing order, cache
reuse, normalizer prefixes, mono conversion order, raw pre-plugin headroom,
tail bounds, no-allocation playback, save/open/export/rate history, state
validation, failed-preparation/history isolation, and missing-plugin retention.

### Third-party plugin acceptance

Managed diagnostics tests cover generic guidance for failed scans, preserving
original scanner details, replacing previously embedded presentation guidance,
and avoiding vendor/name/path-based rejection of successful plugins.
The app's plugin manager has no download or browser-launch actions.

- Add a file, a VST3 bundle, a folder and standard folders. Rescan, disable,
  restart, re-enable and remove; confirm no installed files are copied/deleted.
  Inspect failed, missing and wrong-architecture rows, and cancellation.
- Insert multiple independent instances on clips and tracks; open their editors,
  change presets/settings, Apply/Cancel, reorder, bypass, undo/redo, save/reopen.
  Confirm the last applied settings play until Apply and missing plugins retain
  their state through saves. Repeat with nontrivial plugin chunks/resources.
- Check native editor sizing, plugin-requested resize, keyboard focus, high DPI,
  alternate monitors, native close, and repeated open/close on each target OS.
- Compare playback/export using mono/stereo, latency-reporting EQ/limiters and
  reverbs. Check clip-edge/project-end tail limits, rate changes, and long-session
  preparation time/RAM. Live automation/instruments/sidechain routing and 32-bit
  bridging are outside this implementation.

## Manual hardware acceptance

Use disposable test material first:

- Confirm maximized startup with normal OS decorations, and restore the window.
  Start the app with no default audio device: editing should still work; Play or
  Record should show an actionable error without crashing.
- Open Edit → Input/Output Devices… and choose distinct playback/capture devices. Verify
  names, System default, Refresh after connecting/removing hardware, Cancel/Escape,
  Apply, keyboard access and both themes. Do not start capture merely by opening
  the dialog. Check routing through physical speakers/headphones/microphones,
  supported project rates, permission failures, long/duplicate device names and DPI.
  Output changes pause without moving the playhead; input-only changes do not
  interrupt playback. Both selectors default to Stereo. Verify Mono input records
  a single channel and Mono output centers the mix without changing a stereo export.
  Switch output back to Stereo and check that left/right separation returns.
  Change/New/Open projects and restart the app: choices must persist independently.
  Disconnect a saved device: no silent fallback to a different microphone. Reconnect
  and Refresh, or explicitly choose System default. Verify recording/busy guards.
- Import WAV/MP3/AAC/M4A/OGG/FLAC at 44.1/48/96 kHz. Confirm timing, channels, waveform, and
  correct speed/pitch after normalization.
- Play multiple overlapping clips. Pause, resume, seek, restart at end, and stop.
  Check playback/export gain parity with a known reference signal.
- Split a clip twice, remove its middle segment, drag across tracks, undo/redo.
  Confirm the original source is unchanged.
- Click/drag only the ruler to seek, including dragging outside it while captured.
  Clip selection/movement and track-header buttons must not move the playhead.
- Toggle Snap and move/resize clips at different zoom levels, aligning either edge
  to the cursor or starts/ends on any track (including track 1 versus track 3).
  Left Shift must invert the toggle: on → free, off → snap. Right Shift must not.
  Press/release Left Shift during capture, including without further pointer
  movement before release; preview and commit must agree. The snap guide must
  match the actual resized edge. Alt still forces free editing. Undo/redo each
  completed drag in one operation, preserving source bounds and the opposite edge.
- Use toolbar magnifiers at different scroll offsets: preserve the visible
  playhead's screen x, or bring an offscreen playhead into view. Left-Alt wheel
  zoom must instead preserve the time under the mouse. Ordinary wheel scrolling
  navigates without changing zoom.
- Hold left Shift while seeking with the ruler: test nearby boundaries on every
  track with Snap both on and off. Without Left Shift, the ruler must remain free
  regardless of Snap. Right Alt/Shift should not activate these side-specific gestures.
- Drag both clip edges inward/outward, including adjacent/tiny clips. Expansion
  must reveal the original source, stop at source limits/zero time, and keep at
  least one frame. Check preview waveform, undo/redo, and save/open.
- Switch selection/razor tools with toolbar buttons or V/C. Razor clicks and
  right-click splits must use the clicked frame, not the playhead; endpoint clicks
  must not create zero-length clips.
- Exercise Ctrl/Cmd+C/X/V and contextual cut/copy/paste. Confirm copied offsets/
  effects are independent of later edits, each paste has a fresh ID, and paste at
  the playhead still works after cutting the final clip. Try same-rate project
  changes, no-track paste, undo/redo, and saving the pasted result.
- Left-Shift click clips across several tracks, toggle membership, then drag,
  cut/copy/paste, delete, and undo each operation. Relative timing/track spacing
  must survive, including movement against zero time and the first/last track.
  Shift-drag an already-selected clip without removing it from the group; also
  Shift-click it without dragging to remove it, and click again to add it.
- Rename through an existing header's context menu, undo/redo, save/reopen.
  Delete a different, right-clicked track through the same menu and undo it.
  Drag its full-width bottom border to the 164/600 px limits; verify all later headers, clips,
  hit targets, and live recording drafts remain aligned when scrolled.
  The handle must look like the row boundary, not an inset horizontal scrollbar;
  check the vertical-resize cursor and hover/drag highlight in both themes.
- Open Edit → Project sample rate. Test the dropdown's 44.1/48/96 kHz presets,
  custom whole-Hz input (`12345`), Hz/kHz suffixes, invalid/out-of-range values,
  same-rate disabled Apply, and Cancel/Escape without changes.
- Convert populated projects with trims, splits, overlaps, locked/muted clips,
  mono/stereo tracks, effects and normalizers. Clip/source/cursor times and pitch
  must remain stable to sample rounding, with valid one-frame tiny clips.
  Conversion must pause playback and disable project edits/recording until complete.
  Compare new playback/recording/output WAV headers with the chosen rate.
  Undo/redo across conversions and later edits/imports; no missing/mismatched PCM.
  Save/reopen at the new rate and verify source files remain untouched.
- Test missing/changed media and failed decode/analysis during rate conversion:
  the old session must remain playable, with unchanged metadata and undo history.
  Check rate-specific clipboard behavior (paste only at its copied rate), busy menu
  state, physical audio devices' supported rates, OS scaling and native menus.
- Right-click blank track space with/without clipboard content and verify only
  relevant paste/mute actions. Right-click blank header space to add stereo/mono
  tracks; it must not reuse that creation menu on existing track headers.
- Compare stereo and mono with asymmetric and anti-phase test material: mono
  should average channels, stay centered despite legacy saved pan, disable the
  pan slider, show the downmix envelope, and match exports.
  Load a v1 project and confirm stereo defaults without changing the source file;
  save/reopen v3 mono projects, including upgrading older v2 mono projects.
- Resize to 760–1500 px widths and vary height; confirm pinned track headers,
  ruler/clip horizontal alignment, fixed horizontal scrollbar, and inspector hiding.
- Toggle light/dark mode and operate File/Edit/Effects/Tools/Help. On macOS,
  verify native menu export, enabled/check states, and Cmd shortcuts physically.
- Test each track's mute, volume (0 / 1 / 2×), pan slider, and delete button. A
  pointer slider drag should undo in one step, including interrupted capture.
  Keyboard slider steps should work in 5% increments; thumbs should not clip.
  Undo deletion,
  save/open balance, and compare stereo-channel results in playback/export.
- Repeat track mute/solo/volume/pan/rename/delete while playing: position must
  continue and the audio device must not stop/reopen. Slider previews should be
  audible before release; each drag commits one undoable edit. Removing the final
  audio naturally ends playback without rewinding the cursor.
- After clicking track, toolbar, and inspector buttons/checkboxes, press and release
  Space repeatedly. Only playback should toggle, not the focused control. Hold
  Space to check key-repeat suppression; spaces in editable names still work.
- In the inspector, change name/start text and confirm immediate application with
  no Apply button or numeric spinners. Reject empty names/negative/invalid starts
  without mutating the project; verify undo/redo/save/reopen and caret stability.
  Toggle clip-only mute/lock, adjust 5% clip volume/pan, and compare against track
  controls. Lock must block dragging, timeline-start edits, and edge trims; a mixed
  locked/unlocked selected group must not partially move. Undo unlocking/locking.
- Verify clip mute/mix in playback/export, centered mono despite saved clip pan,
  property preservation through clipboard/split, and neutral v1/v2 migration.
  Check global slider live previews, one undo per drag, and switching selection
  during a preview without leaking that mix onto the new selection.
- Use the Effects menu for gain/limiter sections, adjust each independently,
  bypass/remove one, and undo. Check processing order, parameter persistence,
  focus stability, live drag preview, and scrolling at the narrowest inspector
  width. The global section remains permanent. Inspect edge-to-edge 5 px separators
  with distinct contrast in both themes, the "Clip Inspector" title, 26 px text
  fields, fully visible checked/unchecked global checkboxes (automatic theme-safe
  height), and shaded effect headers with arrow/name left and remove right.
  There should be no processing-order caption, section boxes, or
  split/delete/nudge/add-effect/track buttons in the inspector.
- Check expanded-by-default effects and arrow-only collapse/expand on clips and
  tracks, with header/removal always visible. Collapse must not dirty the project,
  affect audio, or create undo entries. Preserve each effect's UI state through
  parameter edits, duplicate-kind reordering, selection changes, removal undo/redo;
  New/Open should reset expansion.
- Drag headers upward/downward with expanded and collapsed bodies. Verify the
  insertion line, source highlight, edge auto-scroll, and one history entry only
  on release. Arrow/remove buttons and sliders must not start a reorder. Cancel
  with Escape, capture loss, outside drop, or switching target/changing the chain.
  Global properties stay fixed. Check 200/280/520 px inspector widths and both themes.
- Compare order-sensitive audio before/after reordering (gain/limiter, normalizer
  prefixes, and delay chains), preserving values/bypass states. Reordering must
  keep live playback/device/position running, affect WAV export consistently, and
  survive save/open. Failed graph preparation must leave old order/history intact;
  queued parameter previews must not edit a moved effect's old/new neighbor.
- Click a clip, header, blank track area, and blank area below tracks. Check
  Clip/Track/empty inspector focus without moving the playhead. Track Inspector
  must hide timeline start, replace lock with solo, synchronize the left header's
  name/mute/solo/volume/pan, and leave clip properties/effects untouched.
- Effects must offer only Add Gain/Compressor/Limiter/Normalizer/Noise Reduction/
  Amplifier/Reverb/Echo/Distortion, without clip/
  track duplicates or toggles. No-focus items must be disabled; each invocation
  appends an independent instance to the focused target. Check typed parameters,
  bypass, removal, history/save/open, mono tracks, and stale-editor/preview safety
  when switching between clip and track.
- Listen to compressor threshold/ratio/attack/release/makeup behavior with transients,
  steady tones, and asymmetric stereo. Check limiter ceiling/release without
  shifting stereo balance. Compare normalizer output to a known sample peak, with
  source trims, preceding effects, overlapping clips, silence, and quiet material.
  These are peak processors, not LUFS or inter-sample true-peak implementations.
- Compare dynamics playback/export at different device buffer sizes; seek/reset
  should restart envelopes, while unchanged effects retain state across live mix
  edits. Normalizer preparation must not run in the callback; test longer/dense
  material for acceptable control-thread preparation time and cached target edits.
- Open v1/v2/v3/v4/v5 projects and verify unchanged sound, neutral defaults, preserved
  legacy gain/clipping, v8 saving, and parameter round trips.
- Verify dark startup and checked Tools → Dark mode, then toggle to light and back
  without dirtying the project. Check dark styling in owned dialogs as well.
- Test Noise Reduction with quiet hiss/hum, voice/music over noise, asymmetric
  stereo, and low-level wanted details. Adjust noise floor/reduction/attack/release,
  compare bypass and 0 dB reduction, and check start/stop/seek/mute/gap behavior.
  This is manual-floor multiband expansion, not a learned-profile/AI denoiser.
- Test Amplifier at negative/zero/positive dB, including +3 dB default. Compare
  playback/export, clipping risk, and adding a subsequent limiter. Verify both new
  effects on clips/tracks, parameter previews/history/removal, save/open, and no-focus
  disabled menu state. Repeat listening checks at 8/44.1/48/192 kHz as available.
- Test Reverb with short transients and sustained audio: change decay/damping/wet mix,
  compare stereo/mono, and listen for decay quality. This is algorithmic, not convolution.
- Test Echo delay/feedback/wet mix, including a single repeat at zero feedback and
  bounded decay at maximum feedback (30 s maximum; the cap can be audible).
- Test Distortion drive/wet output/mix, positive/negative peaks and loud inputs.
  Wet output must not trim dry signal; 0 dB drive still saturates. Compare low-rate/
  high-drive aliasing; this processor does not oversample or model an amp/cabinet.
- Check all three at 0% wet (transparent), bypass, clip/track insertion, independent
  instances, one-undo-per-drag, removal, save/open, and playback/export agreement.
  Echo/reverb clip tails stop at clip edges; track tails ring into gaps but stop at
  project end. No automatic duration extension or seek pre-roll. Check trim, mute/
  solo, seek/stop/restart, live unrelated edits (state retained), effect changes (fresh
  state), and a normalizer after delays with overlapping/gapped/distant clips.
- Drag the inspector divider to both limits, shrink/restore the window, and
  verify remembered width and timeline/ruler alignment. Change clip selection and
  confirm status text and inspector metadata/effect rows follow the selection.
- Resize the meter section independently, inspect consistent toolbar button sizes,
  adjacent skip buttons, grouped menu separators, and the softer light-mode canvas.
  The default meter section should be 300 px wide, with 10 px-tall meter bars
  separated by a visible gap in both light and dark modes.
- Confirm separate Play and Pause buttons, skip-to-start/end, and live status-bar
  microsecond time/exact frame count while playing and seeking.
- Apply gain/limiter to one segment and its parent track. Check mute and solo.
- Grant microphone permission. On a stereo track, record a stereo input with
  distinct left and right signals. Stop, listen, save, close, reopen, and export.
  Verify channel separation and confirm recording has no monitoring feedback.
  Watch the draft waveform grow before Stop; stopping replaces the draft with
  exactly one imported clip, without retaining a duplicate.
- Open File → Export…; choose destination with Browse or type it, change formats,
  cancel, and confirm overwrites. Listen to WAV/MP3/AAC/OGG/FLAC outputs in an
  independent player; check duration (allow lossy encoder padding), pitch, and channels.
- Right-click a trimmed timeline clip → Export clip…. Verify the suggested clip
  name, MP3 default, other formats, Cancel/overwrite, and that a grouped selection
  still exports only the clicked clip. Include clip/track effects, packages/plugins,
  volume/balance and mono layout. There must be no timeline-leading silence or
  neighboring audio; length is the trimmed clip length, with tails cut at its end.
  Muted clips/tracks and other soloed tracks must not silence this explicit export.
  Track dynamics/normalization use this clip alone, starting fresh. Confirm unchanged
  source media, project/history, selection and ongoing playback.
- Watch both toolbar meters with actual devices: timeline output should respond
  to playing clips (including mute/gain), and the mic meter should respond only
  during recording. Startup must not request microphone access. Check silence,
  meter decay, clipping-range peaks, stopping, and restarting.
- Deny microphone permission or unplug an input device and check error handling.
  Capture-device disconnect/dropout recovery is not yet implemented.
- Record past ten minutes, stop, and verify that the entire take imports as one
  undoable clip. If import fails, verify the WAV remains in the working-media directory.
- Save, move both project and `.media` folder, remove the original import source,
  reopen, and export. Verify Save As does not alter the old project.
- Close a clean project; close a dirty one and test both discard and keep editing.
  The compact unsaved-changes dialog should center its message and button group
  horizontally/vertically without clipping, in either theme and at OS scaling levels.
- Run a native AOT publish on each intended target and repeat import/play/record/
  save/open/export. UI startup alone does not validate native audio deployment.

Local verification covers Windows x64 build, tests, native AOT compilation, and
native startup/clean shutdown. Physical audio I/O, macOS/Linux execution, and
real-time endurance acceptance still require the target machines.
