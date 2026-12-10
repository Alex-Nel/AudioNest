# Reading the code

Start with this map, then use [ARCHITECTURE.md](ARCHITECTURE.md) for the detailed
invariants and [TESTING.md](TESTING.md) for verification.

## Module map

All paths below are relative to `src/`.

| Module | Responsibility | Good starting points |
| --- | --- | --- |
| `AudioNest.Domain` | Immutable project metadata and validation. No devices, sample arrays or UI objects. | `AudioProject.cs`, `AudioTrack.cs`, `AudioClip.cs`, `EffectSpec.cs`, `EffectPackages.cs` |
| `AudioNest.Application` | Pure edits, grouped selection operations, frame-based snapping and bounded history. | `ProjectEdits.cs`, `ProjectSession.cs`, `ClipTrimming.cs`, `ClipSnapping.cs`, `ProjectSampleRate.cs` |
| `AudioNest.Hardware` | Framework-free device/codec contracts and callback-to-UI meter/preview handoffs. | `AudioContracts.cs`, `AudioPeakMeter.cs`, `RecordingPreview.cs` |
| `AudioNest.Hardware.SoundFlow` | SoundFlow/MiniAudio devices and codec adaptation. Native types stop at this boundary. | `SoundFlowBackend.cs`, `.Codecs.cs`, `.Sessions.cs`, `AacFileEncoder.cs` |
| `AudioNest.Audio` | Shared decoded PCM, prepared DSP graphs, transport and offline export. | `AudioLibrary.cs`, `RenderPlan.cs`, `RenderPlan.Preparation.cs`, `AudioTransport.cs`, `Effects/` |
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
- **`.Timeline.cs`**: selection, geometry, zoom, clipboard, move/split/trim.
- **`.Mixing.cs`**: clip/track names, mix previews, mute/solo and channel layout.
- **`.Effects.cs`**: effect/package/plugin commands, expected-description guards
  and prepared-plan caching.
- **`.Playback.cs`**: transport buttons, recording lifetime and UI meter/clock polling.
- **`.Devices.cs`**: detached audio-device options and app-level settings publication;
  `AudioDeviceOptionsViewModel` and `AudioDevicesWindow` own the draft/dialog.
- **`.Files.cs`**: project/media I/O, sample-rate conversion and prepared undo/redo.
  Clip export uses `AudioNest.Application/ClipExport.cs` to build a detached
  single-clip project before using the same processing/encoding path as mixdown.

These are organization boundaries, not new runtime objects. Shared fields and
initialization stay in the core file; method moves do not introduce extra state,
events or dependency injection.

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
3. `MainViewModel.Edit` validates and prepares audio before calling
   `ProjectSession.Apply`. A preparation failure cannot publish the new history entry.
4. `OnProjectChanged` reconciles selection/headers, publishes the matching plan
   and refreshes bindings. Mixing/effect edits can retain playback; structural
   edits use the stopped path.
5. `AudioTransport` reads the plan at a callback boundary. `RenderPlan` mixes
   source regions through clip and track chains using preallocated scratch buffers.

## Important things not to accidentally simplify

- **Frames versus samples:** a stereo frame contains two interleaved samples.
  Project times are frames; codec/device buffers are samples.
- **Metadata versus audio:** split/history snapshots share source media and PCM.
  Moving, trimming or changing Mono/Stereo does not rewrite a source file.
- **Preparation versus rendering:** file access, plugin loading, allocations and
  normalization scans happen outside the live callback. `RenderPlan.Preparation.cs`
  contains those scans; `RenderPlan.cs` contains callback work and state handoff.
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
