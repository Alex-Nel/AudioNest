# Reading the code

Start with this map, then use [ARCHITECTURE.md](ARCHITECTURE.md) for the detailed
invariants and [TESTING.md](TESTING.md) for verification.

## Module map

All paths below are relative to `src/`.

| Module | Responsibility | Good starting points |
| --- | --- | --- |
| `AudioNest.Domain` | Immutable project metadata and validation. No devices, sample arrays or UI objects. | `AudioProject.cs`, `AudioTrack.cs`, `AudioClip.cs`, `EffectSpec.cs`, `EffectPackages.cs` |
| `AudioNest.Application` | Pure edits, snapping, bounded history and coordination of audio publication. | `ProjectEdits.cs`, `ProjectSession.cs`, `ProjectAudioSession.cs`, `ClipTrimming.cs`, `ClipSnapping.cs`, `ProjectSampleRate.cs` |
| `AudioNest.Hardware` | Framework-free device/codec contracts and callback-to-UI meter/preview handoffs. | `AudioContracts.cs`, `AudioPeakMeter.cs`, `RecordingPreview.cs` |
| `AudioNest.Hardware.SoundFlow` | SoundFlow/MiniAudio devices and codec adaptation. Native types stop at this boundary. | `SoundFlowBackend.cs`, `.Codecs.cs`, `.Sessions.cs`, `AacFileEncoder.cs` |
| `AudioNest.Audio` | Session audio API, media, playback and recording, DSP and export. | `Engine/AudioEngine.cs`, `Media/`, `Waveforms/`, `Rendering/`, `Transport/`, `Recording/`, `Devices/`, `Effects/`, `Export/` |
| `AudioNest.Plugins` | Local registrations, native instance lifetimes and offline plugin preparation. | `PluginRegistry.cs`, `PluginSession.cs`, `PluginAudioRenderer.cs`, `PluginRenderCache.cs` |
| `AudioNest.Persistence` | Portable project/media storage, the independent effect-package library, and application audio-device preferences. | `JsonProjectStore.cs`, `EffectPackageLibrary.cs`, `AudioDeviceSettingsStore.cs` |
| `AudioNest.Desktop` | Avalonia composition, presentation state, commands, dialogs and pointer gestures. | `Program.cs`, `App.axaml.cs`, `MainViewModel.cs`, `MainWindow.axaml` |

Small cohesive helpers remain together rather than adding a service/interface for
every method. DSP families likewise stay grouped where they share an algorithm or
lifecycle. Comments explain units, ownership, ordering and non-obvious decisions,
not each assignment.

## Desktop file organization

`MainViewModel` is one UI-thread-owned coordinator, organized into partial files:

- **`MainViewModel.cs`**: dependencies, construction, bound state, notifications,
  project reconciliation and the guarded `Edit` entry point.
- **`.Jobs.cs`**: busy state, cancellation and progress sampled on the UI tick.
  Jobs retain their cancellation source until their workers have returned.
- **`ApplicationPaths.cs`**: workspace-relative locations used by `DesktopAudio`,
  settings, catalogs, drafts and startup recovery.
- **`TimelineIndex.cs`**: track/clip positions refreshed on immutable track-array
  replacement, before notifying headers, the timeline or the inspector.
- **`.Timeline.cs`**: selection, geometry, zoom, clipboard commands, move/split/trim.
  `AudioNest.Application/ProjectClipboard.cs` retains sources and builds one paste edit.
- **`.Mixing.cs`**: clip/track names, mix previews, mute/solo and channel layout.
- **`.Effects.cs`**: effect/package/plugin commands, expected-description guards
  and isolated draft editors.
- **`.Playback.cs`**: transport buttons, recording commands and UI meter/clock/progress polling.
- **`.Devices.cs`**: detached audio-device options and app-level settings publication;
  `AudioDeviceOptionsViewModel` and `AudioDevicesWindow` own the draft/dialog.
- **`.Files.cs`**: project/media commands, workspace copies, and save/open UI state.
  Clip export uses `AudioNest.Application/ClipExport.cs` to build a detached
  single-clip project before using the same processing/encoding path as mixdown.

`App.axaml.cs` and `DesktopAudio.cs` compose one `IAudioEngine` per editor.
Drafts share the backend and plugin registry with the main window, but own
independent transport, capture, media and plugin render caches.

`MainWindow.axaml.cs` wires the window lifetime, controls and subscriptions.
Its **`.Timeline.cs`** owns layout/scroll synchronization and zoom anchors;
**`.Input.cs`** routes shortcuts; **`.Dialogs.cs`** gathers file/confirmation
choices. Existing **`.Menus.cs`** and **`.Packages.cs`** own their respective menus
and package dialogs.

Other presentation entry points:

- `TimelineControl.cs` draws clips/waveforms; `.Gestures.cs` owns hit testing,
  capture and one-edit-per-drag behavior. `TimelineRulerControl` alone owns
  pointer seeking, while `PlayheadControl` draws the frequently updated overlay.
- `ClipInspectorViewModel` matches existing effect editors before reconciling
  collections, keeping focus and expansion state stable across edits.
- `ClipEffectEditorViewModel` owns scope and preview/commit/cancel behavior.
  `SingleParameterEffectEditorViewModel` and `EffectParameterViewModel` handle
  numeric mappings; `BuiltInEffectEditors.cs` declares ranges and units.
  `PluginEffectEditorViewModel` guards native state application.
  `ClipEffectEditorFactory` is the explicit AOT-safe registration list.
- XAML owns styles and visual structure. Code-behind owns pointer capture,
  native window attachment and platform interactions, not persisted metadata.

## Follow an edit

1. A menu, inspector field or pointer release calls the view model.
2. `ProjectEdits` (or an effect-chain transformation) produces immutable metadata.
   Move/trim previews reuse the same calculations without publishing history.
3. `MainViewModel.Edit` delegates to `ProjectAudioSession.Edit` or `EditAsync`. `ProjectSession.Apply`
   validates the target and calls the coordinator before mutating history.
4. `ProjectAudioSession` publishes the matching plan, cursor and staged media.
   After commit, `OnProjectChanged` reconciles selection/headers and bindings.
   Saving notifies observers without rebuilding playback.
   Mixing/effect previews publish a temporary graph without changing history.
   `ProjectAudioSession.Files.cs` handles loading, copying imports and saving.
5. `AudioTransport` reads one plan at a callback boundary. `RenderPlan` owns
   processor continuity; `AudioMixer` mixes source blocks through clip and track chains.

## Important things not to accidentally simplify

- **Frames versus samples:** a stereo frame contains two interleaved samples.
  Project times are frames; codec/device buffers are samples.
- **Metadata versus audio:** split/history snapshots share source media and PCM.
  Moving, trimming or changing Mono/Stereo does not rewrite a source file.
- **Preparation versus rendering:** file access, plugin loading, allocations and
   normalization scans happen outside the live callback. `Engine/PlanPreparation.cs`
   snapshots worker inputs. `PluginBakeScheduler.cs` owns native threading. In `Rendering/`,
   `RenderPlanBuilder.cs` compiles `PreparedGraph.cs` using `NormalizationAnalyzer.cs`.
   `ClipSchedule.cs` indexes interval queries for playback, analysis and export.
   `PreparationCost.cs` predicts which edits require worker-side scans or plugin bakes.
   `RenderPlan.cs` manages source reservations, rendering and state handoff.
- **Media ownership:** `Media/StreamingDecoder.cs` feeds `AudioStorage.cs`.
  Use `using var batch = await library.StageAsync(...)` and pass `batch.Buffers`
  to preparation and publication. Never release borrowed buffers individually.
  `Media/AudioCache.cs` verifies, publishes and evicts reusable decoded media.
  `AudioCacheWindow.axaml` manages its app-wide budget and manual cleanup.
  `DiskPcm.cs` performs exact positional I/O; `Transport/ReadAhead.cs` supplies
  resident pages to playback. `Waveforms/DiskWaveform.cs` handles asynchronous
  display queries. Dispose staged buffers and detached plans; publication
  transfers a plan to the transport. `TakeWriter.cs` drains capture separately.
- **WAV:** `Hardware/WaveHeader.cs` selects RIFF or RF64 for `WaveExporter`
  and `TakeWriter`. `ExtendedWaveDecoder.cs` reads RF64 and BW64 through
  the usual sequential decoder interface. `TakeRecovery.cs` repairs marked takes.
- **Compressed audio:** `SoundFlowBackend.Codecs.cs` counts complete frames;
  `CodecFile.cs` preserves callback I/O failures. `FlacStreamInfo.cs` reads
  and finalizes native FLAC metadata. `FlacLimits.cs` shares the export limit
  between the mixdown preflight and the streaming encoder.
- **Identity versus value:** unchanged effect record references enable editor
  reuse and DSP envelope/delay transfer. Equivalent-looking new records are not
  automatically the same live instance.
- **Preview versus commit:** sliders can update the playing graph many times,
  but commit once on release. Cancellation and stale-target guards are intentional.
- **Staging versus publication:** project opening, rate changes, cache preparation
  and atomic file replacement protect the previous usable state from failures.
- **Catalog versus project:** installed plugin paths and saved package libraries
  are local data. Applied projects retain independent effect settings/snapshots.

## Tests, scripts and resources

`tests/AudioNest.Tests` groups tests by behavior. `TestSupport.cs` supplies
deterministic PCM and fake devices; headless UI tests cover selection, gestures,
layout and history without opening physical audio hardware.

`tests/AudioNest.PluginSmoke` complements those tests with real native plugin
fixtures, windows and Native AOT integration. `scripts/Test-NativePlugins.ps1`
builds pinned fixtures in its workspace and restores environment overrides after
the run. Other-platform, vendor-plugin and physical-device acceptance is manual.

`icons/` contains source artwork linked into Avalonia resources and the Windows
executable. `artifacts/`, `bin/` and `obj/` are build outputs, not source modules;
regenerate them rather than editing generated code.
