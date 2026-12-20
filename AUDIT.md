# AudioNest implementation audit

## 2026-12-20 — Review of the eight production modules

The project references remain acyclic. Domain and Hardware have no project
dependencies. Desktop composes the adapters, and each editor owns its engine.
The review kept these boundaries and the existing project format.

| Module | Review and outcome |
| --- | --- |
| Domain | Checked immutable snapshots, identity checks, source bounds and package validation. Structural changes still trigger full validation. |
| Application | Save and Save As now check current, undo, redo and clipboard sources with the same destination rules as export. A rejected save leaves the project path and saved state unchanged. |
| Persistence | Direct JSON saves check source paths and portable media names before creating the media folder. A target absent at preflight cannot be replaced if it appears during staging. |
| Hardware | Checked format contracts, independent capture and output preferences, bounded recording previews, meters and disk-space checks. |
| Hardware.SoundFlow | Checked codec ownership, recording recovery and device lifetimes. Playback now attempts to release both the callback source and device even when setup, stop or detachment fails. |
| Audio | A live edit arriving before the next callback can no longer undo a reprocess reset. Waveform reduction and cache reopening forward cancellation into disk reads. |
| Plugins | Reviewed deferred cache keys, checkpoint ownership, native worker teardown and RNNoise. Worker cleanup still waits for all instances before releasing shared VST3 modules. |
| Desktop | File shortcuts consume the event before opening a dialog. File actions share a guard across entry points. Overview and recording peaks now stay aligned to the clip when scrolling by an odd number of pixels. |

Regression tests reproduced source replacement, lost live resets, late shortcut
handling and a one-pixel waveform shift before the fixes. The optional all-rules
analyzer run included third-party warnings; its diagnostic settings were confined
to that invocation. Normal builds kept the repository's warning policy.

### Verification

- Release and Debug each passed 823 functional tests and 33 isolated allocation
  tests. The physical-device endurance test was skipped in both configurations.
  Debug used the published Windows x64 Native AOT scanner. Codec round trips
  used the standard workload; the separate multi-gigabyte stress run was not repeated.
- All four audio-health workloads passed. The 60-second simulation recorded
  zero retries, and the measured 100,000-clip sparse render allocated zero bytes.
- Windows x64 Native AOT publication succeeded. Native smoke opened each VST2
  and VST3 fixture editor six times with no earlier instances retained. Parallel
  disk renders matched serial output. RNNoise, packages, diagnostics and device
  settings also passed.
- In the published app, Import Audio, Open Project and Save As each showed one
  visible Windows picker and returned control after cancellation, twice each.
  This short check cannot rule out intermittent OS dialog issues. Physical
  device failures, vendor-specific plugins and other operating systems still
  need acceptance testing.

## 2026-12-17 — Avalonia 12

- Upgraded desktop, Fluent and headless packages from 11.3.23 to 12.2.2.
  Kept the existing Fluent styling and updated focus events, clipboard text,
  native menu toggles and text box placeholders.
- Migrated the test host to xUnit v3 with the Visual Studio adapter. Screenshot
  tests select PNG explicitly. Runner cancellation guidance (xUnit1051) stays
  at suggestion level so the migration preserves existing test token behavior.
- Compared 93 Windows headless captures against the earlier release. All
  retained their dimensions. Exercised Open Project and Import Audio twice each
  in the Windows Native AOT app; continue monitoring for intermittent hangs.

## 2026-12-17 — Inspector placement

Right-click the **Clip Inspector** or **Track Inspector** header to move the
inspector to the opposite side of the tracks and timeline. The panel keeps
its width and defaults to the right in a new window. The header has no hover
tooltip.

## 2026-12-15 — Disk-backed audio

- Added byte-budgeted PCM storage, exact independent offline reads, read-ahead
  playback and asynchronous waveform detail. Imports, clock variants and
  processed plugin media use the same storage policy. Project saves continue
  to copy the original media.
- Staged long edits, history and previews, added Esc cancellation, and moved
  recording writes off the capture callback. Clipboard, jobs and published
  plans hold independent leases across graph and project replacements.
- [Streaming tests and measurements](docs/TESTING.md#disk-streaming) include
  a 601-second take, eight-voice SSD probe, five codec comparisons, delayed
  and failed reads, and native plugin disk bakes. Removed the ten-minute
  import cap and recording countdown. Disk-space and RIFF checks remain;
  sustained hardware and platform checks are still pending.

## 2026-12-10 — Matching device-dialog section and note spacing

- Increased the input-selector-to-output-label gap to 26 logical pixels and
  matched it between the output selector and explanatory text. Prefixed that
  otherwise unchanged text with "Note: ".
- Both light/dark dialog tests pass, checking both gaps and the note prefix.
  Native AOT publishing was not repeated for this presentation-only adjustment.

## 2026-12-10 — Audio device section spacing

- Added 12 logical pixels above the playback-device label, increasing the
  input-selector-to-output-label gap from 10 to 22 pixels without changing controls
  or device behavior. Preserved the user's revised explanatory text.
- Both dark/light dialog tests pass, including a new section-gap assertion.
  Native AOT publishing was not repeated for this spacing-only adjustment.

## 2026-12-10 — Application-level recording and playback device selection

- Added Edit → Audio devices… to shared in-window/native menus, with independent
  input/output selectors, System default, Refresh, Cancel and Apply. The owned
  themed dialog edits a draft, retains unavailable choices, validates refreshed
  availability and is guarded while busy/recording.
- Saved preferences outside project metadata in local
  `AudioNest/Settings/audio-devices.json`, using versioned source-generated JSON
  and flushed temporary-file replacement. Invalid files report errors and remain
  untouched; write failure cannot change current settings or pause playback.
- Replaced SoundFlow's enumeration-index selection with backend-qualified copied
  native device identities. Known backend members are decoded without pointer/
  padding dependence; legacy backends fall back to exact names and reject
  ambiguity. Explicit missing choices fail rather than redirecting capture.
- Playback and recording use the saved output/input. Output changes quiesce and
  release the previous stream while retaining the playhead; Play opens the new
  device. Input-only/no-op changes retain playback. Startup/dialog enumeration
  never starts capture/playback; recording remains mono without monitoring.
- New/Open/rate/history/export do not alter preferences or include them in project
  files. No source-media, schema or dependency changes. Added persistence,
  transport/routing, invalid/missing/reordered/ambiguous devices, UI/draft/guards,
  failure-isolation and native identity regressions, plus Native AOT dialog/JSON
  smoke coverage with synthetic devices. Updated current usage/architecture/testing.
- Verification: **564 passed, 0 failed, 0 skipped** in the full Release suite
  with native VST fixtures (25 new cases), with no build warnings/errors. The
  published desktop AOT scan helper also passes all three native plugin tests.
- Windows x64 desktop and plugin-smoke Native AOT publication pass using the
  machine's now-installed .NET SDK 10.0.405, without suppressing security checks.
  Native smoke verifies the real device dialog, selectors, saved JSON and project
  independence alongside native plugin/package flows. The combined verification
  script reached its tool time limit during AOT generation; publication and smoke
  execution completed successfully as separate commands with a longer timeout.
- Inspected light/dark device-window captures. Changed-code solution/standalone
  smoke formatting and diff whitespace checks pass. Published desktop startup
  from an unrelated working directory and normal close pass with exit code 0.
- No physical audio capture/playback was started. Physical device routing,
  hot-unplug behavior, vendor/OS permissions, non-Windows and DPI acceptance remain
  manual. No changes to `TODO.txt`, commits or pushes.

## 2026-12-10 — Individual timeline clip export

- Added **Export clip…** to timeline clip context menus, using the captured clip
  identity rather than later selection or group membership. The existing export
  dialog retains all five formats, overwrite confirmation and MP3 default, with a
  filesystem-safe suggestion based on the clip name.
- Added a detached single-clip export snapshot: preserve source trim and clip/
  track volume, balance, layout and ordered effects/packages/plugin settings;
  remove neighboring clips and leading timeline silence. Explicit clip export
  ignores clip/track mute and solo without changing those project properties.
- Reused the normal plugin preparation and atomic encoding pipeline with private
  processor state. Track dynamics/normalization analyze only the exported clip.
  Output lasts exactly its trimmed length, retaining the existing boundary cutoff
  for effect tails (lossy formats may add encoder padding).
- Busy/recording and stale-target guards apply before the dialog and rendering.
  Export never replaces project/history/selection or playback's prepared graph.
  No source audio, dependencies or project-format changes.
- Added snapshot, effects/mixing/mono, bypass, normalization, packages/plugins,
  independent dynamics/playback, delay-boundary, context/dialog/export/cancel,
  stale/busy/recording, filename and failed-export preservation regressions, plus
  processed clip round trips for every native output format. Updated current
  README, architecture, code guide, feature status and acceptance documentation.
- Final full native-enabled Release suite: **539 passed, 0 failed, 0 skipped**,
  including actual VST fixtures and native codec round trips. Changed-code
  formatting verification and `git diff --check` pass.
- Native AOT smoke publication was blocked by NU1903 for the
  SDK-provided `Microsoft.DotNet.ILCompiler` 10.0.12
  (`GHSA-p3jp-9v83-76w9`); security auditing was not disabled and dependencies
  were not changed. Full-solution formatting also reports pre-existing CRLF/LF
  mismatches in untouched files; formatting verification is scoped to changed code.
- No physical playback/capture, commits or pushes. Other-platform, vendor-plugin,
  OS picker and listening acceptance remain manual.

## 2026-11-16 — MVP foundation

- Read the supplied `AudioNest Technical Doc.txt`; repository was empty and clean.
- Preserve the four architectural layers: hardware abstraction, audio engine,
  project/domain, and Avalonia presentation. Split adapters/services into separate
  assemblies so external frameworks cannot leak into domain types.
- Target C# / .NET 10 (installed LTS SDK). Use Avalonia 11.3.23 and SoundFlow 1.4.2.
- SoundFlow uses MiniAudio for cross-platform hardware and decoding. Its upstream
  maintainer reports a hiatus through February 2027; isolate it behind interfaces.
- MVP scope: multitrack waveforms, non-destructive split/delete/move, undo/redo,
  playback/seek, microphone capture, portable project persistence, basic gain and
  hard limiting, and WAV mixdown.
- Advanced DSP, independent pitch/tempo, VST hosting, and recording-time effects
  are extension work, not represented as working features.
- Use source-generated JSON and explicit DI registration to avoid introducing
  reflection requirements in AudioNest code. Native AOT remains a verification
  target, not a guarantee about third-party libraries.

Further implementation and verification entries are appended below.

### Core modules

- Added solution/build configuration, central package versions, SDK selection,
  editor settings, and build-output ignores.
- Added immutable project/asset/track/clip/effect records with project-frame timing,
  bounds/reference/version validation, pure editing operations, and bounded
  metadata-only undo/redo (200 edits).
- Added backend-neutral device/PCM/callback contracts and a lazy SoundFlow adapter
  for decoding, playback, device enumeration, and WAV recording.
- Added shared decoded buffers, cached min/max waveform peaks, prepared multitrack
  render plans, ordered clip/track gain and hard-limiter processing, mute/solo,
  a frame-driven transport, and streaming atomic PCM16 WAV export.
- Added source-generated, versioned JSON persistence. Saves copy content-addressed
  original media into a sibling `.media` directory before replacing metadata;
  loads reject unsupported versions, invalid references, escaping paths, and
  missing media. Move the project file and its media directory together.
- MVP tradeoffs: decoded audio lives in RAM, individual imports are limited to ten
  minutes, effects are stateless, and the render loop is deliberately simple.
  SoundFlow's stock recorder performs encoding in its callback; a bounded
  capture-to-worker queue is required before claiming hard real-time recording.

### Desktop integration

- Added an explicitly registered DI composition root, dark Avalonia shell,
  transport/import/project/export controls, keyboard editing shortcuts, clip/track
  gain and limiter controls, track mute/solo, and undo/redo.
- Added waveform timeline selection, playhead seeking, zoom, drag-to-move across
  tracks, and keyboard-accessible clip nudging. A separate playhead overlay polls
  the engine clock; clock ticks do not rebuild waveform geometry.
- Added mono default-microphone recording (no live monitoring), stop/finalize/import,
  UI busy/recording guards, user-visible operation errors, staged project loading,
  and unsaved-change confirmation before new/open/close.
- Imports are copied to application-local working media; project saves additionally
  copy them into portable project media. Working media is intentionally retained
  after closing/crashes, pending a future recovery/cleanup workflow.
- Initial Release build succeeded. Suppressed only Avalonia AVLN3001 because
  MainWindow is deliberately constructor-injected, not runtime-XAML-activated.
  Follow-up checks and tests are recorded below.

### Extension seams and automated coverage

- Replaced sample-by-sample effect dispatch with prepared block processors and
  `IAudioProcessor` / `IAudioEffectFactory` contracts. Scratch buffers are allocated
  during graph preparation, not during rendering. Seek/stop resets DSP state.
  Advanced effects still need tail/latency handling before being exposed.
- Added domain/history, mixing/effects, waveform, transport, export/cancellation,
  portable persistence/path validation, native SoundFlow decode/resampling, and
  Avalonia headless workflow tests. The initial suite passed all 22 cases.
- Tests use fake devices; no microphone was captured and no sound was played
  through the user's hardware. Native decode was exercised with generated WAV.
- Added an injectable working-media directory so tests do not leave fake recordings
  in the application's normal media cache.
- Started a Windows Native AOT publish check; its result is recorded below.

### Native smoke-test correction

- Windows x64 Native AOT compilation succeeded without build warnings.
- Launching the native executable exposed a window-close reentrancy bug: a clean
  project's completed confirmation task tried to close from inside its own Closing
  callback. Deferred confirmation/shutdown onto the UI dispatcher and added a
  headless assertion that the clean window actually closes.
- Added a managed-allocation regression test for the prepared block render path.
  Native publishing and smoke testing are repeated after these corrections.

### Documentation and CI

- Added README with run/build/test/publish commands, keyboard workflows, portable
  project instructions, source-media safety, and explicit MVP limitations.
- Added architecture/dependency/threading/extension guidance, a requirement-by-
  requirement roadmap, and manual hardware/platform acceptance instructions.
- Added Windows/Linux/macOS build/test CI and a Windows Native AOT publish job.
  These definitions have not yet run on GitHub; non-Windows support is a target,
  not a claim of local execution.
- Documented import/recording length limits, retained working media, stateless
  built-in effects, default-device-only UI, and deferred VST/advanced DSP features.
- Final review added null-entry validation for malformed project data and applied
  the whitespace adjustments reported by `dotnet format --verify-no-changes`.
- Enabled real Skia rendering in the headless desktop test and added a captured-
  frame assertion, rather than relying only on view-model and window construction.

### Final verification

- `dotnet test AudioNest.sln --configuration Release`: **23 passed, 0 failed,
  0 skipped**, including the native codec test and Skia-rendered desktop workflow.
  Release compilation completed without warnings or errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed. All project source files are new/untracked in the
  initially empty repository; no commits were created and no user work was removed.
- Repeated `dotnet publish src/AudioNest.Desktop/AudioNest.Desktop.csproj
  --configuration Release --runtime win-x64 -p:PublishAot=true
  --output artifacts/aot/win-x64` against the final code: succeeded without
  warnings. Generated build/publish artifacts are ignored by Git.
- Started the final native executable, waited for UI input-idle, requested normal
  window close, and observed **exit code 0**. The smoke-test process was closed.
- Not verified locally: physical microphone/speaker I/O, unplug/dropout handling,
  macOS/Linux execution, non-Windows AOT, long-session stress, or advanced features
  explicitly deferred in `docs/ROADMAP.md`. No physical capture/playback was started.

## 2026-11-16 — UI TODO implementation

- Read all nine items in root `TODO.txt`. Preserve the pre-existing user change to
  `.gitignore`; do not modify the TODO source document.
- Add neutral light/dark presentation, sharper corners, responsive/pinned timeline
  layout, shared in-window/native menus, explicit transport controls, per-track
  controls, magnetic snapping, ruler-only cursor gestures, and a compact clock bar.
- Added undoable track deletion and persisted stereo balance (`Pan`, default zero,
  additive/backward-compatible with version-1 projects). Rendering/export applies
  balance after track effects, preserving unity gain at the center.
- Added frame-based clip-start/clip-end snapping to the playhead and other clips.
  Snapping remains a presentation preference, not persisted project metadata.
- Added explicit play/pause/start/end transport actions, microsecond display plus
  exact frame count, viewport-based sizing, and stable per-track presentation state.
- Cursor seeking now permits silent timeline space for placing future imports/
  recordings; seeking past the end during playback pauses there instead of restarting.
- Replaced the green/dark shell with neutral light resources and optional dark
  resources; common button corners are now 2 px.
- Split clip canvas, pinned time ruler, real track-header controls, and playhead
  overlay. Shared row metrics and viewport sizing replace fixed minimum widths.
  A fixed horizontal scrollbar keeps long sessions navigable at any vertical offset.
- Added clip-edge snap previews/guides with an 8-pixel zoom-independent tolerance
  and Alt bypass. Only ruler pointer gestures seek; clip/header clicks do not.
- Added File/Edit/Effects/Tools/Help from shared commands, with macOS native menu
  export and in-window fallback, plus help dialogs and live enabled/check states.
- Added pointer-driven headless tests for ruler scrubbing and clip dragging,
  actual track-button interaction, deletion/undo/save/open, theme/menu state,
  resizing/scroll alignment, snap preferences/bypass, transport/status precision,
  pure snap selection, and stereo-balance rendering.
- The first Release build of the redesigned UI completed with zero warnings/errors.
- All 34 initial regression cases passed. Inspected light/dark Skia captures,
  corrected a horizontally scrolled empty-state label, and added populated editor
  captures plus further actual snap/Alt-drag and pinned vertical-layout checks.
- Updated README, architecture, and testing guidance for menus, themes, controls,
  snapping, ruler-only seeking, stereo-balance semantics, and responsive layout.
- Final populated light/dark review corrected selected-header style precedence and
  ensured alternate track backgrounds do not hide the time grid. Screenshot
  artifacts are generated under ignored test build output, not project source.

### TODO completion and verification

1. Neutral white/light UI; optional dark mode in Tools.
2. Sharper rounded corners (2 px).
3. Viewport-responsive timeline, pinned headers/ruler, fixed horizontal navigation,
   fit-to-project, and a compact-window inspector policy.
4. Shared File/Edit/Effects/Tools/Help commands with in-window menus and macOS
   native menu export/fallback.
5. Toolbar with distinct play, pause, stop, backward/start, forward/end, and record.
6. Real per-track mute, gain, L/C/R stereo-balance, and undoable delete controls.
7. Toggleable edge-to-playhead/edge-to-edge snapping with preview and Alt bypass.
8. Pointer seeking restricted to the time ruler, including captured drag gestures.
9. Compact live status bar with six-decimal time and exact frame index.

- Final `dotnet test AudioNest.sln --configuration Release`: **35 passed,
  0 failed, 0 skipped**; compilation produced no warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed (Git emits existing LF/CRLF conversion notices).
- Windows x64 Native AOT publish succeeded against the final UI code, without
  warnings. One concurrent test/publish restore collided on the shared assets
  file (`NETSDK1047`); rerunning publish in isolation with a forced restore passed.
  No source/configuration workaround was needed.
- Final native executable started, accepted a normal close request, and exited
  with code 0. No physical microphone/speaker I/O was started.
- Light/dark populated UI captures were inspected. Headless pointer tests also
  verify ruler scrubbing, preserving the playhead during clip dragging, actual
  snapping/Alt bypass, real track-button activation, resizing, and scroll alignment.
- macOS native menu appearance/export and non-Windows execution remain manual
  platform checks; native-menu code is implemented but not claimed as Mac-tested.
- Kept `TODO.txt` unchanged, preserved the user's pre-existing `.gitignore` change,
  and created no commits.

## 2026-11-17 — UI refinement TODO

- Read the new eleven-point TODO list. User clarified that startup should be
  **maximized**, not literal fullscreen; retain normal window decorations.
- Plan: compact menus, icon-only grouped transport, one unified toolbar with
  playhead-centered zoom and live output/recording meters, volume/pan sliders,
  left-Alt wheel zoom, left-Shift ruler snapping, selection-aware status, and a
  resizable inspector with separate metadata/effects presentation.
- Added callback-safe peak metering with atomic UI handoff, output measurements
  after timeline rendering, and input measurements subscribed only during actual
  recording. No startup microphone monitoring or sample retention is introduced.
- Added frame-based ruler boundary snapping, selection status, meter presentation,
  and an isolated inspector view model/effect-row structure for future editors.
- Added volume (0–2×, default 1×) and pan sliders. Pointer drags preview locally and
  commit once on release/capture loss, so a slider gesture creates one undo step;
  keyboard adjustments commit normally. Track deletion now precedes the name.
- Removed the separate timeline tool strip. Added a compact 24-px menu row,
  square icon-only transport (green play/red record), faint group dividers, editing
  controls in the same toolbar, and right-aligned output/input peak meters.
- Added maximized startup (normal OS title bar), playhead-anchored toolbar/menu/
  left-Alt-wheel zoom, side-specific modifier tracking/reset, and left-Shift ruler
  snapping to nearby clip boundaries on all tracks.
- Split the inspector into reusable metadata, effect-list, and action sections,
  with a constrained draggable divider and remembered session-local width.
- Added regression coverage for startup state, toolbar grouping/icons, actual
  slider pointer gestures and undo, modifier-specific zoom/snapping, selected clip
  status, callback-driven meters, and actual inspector-divider dragging.
- Initial run passed 41/42 cases; corrected Fit to include an out-of-project cursor
  in the visible extent. Visual review scoped header styling away from slider
  template borders and removed duplicated inspector metadata.
- All 42 regression cases now pass, including pointer capture-loss commit. Track
  gain menu actions now share the slider's 2× editing limit; higher legacy gains
  remain preserved and truthfully labeled, with an explanatory slider tooltip.
- Updated usage, threading/extension guidance, and manual acceptance checks for
  the unified toolbar, peak-meter privacy/semantics, slider gestures, side-specific
  modifiers, maximized startup, selection status, and resizable inspector.
- Windows x64 Native AOT publishing succeeded. A first immediate input-idle/close
  smoke attempt timed out; rerunning with native-window title/close diagnostics
  observed the AudioNest window, accepted normal close, and exited with code 0.
  The smoke-test processes were cleaned up; no physical audio I/O was started.
- Strengthened ordinary-wheel coverage to assert actual navigation, not only an
  unchanged zoom. This exposed that hidden synchronized scroll viewers consumed
  the wheel without moving; added explicit track-vertical/time-horizontal routing.
  Left-Alt zoom still consumes only its intended timeline gesture.

### Completion and final verification

1. Maximized startup, not fullscreen, as clarified by the user.
2. Thinner 24-px in-window menu bar; native macOS menu support retained.
3. Removed the separate timeline strip; toolbar magnifiers zoom around the playhead.
4. Faint toolbar separators and 42×42 transport buttons.
5. Icon-only transport with green play and red record; tooltips/accessibility names retained.
6. Track volume/pan sliders, 0–2× volume with default 1×, and delete before track name.
7. Left transport, middle editing controls, right speaker/microphone peak meters.
8. Left-Alt wheel zoom; ordinary wheel actually pans time or scrolls tracks.
9. Left-Shift ruler seeking snaps to nearby start/end boundaries on any track.
10. Selected track and clip names in the left status area, without hiding errors/recording state.
11. Draggable inspector divider with reusable metadata/effect-list/action view models.

- `dotnet test AudioNest.sln --configuration Release`: **42 passed, 0 failed,
  0 skipped**, including real pointer/keyboard gestures, ordinary horizontal and
  vertical wheel navigation, callback peak handoff, allocation checks, and input
  meter inactivity outside recording. Final build produced no warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed; only the repository's existing LF/CRLF notices appeared.
- Repeated Windows x64 Native AOT publish after the final navigation correction:
  succeeded without warnings. Final native startup/normal-close smoke test exited
  with **code 0** and left no test process running.
- Inspected populated light/dark Skia captures. Generated screenshots/build outputs
  remain under ignored output directories.
- Physical microphone/speaker metering and non-Windows behavior still require
  manual hardware/platform acceptance. No physical recording/playback was started.
- Kept `TODO.txt` unchanged, made no commits, and preserved unrelated files.

## 2026-11-17 — Timeline editing and behavior TODO

- Read the new thirteen-point TODO list; retain all existing uncommitted work.
- Add source-bounded non-destructive trimming, selection/razor tools, a session clip
  clipboard, contextual editing/track menus, and persisted mono/stereo track layout.
- Add grouped menu separators, softer gray light-mode timeline, adjacent skip
  buttons, uniform toolbar sizing, a resizable meter section, and pointer-anchored
  wheel zoom while retaining playhead-anchored toolbar zoom.
- Added pure trim/insert/clipboard metadata operations. Expanding a clip reveals its
  original source region; it does not stretch, repeat, or overwrite source samples.
- Added a stereo-default track layout field and mono downmix in the shared render
  graph, so mono is an audio behavior rather than only a label.
- Clipboard snapshots preserve offsets/effects and retain shared decoded PCM across
  project changes. Paste uses fresh clip IDs and safe asset identities, and can
  create a destination track in the same undoable operation.
- Added trim handles/resize cursors with live source-region waveform previews,
  selection/razor modes, and targeted clip/track context menus. Right-click split/
  paste target the clicked frame without moving the playhead.
- Added grouped separators to in-window and native menus, Edit-menu clipboard
  actions/shortcuts, stereo/mono creation, and blank-header-space creation menus.
- Removed toolbar track creation, made skip controls adjacent, normalized toolbar
  controls to 42×42, and added a constrained meter-section splitter.
- Wheel zoom now anchors the mouse's timeline position; toolbar/menu zoom retains
  the playhead anchor. Mono waveforms use a cached downmix envelope matching audio.
- Preserved the edit cursor when rebuilding the audio graph after cut/trim/delete,
  preventing the next paste from unexpectedly moving to project start.
- Added domain/render/persistence and pointer/keyboard tests for source restoration,
  razor edits, clipboard snapshots and undo, contextual targeting, mono downmix/
  waveform/serialization, toolbar grouping, and meter resizing. Initial suite:
  **52 passed**. Edge hit testing prioritizes clip interiors at adjoining boundaries
  and leaves a movable center region even for very short clips.
- New saves use project format v2 for explicit track-channel semantics; loading v1
  upgrades metadata in memory with stereo defaults and does not rewrite the source
  project until Save. Older applications therefore reject v2 instead of silently
  playing a mono track as stereo. Newly created tracks become the selected target.
- Follow-up suite passes **53 cases**, including clipboard independence, no-track
  paste as a single undo step, context-menu target isolation, v1 migration without
  rewriting source files, and suppression of stale context menus.
- Updated usage, architecture, roadmap, and manual acceptance documentation. The
  clipboard is explicitly single-clip/session-local and requires a matching project
  clock; v2 migration and non-destructive mono semantics are documented.

### Completion and final verification

1. Softer gray light-mode clip canvas; left headers and dark palette preserved.
2. Category separators in every in-window/native submenu.
3. Source-bounded edge trimming with faithful waveform preview and undo.
4. Default selection tool and click-to-split razor tool, with V/C shortcuts.
5. Adjacent backward/forward skip buttons.
6. Resizable live-meter section, constrained to 140–360 px as window space permits.
7. Pointer-anchored Alt-wheel zoom; playhead-anchored zoom buttons remain unchanged.
8. Clip cut/copy/paste in Edit, with Ctrl/Cmd+X/C/V and independent clipboard snapshots.
9. Clip/empty-track context menus with contextual paste/split/mute targeting.
10. Stereo-default and mono tracks, with Edit-menu creation and actual downmix behavior.
11. Blank header-space track-creation menu; toolbar add-track button removed.
12. File-menu import retained alongside the toolbar import icon.
13. Uniform 42×42 toolbar controls, including zoom and fit.

- `dotnet test AudioNest.sln --configuration Release`: **53 passed, 0 failed,
  0 skipped**, with no build warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed (existing Git LF/CRLF notices only).
- Windows x64 Native AOT publish succeeded without warnings; native startup/
  normal-close smoke test exited with **code 0** and left no test process running.
- Populated light/dark Skia captures were inspected; generated artifacts remain
  under ignored build output.
- No physical recording/playback was started. Physical audio-device acceptance
  and non-Windows/native macOS menu checks remain manual.
- `TODO.txt` was not modified. Existing work was preserved; no commits were created.

## 2026-11-17 — Group editing, live recording, and export TODO

- Read the latest TODO points; preserve the clean starting repository and retain
  the four-layer boundaries.
- Add left-Shift group selection/move/clipboard edits, clearer toolbar grouping/
  labels/icons, 5% slider steps, track rename/height controls, export options and
  additional codecs, live recording waveforms, and strict centered mono behavior.
- Added SoundFlow.Codecs.FFMpeg 1.4.2 behind the hardware adapter for MP3/AAC/OGG/
  FLAC encoding and AAC/OGG import. WAV retains the existing PCM16 writer; exports
  use temporary-file publication and the same renderer as playback.
- Added bounded, preallocated recording peak storage and UI snapshots using actual
  captured frame counts. Audio callbacks retain no raw PCM for the live preview.
- Mono tracks now ignore saved pan, and are recentered after track processing so
  a mono track cannot produce unequal output channels.
- Implemented left-Shift toggle selection, group outlines/drag previews, common
  bounded time/track movement, and group delete/cut/copy/paste. Clipboard snapshots
  retain independent metadata and shared PCM, preserve relative time/track offsets,
  survive same-rate project changes, and create missing tracks in one paste edit.
  Ordinary dragging/context menus preserve an existing selected group.
- Replaced the razor geometry with a notched double-edge blade. Added toolbar
  category spacing without lines, and centered Snap/Fit with smaller padding.
- Volume/pan sliders snap to 0.05, retaining one undo step per pointer adjustment.
  Reduced thumbs to 12 px with sufficient track-header space; mono pan is disabled.
- Added undoable, persisted track renaming through the header context menu.
  Track-height grips adjust session-only heights between 164 and 600 px; all
  subsequent row drawing/hit testing uses the same dynamic geometry.
- Replaced File → Export WAV with Export… and a destination/Browse/format dialog,
  validation, and overwrite confirmation. Added WAV/MP3/AAC/M4A/OGG/OGA/FLAC import
  filters. Export choices are WAV PCM16, MP3, AAC/ADTS, OGG/Vorbis, and FLAC.
- The stock FFmpeg factory passes `aac` where FFmpeg requires `adts`. Added a small
  source-generated native AAC encoder adapter, using the package's bundled native
  ABI with no external executable. AAC/OGG decoding explicitly normalizes source
  rate/channels. All five formats passed native non-silent round trips.
- Updated README, architecture, feature status, hardware acceptance checks, and
  dependency/license notes. Build/publish now includes the codec package's
  unmodified license/notices under `licenses/`; release-specific LGPL source/
  relinking compliance remains a documented packaging obligation.
- Added `GroupAndRecordingTests` for actual Shift gestures and group clipboard
  shortcuts/history, pure group clamping, rename dialog/save/open, multi-event
  height dragging/alignment/minimum, stepped sliders/thumb bounds, legacy mono pan,
  live recording draft/finalization, allocation-free envelope append, and export UI.
  Regression testing exposed an untemplated resize thumb (not hit-testable); added
  its visible template and made resizing robust to events before/after layout.
- Project format remains v2; no new persisted fields or source-audio rewrites.
  Startup remains maximized with normal window decorations, not fullscreen.

### Verification and remaining acceptance

- `dotnet test AudioNest.sln --configuration Release`: **67 passed, 0 failed,
  0 skipped**; no build warnings/errors. Native codec cases open no audio devices.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed (Git's line-ending conversion notices only).
- Windows x64 Native AOT publish succeeded without warnings. Native main-window
  startup and normal close exited with **code 0**; no test process was retained.
  The initial input-idle-only check was too early to observe the main window;
  the subsequent process-lifetime/window/exit check verified startup explicitly.
- Inspected light/dark editor, live recording draft, and export-options Skia
  screenshots in ignored `tests/AudioNest.Tests/bin/Release/net10.0/ui-artifacts/`.
- Physical playback/microphone capture, OS file-picker interaction, codecs inside
  the AOT executable, independent-player listening checks, and non-Windows
  deployment remain manual acceptance. Live preview tests use synthetic capture.
- `TODO.txt` was left unchanged. No commits or pushes were created.

## 2026-11-17 — Playback-safe track controls and extensible inspector

- Read the three new TODO points from a clean working tree.
- Remove "undoable" from the delete tooltip and add header-context track deletion.
- Keep playback/device position running across track control changes via a prepared
  graph handoff, and reserve Space key-down/up for transport outside text inputs.
- Replace flat inspector effect rows with ordered, removable typed effect editors
  and a permanent global-properties section (name/start; source region read-only).
- Changed the × tooltip to "Delete track"; existing-header context menus now
  include captured-target Delete track, retaining undo/media safety.
- Added `AudioTransport.UpdatePlan`: freshly prepared same-format graphs are
  atomically published; each callback holds its own graph reference. In-flight
  callbacks finish the old graph; later callbacks use the new one without pausing,
  rewinding, stopping, or reopening the output device. Format changes are rejected.
  Removing all/remaining audio ends naturally without moving the edit cursor back.
- Track mute/solo/volume/pan/gain/limiter/rename/delete use the live path. Slider
  previews are audible before release, retain 5% steps, and commit one history edit.
  Structural clip edits and undo/redo still pause deliberately. No callback locks,
  allocation, native I/O, UI calls, or graph mutation were introduced.
- Space key-down and key-up are intercepted in the editor before buttons or
  checkboxes can activate; repeated key-down does not repeatedly toggle transport.
  Text-box descendants retain text-entry spaces, and modal dialogs retain normal
  keyboard behavior. Window deactivation clears held-key state.
- Added `ClipPropertiesViewModel` for draft clip name/timeline-start metadata,
  validated and applied together as one edit. Length/source offset stay read-only
  here; existing source-bounded timeline trims remain authoritative. The permanent
  global section retains nudges/split/delete and cannot be removed.
- Added an explicit AOT-safe `ClipEffectEditorFactory` with typed gain/limiter
  models/templates, an ordered stable collection, per-instance enabled/bypass and
  removal, independent parameters, and explicit add buttons. Duplicate effect kinds
  retain separate controls and processing order. The section base does not assume
  any particular parameter count; the one-parameter preview helper is optional for
  future effects. Commands guard captured clip/index/effect identity and detached
  editors cannot edit a replacement at their former index. Detached previews
  restore the current project mix rather than leaving transient audio behind.
- Updated README, architecture/extension guidance, feature status, and acceptance
  checklist. Documented that live swaps recreate current stateless processors:
  smoothing/stateful transition and native processor retirement remain future DSP
  requirements. Project format remains v2; no persisted fields or packages changed.
- Added nine regressions covering output-device/clock continuity, callback allocation,
  in-flight cross-thread publication, format rejection, live track controls, actual
  button focus + Space down/repeat/up, text-entry spaces, context deletion/tooltip,
  independent/duplicate effect edits, stale editors, global drafts/validation,
  save/open/history, typed controls, live/canceled previews, and actual slider drags.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **76 passed, 0 failed,
  0 skipped**, without build warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.
- Windows x64 Native AOT publish succeeded without warnings. Native main-window
  startup/normal-close smoke check exited with code 0.
- Inspected the populated inspector-sections capture under ignored test
  `ui-artifacts/`; global properties, individual effect controls, bypass state, and
  removal buttons render correctly.
- No physical playback/recording was activated. Audible transition acceptance,
  non-Windows execution, and platform-native keyboard/menu checks remain manual.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-17 — Immediate clip properties and simplified inspector

- Read the four new TODO items from a clean working tree.
- Replace boxed inspector sections with full-width 3 px separators; remove global
  action/apply buttons, effect-add buttons, and the track section.
- Add independent persisted clip mute/lock/volume/pan with immediate validated
  name/start editing, 5% clip sliders, and live previews. Lock anchors grouped
  moves and prevents repositioning/trimming; mono tracks keep clip pan centered.
- Increase default meter-section width to 240 px and meter height to 10 px.
- Bump project format to v3 so older readers cannot silently ignore clip audio/
  lock semantics; upgrade v1/v2 in memory with neutral defaults.
- Added validated clip fields (`Muted`, `Locked`, `Volume`, `Pan`) with unmuted/
  unlocked/unity/center defaults. Clipboard and split metadata copies retain these
  fields automatically. Legacy migration tests exposed source-generated JSON
  init-only assignment replacing absent volume with zero; an explicit optional
  JSON constructor parameter now preserves unity without reflection.
- The shared render graph omits muted clips without changing timeline duration.
  Clip volume is applied before clip effects, clip stereo balance after effects,
  and track processing remains independent. Mono ignores both saved pan fields
  and stays centered. Existing ordered gain effects remain unchanged and multiply
  with global clip volume.
- Immediate name/start setters validate locally and preserve incomplete/invalid
  text without corrupting the project. No Apply button or numeric spinner remains.
  Names retain typed spaces; unrelated property changes do not erase invalid input.
  Global mute/lock/mix edits use the live graph path; time repositioning remains a
  structural edit that pauses playback. Sliders use 12 px thumbs, 0.05 steps, live
  preview, and one undo commit per drag. Switching selection restores the persisted
  mix and cannot leak a preview onto the next clip.
- Locked clips cannot be moved between tracks/in time, edited through the start
  field, or edge-trimmed. Any locked group member anchors the complete group,
  preserving relative spacing. Explicit split/delete/paste are still available.
  Timeline labels include mute/lock state, and locked clips show no trim handles.
- Removed obsolete inspector action commands. Typed effect sections and their
  enable/remove/parameter controls remain; effects are added/configured through
  the existing Effects menu. Global properties remain permanent and unboxed.
- Increased the toolbar meter default from 184 to 240 px and meter bars from 7 to
  10 px; existing resize constraints and separated 18 px rows remain intact.
- Updated README, architecture, feature status, and acceptance checks for immediate
  fields, clip-only audio/locking, simplified sections, meter sizes, and v3 migration.
- Added nine tests covering independent clip/track rendering and WAV parity,
  signal-chain order/validation, pure and pointer lock enforcement, grouped locks,
  clipboard/split property retention, v1/v2 neutral defaults and v3 save/open,
  immediate real text controls, live volume/pan drags/history, selection-change
  preview cancellation, mono pan disabling, removed inspector buttons, full-width
  separators, compact thumb bounds, checkbox gestures, and meter dimensions/gaps.
  Updated earlier inspector tests to the new immediate/no-button behavior.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **85 passed, 0 failed,
  0 skipped**, with no build warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.
- Windows x64 Native AOT publish succeeded without warnings. Native startup and
  normal-close smoke check exited with code 0; no test process was retained.
- Inspected light/dark `inspector-global-*.png` captures in ignored test output.
  The unboxed global/effect sections, checkboxes/sliders, extended separators,
  and larger, non-overlapping meters render correctly.
- Physical audio-device acceptance and non-Windows/native platform checks remain
  manual; no speakers or microphone were activated.
- `TODO.txt` was left unchanged. No commits or pushes were created.

## 2026-11-17 — Inspector, toolbar, and exit-dialog visual refinements

- Read the six new TODO points from a clean working tree.
- Extend inspector dividers to its viewport edges, increase thickness/contrast,
  label the panel "Clip Inspector", and compact global text/check controls.
- Remove the processing-order caption and place effect removal beside the name.
- Increase default meter-section width and center the unsaved-changes dialog
  message/actions within a smaller window, without changing discard decisions.
- Moved inspector padding into its content bodies, leaving dividers edge-to-edge
  even when resized or vertically scrolled. Separators are now 5 px (formerly 3 px)
  with dedicated higher-contrast light/dark theme brushes.
- Renamed the heading to "Clip Inspector". Global text fields are 26 px tall with
  12 px text; global checkboxes are 24 px tall, with reduced spacing. Clip property
  bindings, live previews, slider steps, validation, and history are unchanged.
- Removed the processing-order caption. Effect headings size to their content,
  with the remove button 8 px beside the name instead of at the far panel edge.
  Ordered effect processing and per-instance removal are unchanged.
- Meter section defaults to 300 px (formerly 240 px); the existing 140–360 px
  resize constraints and separated 10 px-tall bars remain.
- The unsaved-changes dialog is now 360×160, with the entire message/action group
  centered horizontally and vertically. Message text and both buttons are centered
  independently. Keep editing/Discard changes retain their prior behavior.
- Added two headless regressions covering inspector widths of 200/280/520 px,
  forced scrolling and both themes, exact separator coverage, compact field/
  checkbox sizes, adjacent remove-button placement and real removal/undo, plus
  exit-dialog centering/containment and both close decisions. Layout assertions
  allow normal subpixel/pixel rounding.
- Updated README, architecture notes, and visual/manual acceptance checks.
  No audio/domain/persistence/dependency or project-format changes were needed.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **87 passed, 0 failed,
  0 skipped**, without build warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.
- Windows x64 Native AOT publish succeeded without warnings; native startup and
  normal close exited with code 0, leaving no test process running.
- Inspected light/dark inspector and `unsaved-changes-*.png` captures in ignored
  test `ui-artifacts/`. Physical OS display-scaling/non-Windows checks remain manual.
- No physical audio playback or microphone capture was started.
- `TODO.txt` was not modified. No commits or pushes were created.

## 2026-11-17 — Global checkbox clipping correction

- Preserved the existing staged visual-refinement changes.
- Removed the global checkboxes' fixed 24 px height/minimum. Fluent positions the
  20 px box inside a theme-sized indicator row (normally 32 px), so shrinking only
  the outer control clips its lower edge. Automatic sizing now respects that row;
  compact checkbox labels/padding and 26 px text fields are unchanged.
- Added a regression for indicator containment in checked/unchecked states and
  both themes, plus a taller theme indicator row. Updated layout expectations
  and current documentation without rewriting historical audit entries.
- Verification: **88 tests passed**, with no failures/skips; formatting and
  `git diff --check` passed. Inspected checked/unchecked light/dark captures and
  confirmed the checkbox bottoms are visible while text-field sizing is unchanged.
- This correction changes no audio, persistence, or dialog behavior. Native AOT
  publishing and physical display-scaling checks were not repeated for this fix.
- Existing staged changes were preserved; no commits or pushes were created.

## 2026-11-19 — Focused track inspector and built-in dynamics

- Read the three updated TODO points from a clean working tree.
- Separate inspector focus from the remembered import/paste destination. Empty
  canvas clears focus; clips show Clip Inspector and headers show Track Inspector.
- Use one add-only Effects menu for the focused target, with disabled/no-op commands
  when nothing is focused. Extend the typed editors to captured clip/track targets.
- Add stereo-linked compressor and release limiter plus analyzed peak normalization,
  retaining the legacy hard clipper for existing projects. Prepare normalizer gain
  outside the callback from its actual preceding effect chain; analyze occupied
  track ranges and advance dynamics across silent gaps.
- Add independent track volume and versioned effect parameters in project v4;
  older projects retain unity track volume and their existing ordered gain effects.
- Preserve unchanged dynamics state at audio-thread graph handoff, and explicitly
  reset new/edited/bypassed processors and on seek/stop.
- Added explicit `EffectTarget` scope to inspector/editor command capture. Header
  clicks show track globals (name/mute/solo/volume/pan); clip clicks retain existing
  clip globals; blank canvas/header space clears focus and shows empty disabled clip
  properties. The remembered paste/import track is not an effect target. Track
  global changes synchronize with header controls without rewriting effect chains.
- Replaced duplicate clip/track gain/limiter commands with Add Gain, Add Compressor,
  Add Limiter, and Add Normalizer. Each appends an independent default instance;
  guarded commands are disabled/no-op without a focused target.
- Compressor provides threshold, ratio, attack, release, and makeup editors, using
  stereo-linked peak detection and per-frame smoothed gain reduction. Limiter adds
  instantaneous linked ceiling attenuation and exponential release, with no
  lookahead/latency. Existing Hard limiter records keep their legacy clipping DSP.
- Normalizer measures the exact pre-effect input: source region/volume and preceding
  processors for clips, overlapping non-muted clips plus their processing/balance,
  track volume, and track prefix for tracks. It uses one fixed double-precision
  gain; silence remains silent. This is sample-peak normalization, not LUFS/AGC.
  Analysis uses bounded scratch blocks, no full-session PCM copy, and merged
  occupied ranges with analytical release decay across gaps.
- Added exact-input peak reuse from the previous prepared plan. Name/target-only
  edits reuse analysis; source bounds, PCM identity, timing/layout, mix, or preceding
  effects invalidate it. All analysis remains outside callbacks. Dense/long inputs
  can still take noticeable control-thread preparation time; background progress/
  cancellation is documented future work.
- Effect editors now share captured clip/track scope, preview snapshots, parameter
  descriptors, typed templates, stable controls, bypass/removal, and one undo step
  per drag. Selection/chain changes cancel previews; stale editors cannot mutate
  another target or effect at a former index.
- Audio-thread graph adoption copies only unchanged processors' envelopes after
  the previous callback completes. It performs no allocations/locks or control-
  thread DSP-state reads. New/edited/bypassed effects restart envelopes; seeks
  reset and have no pre-roll/crossfades. All current effects have no output tail.
- Edits now validate/prepare graphs before publishing history. Normalization failure
  (for example, non-finite audio from an excessive preceding gain chain) leaves the
  current project, history, and playing graph intact.
- Project v4 adds independent track volume and ratio/attack/release/makeup fields
  with explicit JSON defaults. V1/V2/V3 load without rewriting their files and
  preserve existing Gain/Hard limiter chains and audio behavior. No dependencies
  were added; four-layer boundaries and AOT-safe explicit registration remain.
- Updated README, architecture/extension notes, roadmap, manual acceptance, and
  About text. Added 25 test cases for focused menu routing, track globals/headers,
  independent parameters and actual slider gestures, stale previews, persistence/
  migration, compressor transfer curves/stereo linking, limiter ceiling/recovery,
  block independence/reset, callback allocation/state handoff, normalization order/
  overlap/sparse gaps/silence/quiet PCM/cache invalidation, playback/WAV parity,
  malformed parameters, and atomic failed preparation.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **113 passed, 0 failed,
  0 skipped**, without build warnings/errors.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git diff --check`: passed.
- Windows x64 Native AOT publish succeeded without warnings. Native main-window
  startup/normal-close smoke check exited with code 0 and left no test process.
- Inspected populated light/dark Track Inspector/dynamics captures under ignored
  test `ui-artifacts/`. Normalizer details can be reached by vertical scrolling.
- No physical playback/capture was started. Listening tests, larger-session timing,
  hardware buffer-size acceptance, non-Windows/native menus, and OS scaling remain
  manual. Sample-peak processors do not guarantee inter-sample true-peak ceilings.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-19 — Dark startup, noise reduction, and amplifier

- Read the two new TODO items from a clean working tree.
- Made dark mode the application/view-model default while retaining the session
  Tools-menu toggle and leaving project content unchanged.
- Added a real-time, stereo-linked complementary-band noise suppressor with adjustable
  noise floor, reduction depth, attack, and release; explicitly no profile learning.
- Added a dB amplifier with independent editable gain, target-scoped menu entries,
  parameter history/bypass/removal, and source-generated persistence.
- Used v5 for the new effect identities/reduction-depth parameter, preserving v1–v4
  audio and their defaults on in-memory upgrade.
- Added DSP, editor, migration, normalization, and live-state-handoff coverage;
  expanded block-independence and callback-allocation tests. Callback allocation
  measurement now warms the processor path before counting steady-state allocations.
- Updated README, architecture, roadmap, manual acceptance, and About text.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **138 passed, 0 failed,
  0 skipped**.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git -c core.autocrlf=false diff --check`: passed.
- Windows x64 Native AOT publish succeeded without warnings. The published
  `artifacts/aot/win-x64/AudioNest.Desktop.exe` exposed a main window and exited
  with code 0 after a normal close request.
- Inspected the dark Track Inspector capture with both new effect editors.
- Noise Reduction is manual-floor multiband downward expansion, not learned-profile,
  AI, or FFT denoising; it may attenuate wanted quiet detail or color transients.
  Amplifier does not automatically normalize or limit boosted peaks.
- No physical playback/capture was started. Listening, hardware audio, non-Windows,
  and OS-scaling acceptance remain manual; the native smoke test verifies startup/
  normal close, not native effect playback.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-19 — Reverb, echo, and distortion

- Read the new single TODO item from a clean working tree.
- Added Reverb, Echo, and Distortion to the focused clip/track add-only Effects
  menu, with independent instances, typed inspectors, preview/one-step gesture
  history, bypass/removal, and source-generated JSON persistence.
- Reverb uses four damped parallel feedback combs and two serial allpasses per
  channel, with decay (0.2–10 s), damping (0–95%), and wet mix. Default: 1.5 s,
  50% damping, 25% wet.
- Echo uses a preallocated same-channel feedback delay, with delay (10–2000 ms),
  feedback (0–90%), and wet mix. Default: 250 ms, 35% feedback, 25% wet.
  Zero feedback gives a single repeat; zero-input tails have a −80 dB/30 s bound.
- Distortion uses symmetric tanh saturation with drive (0–36 dB), wet output
  trim (−36–0 dB), and wet mix. Default: 12 dB drive, −6 dB wet output, 100% wet.
  Output trim does not affect the dry signal. No oversampling/amp/cabinet model;
  high-drive aliasing is an explicit limitation.
- All three effects pass through exactly at zero wet mix. Delay state is
  preallocated and transfers on the audio thread for unchanged descriptions.
  Reset/seek and edited/bypassed effects start fresh without pre-roll/crossfades.
- Preserved existing clip/project bounds: clip tails stop at clip edges; track
  tails ring into gaps but stop at project end. Reverb's finite drain bound is
  twice decay plus 0.1 s. Extreme echo settings can end audibly at the 30 s cap.
- Added processor `TailFrames` bounds and extended sparse track normalization
  intervals by the sum of preceding tail bounds, capped at project end. Silent
  gaps beyond the drained tails can still be skipped; normalization-cache reuse
  also considers project duration so another track extending the tail window
  invalidates the old peak.
- Bumped projects to v6 with optional mix/feedback/damping/wet-output defaults.
  V1–v5 upgrade in memory, preserve old effects/sound, and do not rewrite source
  project files until Save. No new dependencies.
- Updated README, architecture, roadmap, manual acceptance, and About text.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **184 passed, 0 failed,
  0 skipped**.
- New/expanded tests cover exact echo timing/feedback, reverb diffusion/decay/
  damping, stereo independence, distortion transfer/wet trim, zero-mix transparency,
  silence, supported formats, block independence including audible tail cutoff/
  retriggering, reset/sparse advance/state copy, callback allocation/live handoff,
  tail-aware normalization/cache invalidation/distant gaps/serial delays, clip/
  project bounds, bypass, WAV parity, malformed parameters, v1–v5 migration, and
  both clip/track editors' gestures/history/save-open/removal/independent instances.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git -c core.autocrlf=false diff --check`: passed.
- Inspected dark Reverb/Distortion track and Echo clip inspector captures under
  ignored test `ui-artifacts/`; controls and explanatory text are visible.
- Windows x64 Native AOT publish succeeded without warnings. The published
  `artifacts/aot/win-x64/AudioNest.Desktop.exe` exposed a main window and exited
  with code 0 after a normal close request. This verifies startup/normal close,
  not native effect playback.
- No physical playback/capture was started. Listening, hardware timing, non-Windows,
  and OS-scaling acceptance remain manual.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-20 — Cross-track resize snapping and Left Shift inversion

- Started from a clean working tree and implemented the requested interaction
  adjustment without changing project format, audio processing, or source media.
- Both resize edges now snap to other clips' starts/ends on every track and the
  playhead using the existing eight-screen-pixel tolerance. The resolver ignores
  the resized clip itself, permits other selected clips as targets, and rejects
  unreachable source bounds/zero-length results. The opposite edge is preserved.
- Move/resize snapping uses Snap-toggle XOR physical Left Shift; Right Shift does
  not invert it. The existing Alt bypass remains available. Ruler seeking retains
  its separate policy: free regardless of Snap, snapping only with Left Shift.
- Resize rendering and release share the same resolver and show a cross-track
  snap guide. Left Shift changes invalidate the preview without requiring further
  pointer movement; release resolves using the current modifier state.
- Deferred selected-clip Shift-click removal until a click completes without a
  drag, preserving Shift-click group toggling while allowing Shift-drag to keep
  its selected anchor/group. Capture loss cancels the deferred action.
- Updated the Snap tooltip, README, architecture, and manual acceptance notes.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **213 passed, 0 failed,
  0 skipped**. Added 29 cases covering both trim edges/cross-track start/end targets,
  nearest valid targets, source/one-frame/locked/extreme-frame bounds, movement and
  resize Snap/Left Shift combinations, Right Shift isolation, mid-capture modifier
  changes, unchanged preview metadata, one-step undo/redo, ruler independence,
  and Shift-click/Shift-drag group selection.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git -c core.autocrlf=false diff --check`: passed.
- Inspected snapped/free resize preview captures: track 1's end aligns with track
  3's boundary with a guide; Left Shift removes the guide and permits a free edge.
- Windows x64 Native AOT publish succeeded without warnings. The published
  executable opened a main window and exited normally with code 0.
- Native gesture checks on physical keyboards, OS scaling, and non-Windows remain
  manual; automated pointer/key interaction coverage uses the headless desktop.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-20 — Integrated track resize border and editable project sample rate

- Read the two updated TODO items from a clean working tree.
- Replaced the inset scrollbar-like track resize strip with a full-width bottom
  border: a two-pixel visible line, six-pixel hit area, vertical-resize cursor,
  and accent hover/pressed feedback. Kept track/header/canvas height alignment and
  session-local resizing without metadata edits.
- Added Edit → Project sample rate… to both menu implementations. The small owned
  dialog has an editable field and explicit preset dropdown, including 44.1/48/
  96 kHz. Accepts arbitrary whole-Hz rates in the existing 8,000–192,000 Hz range,
  with optional Hz/kHz/k suffixes; invalid/same-rate input disables Apply.
- Added pure Int128 clock conversion for asset frame counts, clip starts/source
  offsets/lengths, and cursor time. Retains at least one frame, respects decoded
  source bounds, preserves clip/track identities/properties/effects, and rejects
  timeline overflow or materially changed source lengths before publication.
- Changing rate pauses playback, stages original-media decoding and graph/
  normalization preparation outside callbacks, then commits one undoable edit.
  Source files are not rewritten. Decode, format, length, or analysis failure
  leaves the original project/cache/history/cursor playable and intact.
- Made the PCM cache format-aware, retaining rate variants for undo/redo without
  decoding in history navigation. Cursor seconds are rescaled on rate transitions;
  the output device is reopened at the selected rate on subsequent playback.
  Imports, recording, and exports use the chosen project rate.
- Busy/recording guards prevent simultaneous conversion/edits/recording. Cancel
  does nothing; matching-rate Apply is a no-op. The clipboard retains its copied
  rate and requires a matching project clock. Trying many rates increases retained
  RAM until New/Open; streaming/eviction/progress/cancellation remain future work.
- The existing v6 schema already stores project rate, so no migration or new
  dependency was needed. Updated README, architecture, roadmap, and manual tests.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **245 passed, 0 failed,
  0 skipped**, without warnings/errors.
- Added 32 cases covering preset/custom parsing and invalid input; time/source/
  effect preservation; tiny clips, missing/changed media, overflow; exact undo/
  redo buffer/history restoration; cursor seconds; rate-specific clipboard;
  playback/recording formats and busy guards; failed decode/format/length/analysis;
  empty projects; real-codec tone/pitch/duration/source-byte preservation and
  save/reopen/WAV rate headers; menu/dialog Cancel/Apply/dropdown behavior; and
  full-width border geometry, resizing, and both themes.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git -c core.autocrlf=false diff --check`: passed.
- Inspected dark preset dropdown, light custom-rate dialog, and dark track-border
  captures under ignored test `ui-artifacts/`.
- Windows x64 Native AOT publish succeeded without warnings. The published
  executable opened a main window and exited normally with code 0.
- No physical playback/capture was started. Device support for custom rates,
  listening/resampling-quality acceptance, non-Windows/native menu interaction,
  and OS scaling remain manual. Resampling uses the existing codec/adapter path.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-20 — Collapsible, drag-reorderable inspector effects

- Started from a clean working tree and implemented the requested clip/track
  inspector adjustment; Effect Packages remain a future feature.
- Added persistent, subtly shaded effect headers with arrow/name left and removal
  right. Effects start expanded; the arrow hides/shows Enabled and parameter
  controls without hiding the header or changing project/audio/history.
- Added header-only pointer dragging with source shading, insertion guide,
  automatic edge scrolling, and one undoable commit on release. Arrow/remove
  buttons and parameter controls do not initiate reordering. Escape, capture loss,
  outside drop, detachment, and target/chain changes cancel safely.
- Reordering uses guarded target/index/expected-record checks and immutable chain
  movement through the existing prepare-before-history edit path. It updates real
  DSP order, reanalyzes affected normalizer prefixes, and keeps live playback,
  device, and cursor running. Active parameter previews are canceled before moving.
- Reconciled stable typed editors by target and immutable record/revision identity.
  Duplicate effect kinds retain their own parameters, current indices, removal
  actions, and expansion state through reorder/edit/remove/undo/redo and focus
  switches. UI pools reset on New/Open; expansion is not persisted or dirtying.
- Kept source media and project schema unchanged; saved effect arrays already
  preserve processing order. No new dependencies or audio callback UI work.
- Updated README, architecture, roadmap, manual acceptance, and the prior visual
  regression expectation from adjacent remove buttons to right-aligned headers.

### Verification

- `dotnet test AudioNest.sln --configuration Release`: **275 passed, 0 failed,
  0 skipped**, without build warnings/errors.
- Added 30 cases covering expanded defaults, collapse/clean-project semantics,
  both scopes/themes, duplicate identity/index/parameter safety, upward/downward
  pointer drags with expanded/collapsed bodies, insertion/no-preview-history,
  cancellation/stale targets, button isolation, exact one-step history, playback
  continuity/callback allocation, WAV parity/save-open order, normalizer prefixes
  and atomic failed preparation, queued-preview safety, and long-chain auto-scroll.
- `dotnet format AudioNest.sln --verify-no-changes --no-restore`: passed.
- `git -c core.autocrlf=false diff --check`: passed.
- Inspected dark/light collapsed headers, expanded effect controls, and the
  insertion guide under ignored test `ui-artifacts/`.
- Windows x64 Native AOT publish succeeded without warnings. The published
  executable exposed a main window and exited normally with code 0.
- No physical playback/capture was started. Native drag/scroll behavior, physical
  listening, non-Windows interaction, and OS scaling remain manual; the native
  smoke check verifies startup/normal close, not full inspector interaction.
- `TODO.txt` was not changed. No commits or pushes were created.

## 2026-11-21 — VST 2 / VST 3 effects and plugin manager

- Started from a clean working tree. Chose registration in installed locations,
  with explicit standard-folder scans and manual file/folder/bundle selection.
  Plugins are not copied into the app folder; removal only unregisters them.
- Added `AudioNest.Plugins`, using MIT-licensed PluginUI.Host and
  PluginUI.Host.Vst2 0.5.0. Native ABI calls are AOT compatible; no retired
  Steinberg VST 2 SDK is downloaded or bundled. Publish copies package licenses.
- Added Tools → Plugin manager with add/scan/rescan, enable/disable, removal,
  persisted registration metadata, and failed/missing/incompatible status.
  Scans run through a separate desktop `scan-module` process per module.
  Disable preferences survive rescans, including failed scans and relocation.
- Added the Plugins category at the top of both Effects menu implementations,
  above a separator. Only enabled, available mono/stereo audio effects appear;
  commands capture the current clip/track target and guard stale/disabled use.
- Added plugin inspector sections with Open plugin interface and existing
  bypass/collapse/reorder/removal behavior. Native editors attach to an Avalonia
  child window; editor-less plugins use a separate generic parameter window.
  Apply commits one guarded, undoable state snapshot; Cancel/close discards it.
  Editor/controller idle and silent processing flush changes before capture.
  Editor disposal precedes plugin/module disposal.
- Used latency-compensated prepared audio for plugin-containing chains. Native
  processing is outside the device callback; immutable cached buffers serve
  playback and export. Original media stays untouched. Clip/track mix ordering,
  mono conversion, pre-plugin headroom, normalizer prefixes, bounded tails,
  sample-rate changes, graph publication and history are covered.
  Empty tracks accept effects before import. Cache publication is transactional.
- Native preparation is staged before edits, undo/redo, or Open publish a new
  project. Registry-repreparation failures pause/disable stale playback until a
  valid graph is prepared; opening a valid project recovers normally.
- Bumped project format to v7, with v1–v6 migration. Plugin records store
  identity/display data and immutable opaque base64 state, never executable
  paths. Missing/disabled registrations pass through while retaining state and
  order. Applied instances, clipboard copies and history remain independent.
  State is bounded to 8 MB base64 per plugin; save/load enforce 16 MB metadata.
- Added the Windows compatibility manifest needed by Avalonia native child
  windows, discovered by running the real-window smoke test. Disabled CET
  shadow-stack compatibility following the hosting library's plugin guidance.
- Updated README, architecture, dependencies, roadmap, About and testing docs.
  Effect Packages remain a subsequent feature.

### Verification

- `scripts/Test-NativePlugins.ps1 -Scanner artifacts/aot/win-x64/AudioNest.Desktop.exe`:
  **299 passed, 0 failed, 0 skipped**, with no build warnings/errors.
- Added 24 cases, including 3 native-fixture tests. Without the fixture environment
  variable, those 3 tests explicitly skip; the script builds pinned upstream
  fixtures outside the repository and includes them in the full run.
- Real VST2 and VST3 modules were scanned through runtime and Native AOT helper
  executables. Invalid binaries were reported without preventing subsequent
  modules from scanning. Verified actual VST3 latency alignment, last-sample
  draining, state/chunk restoration, independent instances and repeated teardown.
- A separate Native AOT smoke executable opened real desktop windows, attached
  the VST2 fixture editor, used the VST3 fixture's generic editor, exercised
  Cancel/Apply, restored state, processed audio and disposed native objects.
  The controlled VST2 fixture exposes the editor protocol/rectangle, not a
  vendor's complete UI. Third-party VST3 editor compatibility is still manual.
- Windows x64 desktop Native AOT publish passed without warnings; main-window
  startup and normal close passed with exit code 0.
- Solution and standalone smoke-project formatting verification passed.
  Whitespace/diff checks passed. Inspected the plugin manager and inspector
  headless captures under ignored `ui-artifacts/`.
- This release prepares plugin audio synchronously into RAM and applies editor
  changes on Apply; it does not provide live knob audition/automation, instruments,
  external sidechains, or 32-bit bridging. Native rendering/editor sessions are
  in process; only scanning is crash-isolated. Long-session preparation budgets,
  vendor editors, physical listening and non-Windows acceptance remain manual.
- No physical playback/capture was started. `TODO.txt` was not changed.
  No commits or pushes were created.

## 2026-11-21 — Diagnose REAPER-bundled DLLs and verify standalone ReaPlugs

- Investigated the reported "did not create its plug-in" errors without changing
  the user's registry. The registrations point at
  `C:\Program Files\REAPER (x64)\Plugins\FX`, not the standalone ReaPlugs package.
  Reproduced the failure with that installation's `reaeq.dll` through the AOT
  scanner. These effects require REAPER; their DLL extension does not make them
  standalone VST effects for other hosts.
- Downloaded the official 64-bit ReaPlugs 2.36 installer from Cockos and extracted
  it into the approved temporary workspace with 7-Zip. Did not run its installer,
  modify REAPER, install system-wide plugins, or register test files in the user's
  AudioNest installation. Standalone ReaPlugs successfully scan with the existing
  host; no VST ABI workaround or host-identity spoofing was necessary.
- Added actionable diagnostics for failed REAPER/Plugins/FX/rea*.dll scans,
  including the separate ReaPlugs package, matching architecture, example
  standalone filename, official download URL and original scanner detail.
  Existing failed entries show the guidance without needing another scan.
  The path heuristic diagnoses failures only and never rejects a successful scan.
- Failed rows now use a short label; the selected row shows the full wrapped
  diagnosis. Added a ReaPlugs download button to the manager and clarified the
  distinction in README/testing documentation. Internal REAPER effects remain
  disabled; users must install/register the separate standalone versions.
- Added nine managed diagnostic cases and two optional official-ReaPlugs tests
  (`AUDIONEST_REAPLUGS`); extended the native-window smoke harness to open real
  ReaEQ/ReaComp/ReaFIR editors when that folder is supplied.

### Verification

- Full Release suite with native fixtures and official ReaPlugs supplied:
  **310 passed, 0 failed, 0 skipped**, no build warnings/errors. Official modules
  were scanned using the published Windows x64 Native AOT helper. Verified
  stereo/aux-input metadata, all package DLLs scanning, supported effect
  availability, ReaEQ default transparency, ReaComp/ReaFIR finite audible PCM,
  reproducible processing after saved-state restoration and native lifetimes.
- Native AOT real-window smoke passed for fixture VST2/VST3 and official
  ReaEQ/ReaComp/ReaFIR: actual native editor attachment, Cancel/Apply, state
  restore, audio processing and disposal. No output/capture device was opened.
- Windows x64 desktop Native AOT publish succeeded. Its first copy needed
  retries because the existing executable was running; no user process was killed.
- Solution and smoke-project formatting checks and diff whitespace checks passed.
  The combined fixture script exceeded its tool timeout during AOT compilation
  after the complete passing test run; the smoke publish and execution were
  subsequently run separately and passed.
- Did not bundle ReaPlugs binaries or alter `TODO.txt`. No commits/pushes created.

## 2026-11-21 — Remove vendor-specific plugin handling and browser launch

- Removed the plugin manager's download button and URI/browser-launch action.
  App-owned runtime source has no HTTP client, socket, download, or browser-launch
  calls. Plugin registration/scanning remains local. This is not an OS network
  sandbox for third-party native plugins.
- Replaced vendor/path-specific diagnostics with uniform standalone-VST,
  platform/architecture and original-host guidance, preserving the technical
  scanner error. New scans store only that error. Previously saved presentation
  guidance is stripped when displaying details, without rewriting registrations.
- Removed vendor-specific tests, optional smoke-harness branches and user-facing
  documentation. Kept generic native fixture tests and replaced the diagnostic
  tests with plugin-agnostic cases. Earlier audit entries remain historical records.
- Full Release suite with native fixtures: **307 passed, 0 failed, 0 skipped**.
  Plugin-manager UI regression verifies only local add/scan/rescan actions remain.
- Windows x64 Native AOT publish passed without warnings; published scan helper
  passed all three native tests; startup/normal close passed with exit code 0.
- Solution/smoke-project formatting and diff whitespace checks passed.
  No user plugin files/registrations were removed or changed. `TODO.txt` unchanged;
  no commits or pushes created.

## 2026-12-09 — Cross-module readability and source organization

- Reviewed all eight source modules, test/native-smoke entry points and the native
  verification script. Kept small cohesive helpers and DSP families together rather
  than introducing new services, interfaces or runtime ownership boundaries.
- Split the 905-line MainViewModel into core state/lifecycle plus Timeline,
  Mixing, Effects, Playback and Files partials. Split MainWindow layout/input/
  dialogs from composition, timeline gestures from drawing, and render preparation/
  analysis from callback work. The largest production C# file is now 320 lines.
- Separated inspector lifecycle, numeric parameter handling, built-in editor
  declarations, plugin editor state and the explicit editor factory. Moved domain
  records out of Project.cs into individually named files, including AudioProject.cs.
  Separated SoundFlow codec conversion and native session wrappers from device setup.
- Retained public types/APIs, member implementations, initialization order, shared
  ownership, dependency direction, native resource lifetimes and serialization.
  Added whitespace and focused comments explaining frames/samples, source regions,
  identity, gestures, callback/control-thread boundaries, normalization cache keys,
  plugin latency, staged publication, atomic file replacement and failure isolation.
- Added docs/CODE_GUIDE.md with a module/file map, edit-to-audio walkthrough and
  invariants for future contributors; linked it from README and architecture docs.
  Test/script comments explain deterministic fixtures and native acceptance scope.

### Verification

- Full native-enabled Release suite: **510 passed, 0 failed, 0 skipped**, including
  a final run using the freshly published Native AOT executable as the scan helper.
  Existing test expectations/logic were not changed.
- A temporary Roslyn-based source comparison checked all **139 original production
  types** against HEAD: **zero member-token differences**, excluding comments,
  whitespace and partial modifiers. New companion files contain moved members,
  not new processing logic. All XAML structures/values also match after comments
  are removed. The checker lives outside the repository, not in app dependencies.
- Solution and native-smoke formatting/whitespace checks pass. Both Windows x64
  Native AOT publishes pass without warnings. Native smoke verifies VST2/VST3
  editors, state/processing/disposal, packages, inspector and help windows.
- Published startup from an unrelated working directory and normal close pass
  with exit code 0. No physical audio playback/capture was performed; vendor,
  other-platform and high-DPI acceptance remain manual.
- No dependencies, schema/UI/encoding changes, source media edits, commits or pushes.

## 2026-12-08 — Simplify export labels and default to MP3

- Export format labels are now MP3, WAV, AAC, OGG and FLAC, without codec/container
  qualifiers. Encoder formats/settings are unchanged.
- Export opens with MP3 selected and the suggested filename `Mixdown.mp3`.
  MP3 is also first in the format list, followed by WAV, AAC, OGG and FLAC.
  Format changes continue to update the filename extension and validate it.
- Updated README and existing export/overwrite tests for the new default, simple
  labels, visible selected format and extension switching.
- Full native-enabled Release suite: **510 passed, 0 failed, 0 skipped**.
  Solution formatting, whitespace checks and Windows x64 Native AOT publish pass.
  No dependencies, schema changes, commits or pushes.

## 2026-12-07 — Simplify Track Inspector and add channel layout selection

- Removed duplicate track mute/solo/volume/pan controls from the inspector UI,
  retaining the editable track name and track effects. Timeline mixing controls
  and all Clip Inspector controls remain unchanged.
- Added an equal-width, adjoining Mono/Stereo radio-button selector with toggle
  styling, keyboard activation, accessible labels and source/pan tooltips.
  One-way bindings prevent selection refresh from writing edits. Explicit click
  handling restores the checked state after rejected preparation.
- Layout switching edits only the existing track Layout field, without rewriting
  media, clips, effect chains, saved pan or other track settings. Existing rendering
  averages source channels for mono and centers output; returning to stereo
  restores original channels and saved balance. Existing project persistence and
  plugin cache layout keys require no schema/DSP changes.
- Cancelled pending inspector/header mix and effect gestures before layout edits,
  preventing delayed releases from overwriting saved settings. Valid changes
  prepare before history publication and retain live playback; no-op/invalid
  requests preserve history/redo. Existing busy/recording/target guards apply.
- Updated README, architecture/testing guidance and Native AOT smoke coverage.

### Verification

- Full native-enabled Release suite: **510 passed, 0 failed, 0 skipped**.
  Six new cases cover pointer/keyboard/exclusive selector state, selection refresh,
  unchanged clip controls, history, asymmetric stereo/centered mono rendering,
  restored pan, unchanged source/effects, save/reopen, playback continuity,
  recording guards, preview cancellation, plugin layout invalidation and
  preparation-failure rollback including visual selection.
- Reviewed normal/200-pixel inspector screenshots in both themes. Solution/smoke
  formatting and whitespace checks pass.
- Windows x64 Native AOT desktop and plugin-smoke publishes pass. Native smoke
  activates the selector and undoes the layout edit alongside existing real native
  plugin and package tests.
- No dependencies, schema changes, physical audio I/O, commits or pushes.
  Other-platform/high-DPI and third-party vendor acceptance remain manual.

## 2026-12-07 — Remove track-header help entries and refresh artwork

- Removed the final two track-header context-menu rows from shortcut help,
  leaving 26 keyboard/mouse rows. Actual track-header behavior is unchanged.
- Rebuilt using the user's updated ICO/PNG at their existing paths without
  modifying the artwork or prior uncommitted help/icon changes.
- All 9 targeted help/icon tests pass, including exclusion of track-header
  entries and hashes proving the updated originals are embedded unchanged.
  Reviewed the updated About logo; solution/smoke formatting checks pass.
- Windows x64 Native AOT desktop publish passed without warnings. Inspected its
  Win32 icon resource and verified an exact match with the updated ICO payload.
  Updated native-smoke row-count expectations. No dependencies, commits or pushes.

## 2026-12-07 — Clear shortcut columns, branded About and application icons

- Replaced the generic information text windows with dedicated keyboard-shortcut
  and About windows. Shortcut rows share gesture / ASCII hyphen / action columns,
  preserving alignment during wrapping and scrolling. Split V/C, Home/End,
  copy/cut/paste, project commands and alternate Redo bindings into individual
  rows, using Ctrl or Cmd according to platform. Keyboard and mouse groups retain
  actual gestures; toolbar and general divider/drag usage notes are removed.
  Existing shortcut handlers are unchanged.
- About now shows the original high-resolution PNG at 192 logical pixels, followed
  by a larger AudioNest name and smaller non-destructive-editing tagline. Removed
  implementation/framework and feature-list text. Close/Escape and shared dialog
  styling remain; the logo bitmap is released on close.
- Used the supplied root `icons/` ICO for Windows executable and app-wide
  window/taskbar icons. Linked ICO/PNG Avalonia resources embed both originals
  unchanged; runtime loading does not depend on external image files or the
  working directory. The user's existing untracked artwork was not edited/moved.
- Updated README, architecture/testing guidance and native smoke.

### Verification

- Full native-enabled Release suite: **504 passed, 0 failed, 0 skipped**, with no
  warnings/errors. Added 9 cases for shortcut rows, aligned hyphens, platform
  modifiers, removed notes, narrow/wide wrapping and scroll behavior; About artwork/
  hierarchy/content; Close/Escape; and resource hashes/window icons.
- Reviewed light/dark About at 320/440 pixels and shortcut tables at
  520/720/1000 pixels, including mouse rows. Formatting and whitespace checks pass.
- Windows x64 desktop and plugin smoke Native AOT publishes passed without
  warnings. Native smoke opened both help windows and verified shortcut columns/
  high-resolution artwork alongside existing plugin/package behavior.
- Inspected published PE icon resources: the embedded icon payload exactly matches
  the supplied ICO. Published startup from an unrelated directory exposed a
  non-null native window/taskbar icon; normal close exited 0. All 3 native tests
  also passed using the published scan helper.
- No dependencies, schema/audio behavior changes, physical audio I/O, commits or
  pushes. Other-platform packaging/vendor/high-DPI acceptance remains manual.

## 2026-12-04 — Match visible clip-to-track top and bottom gaps

- Reduced clip top inset from 8 to 6 logical pixels while retaining the bottom
  inset, compensating for the track separator's two antialiased raster rows.
  Shared bounds cover stored clips, recording drafts and drag outlines; vertical
  hit testing matches the revised geometry. Prior uncommitted timeline work retained.
- Added 4 rendered-pixel tests for stacked tracks of 164/200/260 pixels in both
  themes and selection states. They measure equal clear top/bottom gaps and verify
  the new top edge and bottom gap hit tests without metadata changes. Existing
  header/waveform tests updated for the shifted title separator.
- Full native-enabled Release suite: **495 passed, 0 failed, 0 skipped**.
  Screenshots reviewed; formatting and diff whitespace checks pass. Windows x64
  Native AOT desktop publish passed without warnings; startup/normal close exited 0.
  README/architecture/testing notes updated. No audio/schema/dependency changes,
  physical audio I/O, commits or pushes.

## 2026-12-04 — Contain loud waveforms within the clip body

- Added an inset waveform-only drawing clip below the title separator and inside
  the outer borders for stored clips and live recording drafts. Bounded peak-column
  coordinates prevent extreme finite samples from creating oversized primitives.
  Normal waveform scale, audio samples/processing and editing behavior are unchanged.
- Preserved the previous uncommitted title-strip work. Added 6 rendered-pixel
  regression cases for over-full-scale positive/negative peaks (including finite
  float extremes), both themes, selection states, track heights and live recording.
  Checks verify title/separator/bottom-border preservation and visible body peaks.
- Full native-enabled Release suite: **491 passed, 0 failed, 0 skipped**.
  Reviewed loud-waveform screenshots; formatting and diff whitespace checks pass.
  Windows x64 Native AOT desktop publish completed without warnings, and startup/
  normal close passed with exit code 0. Updated README/architecture/testing notes.
- No audio data/schema/dependency changes, physical audio I/O, commits or pushes.
  Recording tests use fake hardware, not a physical microphone.

## 2026-12-03 — Distinct timeline clip title strips

- Added a 24-logical-pixel title strip to timeline clips with a subtly darker
  theme/selection-aware background and a thin horizontal separator. Moved label
  text from 8 to 4 pixels below the clip's top. Live recording drafts use the same
  presentation. Selection outlines, waveform geometry and move/trim regions remain
  unchanged; no project metadata or audio behavior changes.
- Added 4 rendered-pixel cases covering both themes/selection states and default/
  expanded track heights. Checks verify strip colors, separator, upper text pixels,
  title click selection, dragging, unchanged playhead and one-step movement undo.
  Reviewed screenshots; README/architecture/testing updated.
- Full native-enabled Release rerun: **485 passed, 0 failed, 0 skipped**.
  The initial run hit an existing Amplifier allocation-test failure; the complete
  rerun passed without changing audio code or that test.
- Formatting and diff whitespace checks passed. Windows x64 desktop Native AOT
  publish passed without warnings; startup and normal close exited successfully
  with code 0. No physical audio I/O, dependencies, commits or pushes.

## 2026-12-03 — Right-align plugin-manager footer buttons

- Right-aligned the Enable/Disable, Remove and Close button group, preserving
  order, spacing and the temporary Cancel scan action.
- Added right-edge alignment checks at 620/850/1100 logical pixels in both themes.
  All 8 targeted dialog/plugin-manager tests and formatting/whitespace checks pass.
- Updated the Windows x64 Native AOT desktop build successfully, without warnings.
  No behavior, schema, dependency, commit or push changes.

## 2026-12-03 — Plugin-list frame and restored location reservation

- Added a theme-aware one-pixel outer border around the plugin list.
- Restored dedicated location space below the list: an 8-pixel top gap and at
  least two 18-pixel lines, reserved even with no selection. Long file paths and
  actual failure diagnostics can grow rather than clipping.
- Normal selected entries now show only their file path below the list; enabled,
  disabled and missing-file status stay in the right-hand row column. Failed and
  unsupported entries retain useful diagnostic explanations.
- Preserved all pre-existing uncommitted shared-theme/list changes. Updated
  README, architecture/testing notes, UI regression checks and native smoke.
- Full Release suite with native fixtures: **481 passed, 0 failed, 0 skipped**.
  Updated cases verify the frame, restored reservation/top gap, ordinary-selection
  stability, blank-but-reserved cleared/empty state, path-only enable/disable/
  missing details, preserved errors and unchanged project/files at 620/850/1100 px.
- Reviewed light/dark framed-list screenshots. Solution/smoke formatting and diff
  whitespace checks passed. Desktop/smoke Windows Native AOT publishes and native
  plugin/package smoke passed, including frame/path/reservation assertions.
  All 3 published scan-helper tests and desktop startup/normal close passed
  (exit code 0). No schema/dependency changes, physical audio I/O, commits or pushes.

## 2026-12-03 — Shared dialog backgrounds and plugin-manager list/footer

- Implemented the requested cross-dialog dark-mode and plugin-manager refinements.
  Started with a clean working tree.
- Added a shared dynamic DialogBackground resource and app-wide `:is(Window)`
  background style covering derived XAML windows and code-created confirmations.
  Dark mode matches the inspector's gray; light mode retains white backgrounds.
  Explicit main/editor surfaces retain their own brushes. The package manager's
  override now uses the same shared resource. Native system pickers and embedded
  vendor interfaces remain OS/vendor styled.
- Plugin rows now have theme-aware bottom dividers, a wrapped name/format/vendor
  column and a bounded, right-aligned status column. Failed/unsupported/missing/
  disabled/enabled states stay distinct; complete path/error diagnostics remain
  available below the list when selected.
- Removed empty selection-detail space and vertical margins between the list and
  footer. The footer orders selected details, existing scan/status guidance, then
  installation/compatibility guidance and actions. Moved the old top guidance to
  that bottom note and removed its separate-process implementation sentence.
  Scanning, cancellation, registration and installed files are otherwise unchanged.
- Updated README, architecture/testing guidance and Native AOT smoke.

### Verification

- Full Release suite with native fixtures: **481 passed, 0 failed, 0 skipped**,
  no warnings/errors. Added 8 cases spanning shared/live dark/light backgrounds,
  plugin/package managers, sample-rate/export/save-package dialogs, generic and
  actual package/export confirmations, About/shortcuts, and explicit surface
  preservation. Plugin UI cases cover long names, all row states, aligned columns,
  dividers, footer geometry/order, selection, toggle/remove and empty states.
- Reviewed light/dark plugin-manager screenshots at 620/850/1100 logical pixels.
  Formatting and diff whitespace checks passed.
- Windows x64 desktop and smoke Native AOT publishes passed without warnings.
  Native smoke verified the refined plugin rows/status/footer alongside existing
  VST2/VST3 editor/state/processing and package-window flows. All 3 native tests
  passed with the published scan helper; desktop startup/normal close exited 0.
- No dependencies, schema changes, app network/browser actions, physical audio
  playback/capture, commits or pushes. Vendor/non-Windows/high-DPI acceptance
  remains manual.

## 2026-12-03 — Package editor theme, frame and immediate-add menus

- Implemented the latest two `TODO.txt` points without modifying the file.
  Started from a clean working tree.
- The Edit Effect Package window now uses dynamic EditorPanel/EditorText resources
  to match the main inspector, including dark gray rather than black and later
  theme changes. Standard-themed dropdowns/buttons retain the app's button colors.
- Added a bordered effects-inspector area. Replaced the separate selection/add
  controls with side-by-side Add Effect and Add Plugin dropdown menus directly
  below Description. Choosing an item immediately adds one independent draft
  effect. Only built-ins and available registered plugins are offered; no packages.
- Plugin choices refresh on menu opening and resolve current registry identity/
  availability before executing. Empty availability shows a disabled explanation.
  Stale choices cannot load a plugin that has since been disabled or removed.
- Moved Undo/Redo to the bottom left, with Cancel/Save package aligned right.
  History button availability follows the detached draft. Validation/plugin errors
  remain visible above the footer only when present. Existing Save confirmation,
  cancellation, project/library isolation and native plugin ownership are unchanged.
- Updated README, architecture/testing guidance and native package smoke.

### Verification

- Full Release suite with native fixtures: **473 passed, 0 failed, 0 skipped**,
  no warnings/errors. Added 9 cases for light/dark and dynamic theme/color matching,
  400/560/900-pixel geometry, frame/footer layout, immediate keyboard menu selection
  for every built-in, history/isolation, empty/refreshed/stale plugin menus, menu
  Escape, Save/Cancel and validation. Updated the manager's New/Edit integration.
- Reviewed light/dark package-editor screenshots at narrow/default/wide sizes.
  Solution/smoke formatting and diff whitespace checks passed.
- Windows x64 desktop and smoke Native AOT publishes passed without warnings.
  Native smoke verified immediate built-in and real VST3 menu insertion, frame,
  Undo/Redo, numeric entry/clamping, Save and independent applied instances, plus
  existing VST2/VST3 editor/state/processing and package-manager checks.
- All 3 native tests passed with the published scan helper. Published desktop
  startup and normal close passed with exit code 0.
- No dependencies, schema changes, network/browser actions, physical audio
  playback/capture, commits or pushes. Vendor/non-Windows/high-DPI acceptance
  remains manual.

## 2026-12-03 — Divider-aligned drag hints and typed-value clamping

- Implemented both latest `TODO.txt` points, leaving that file unchanged.
- Drag hints now cover the exact destination divider bounds at root/package
  boundaries instead of floating along header edges. Added a start divider below
  package descriptions, also present in empty packages. The root start divider is
  available in property-free draft inspectors as well as below Global properties.
- Root/package top, middle and bottom positions use the same boundary resolution
  as the committed move. Package border highlighting remains. Collapsed packages
  append using their visible outer end divider without opening their contents.
  Hint bounds are clipped to the scroll viewport, not pinned to its edges when
  their divider is offscreen. Drag cancellation, history and membership are unchanged.
- Finite typed values outside a parameter's range now clamp to the nearest limit
  in displayed units before conversion and commit on Enter/blur. Nonnumeric and
  non-finite input remains invalid; Escape/stale-edit/no-op guards remain intact.
  Direct model setters retain validation. Each applied clamp is one undoable edit.
- Updated README, architecture/testing guidance and Native AOT smoke.

### Verification

- Full Release suite with native fixtures: **464 passed, 0 failed, 0 skipped**,
  no warnings/errors. Added 29 cases (replacing 2 old range-rejection cases) for
  divider drops and clamping of every built-in parameter in clip/track/root/package
  scopes, plus extreme finite values, Escape and blur. Existing 20 root/package
  pointer cases now assert exact divider/guide coordinates and dimensions.
- Reviewed divider-guide and package-start screenshots in both themes, including
  200/310/520-pixel inspector geometry. Formatting and diff whitespace checks passed.
- Desktop/smoke Windows Native AOT publishes passed without warnings. Native
  VST2/VST3 window/state/processing and package smoke passed, including numeric
  clamping and the property-free draft's start divider. All 3 published scan-helper
  tests and desktop startup/normal close passed (exit code 0).
- No dependencies, project/library schema changes, physical playback/capture,
  commits or pushes. Non-Windows/vendor/high-DPI gesture acceptance remains manual.

## 2026-12-03 — Inspector exact values, package spacing and plugin host padding

- Implemented all five latest `TODO.txt` requirements without changing the file.
  Started with a clean working tree; prior manager/panel changes were already present.
- Package effect bodies now remove their horizontal inset so child dividers reach
  the box's inner edges. Effect editors retain their own padding. Added 4 logical
  pixels between collapse/enable controls and 6 between package actions/remove.
- Added the AOT-safe `IEffectNumericParameter` / `EffectParameterValue` path for
  all built-in effect numbers. Click/tab selects a unit-aware numeric entry:
  dBFS converts to amplitude, percentages to stored fractions, and other units
  remain unchanged. Exact typed values bypass slider tick rounding while retaining
  existing bounds, finite-float storage, guarded edits and graph preparation.
- Enter/blur applies one edit; Escape discards. Invalid Enter marks the field,
  invalid blur restores its value, and current/invariant culture parsing rejects
  non-finite/out-of-range text. Untouched focus does not change precise values.
  External revisions, stale targets and detachment cancel pending text. Display
  formatting retains extra precision where useful; slider stepping is unchanged.
- Removed built-in explanatory footer paragraphs; package descriptions, plugin
  availability/status and amplifier's numeric multiplier readout remain.
- Plugin hosts now use matching 8-pixel top/side padding and a bold "Note: " prefix.
  Footer spacing is 4 pixels, with hidden empty error space. Native host content
  wraps the note to the actual interface width. Clearing the default fixed window
  dimensions also eliminates the oversized gutters around smaller native UIs.
  Generic plugin controls share the padding; Apply/Cancel/state behavior is unchanged.
- Updated README, architecture, testing guidance and native plugin/package smoke.
  No dependencies or schema versions changed; no app network/browser actions added.

### Verification

- Full Release suite with native fixtures: **437 passed, 0 failed, 0 skipped**,
  no warnings/errors. Added 39 cases covering all built-in values at root/in
  packages and clip/track scopes, exact/display-unit conversion, range/non-finite
  guards, culture, click typing, Enter/blur/Escape, untouched focus, repeated entry,
  stale edits, single-step history, divider geometry, header gaps and removed text.
- Reviewed light/dark inspector screenshots at 200/310/520 logical pixels.
  Solution and separate smoke formatting checks and diff whitespace checks passed.
- Windows x64 desktop and smoke Native AOT publishes passed without warnings.
  Native VST2/VST3 checks verify equal top/left/right padding, bold note, compact
  footer, attachment, Apply/Cancel, state restore and processing. Package smoke
  also verifies exact number entry in the detached editor under Native AOT.
- All 3 native tests passed using the published scan helper. Published desktop
  startup and normal close passed with exit code 0.
- No physical audio playback/capture, commits or pushes. Other vendor interfaces,
  platforms and DPI/monitor-transition acceptance remain manual.

## 2026-12-03 — Package manager headings and compact footer

- Implemented the three additional `TODO.txt` points without modifying that file
  or discarding the previous, uncommitted UI work.
- Removed the repeated package-name section from the details pane. Added bold
  "Description:" and "Effects:" headings above their existing content, retaining
  the separating rule and numbered effect/bypass formatting. Empty selection
  shows its message in the description instead of a redundant name header.
- Vertically centered the left-aligned selected-package action group within its
  header. Put the note and right-aligned Close button in one vertically centered
  footer row. Hidden empty status text no longer reserves blank error space;
  actual errors still appear above the footer.
- Updated geometry/content/error regression checks and added minimum-size,
  long-description/effect-list scrolling cases in both themes. Native package
  smoke checks the headings and shared footer. README/architecture/testing updated.
- Full Release suite with native fixtures: **398 passed, 0 failed, 0 skipped**,
  without build warnings. An initial run also hit an existing playback clock
  equality timing failure; the subsequent complete run passed without changing
  that test or audio behavior.
- Reviewed light/dark manager screenshots at 700/900/1200 logical pixels.
  Solution/smoke formatting checks passed. Desktop and smoke Windows Native AOT
  publishes, native plugin/package window smoke, all 3 published scan-helper
  tests, and desktop startup/normal close passed (exit code 0).
- No project/library schema, effect behavior or dependencies changed. No physical
  audio playback/capture, commits or pushes. Non-Windows/high-DPI acceptance remains manual.

## 2026-12-03 — Resizable side panels and package manager layout/order

- Implemented the latest `TODO.txt` requirements, leaving that file unchanged.
  Inspector maximum is now 1200 logical pixels (existing 200 minimum retained);
  track controls resize from 200 to 1000 with a full-height draggable/keyboard
  divider. Window-space constraints preserve room for the timeline, synchronize
  ruler/track/scrollbar columns, and restore requested widths after resizing.
  Default timeline origin remains 228. Width changes are session-only, not edits.
- Extracted the manager into dedicated layout/drag files. New/Import sit top left,
  library Undo/Redo top right; search aligns with the left list and selected-item
  Edit/Export/Duplicate/Delete with the right details. One border encloses both
  panes; thin rules separate rows and detail name/description/effects. The fixed
  explanatory note starts with "Note: "; Close is below it. Errors are separate.
- Added stable-ID list dragging with insertion guide, source shading and edge
  scrolling. Saved array order also drives Add Effect Package menus. Filtering
  inserts relative to visible entries while retaining hidden-entry relative order.
  Escape, capture loss, outside drops, filter/revision changes, deactivation and
  closing cancel pending gestures. Refresh/history retains selection by ID.
- `EffectPackageLibrary.MoveBefore` uses existing atomic publication and separate
  library history: one persisted step, no project changes or nested packages.
  Invalid/no-op IDs do nothing; failed writes preserve disk/live order and history.
  No schema version changes, dependencies, network or browser actions.
- Updated README, architecture, testing guidance and Native AOT package smoke.

### Verification

- Full Release suite with native VST fixtures: **396 passed, 0 failed, 0 skipped**.
  Added 18 cases covering layout/themes, saved ordering/history/no-ops, filtered
  pointer moves, cancellation/capture/closing, edge scrolling, failed writes/error
  presentation, menu refresh, selection/project isolation, and side-panel bounds,
  synchronized columns, keyboard control and temporary-size restoration.
- Reviewed manager screenshots in light/dark themes at 700/900/1200 logical pixels.
- Solution and separate smoke formatting checks and diff whitespace checks passed.
- Windows x64 desktop and plugin smoke Native AOT publishes passed without warnings.
  Native VST2/VST3 window/editor/state/processing smoke and package manager
  order/persistence/undo/note checks passed. Published scan helper passed all
  3 native tests; desktop startup and normal close exited successfully with code 0.
- No physical audio playback/capture was performed. Non-Windows/high-DPI physical
  gesture acceptance remains manual. No commits or pushes created.

## 2026-12-02 — Effect Packages

- Implemented the specification in `TODO.txt` without changing that file. Started
  from a clean working tree; no additional third-party runtime dependencies.
- Added Effects-menu package application, selective Save current effects, and a
  local package manager with search, New/Edit, duplicate, delete, import/export
  and independent session-local library undo/redo. Saving a chain never silently
  restructures its clip/track. Imports assign new IDs rather than replacing entries.
- Added named, expanded-by-default grouped inspector sections containing the
  existing typed built-in/plugin editors. Group bypass preserves child flags;
  child arrows reorder inside a group, header dragging reorders the whole group.
  Counts/Modified remain visible while collapsed. Existing collapse, live-preview
  cancellation, removal and undo/redo semantics are preserved.
- Added explicit reset/save-as-new/update-saved/ungroup/remove actions. Reset and
  saved replacement require confirmation. Library changes do not rewrite applied
  configurations; duplicate applications and clipboard/split copies edit independently.
  Ungroup preserves effective bypass and processing order.
- V8 projects embed each applied package's metadata, saved baseline and current
  leaves. Older v1–v7 files migrate in memory. Packages retain missing-plugin
  settings/position; library deletion does not break applied copies. Reset uses
  the current library definition if present or the embedded baseline otherwise.
  Nested packages and invalid/duplicate scoped wrapper identities are rejected.
- Flatten enabled groups only while preparing graphs, preserving leaf references,
  normalizer prefix analysis and live processor-state handoff. Plugin-containing
  packages reuse the latency-compensated preparation cache. No package allocations,
  library I/O, UI work or extra locks enter the audio callback.
- Added source-generated, versioned package JSON and atomic write-before-publication
  for library state/history and exports. Corrupt libraries are reported and not
  overwritten; invalid imports/failed writes leave definitions/history intact.
  Package/project metadata remains capped at 16 MB. Export includes plugin
  references/state only, not executable paths or plugin binaries.
- Library editing uses an isolated draft with existing inspector templates;
  Cancel discards it, and no audio device is opened for package editing.
  All app package operations are local, with no network/browser capability.
- Updated README, architecture, roadmap and acceptance documentation.

### Verification

- Full Release suite with actual native VST fixtures and the published AOT scan
  helper: **348 passed, 0 failed, 0 skipped**, no build warnings/errors.
- Added 38 package cases covering domain validation/order/group bypass, independent
  instances, child/root history and real pointer dragging, stable child UI state,
  stale/removed commands, confirmation/draft/manager/save-selection flows, library
  history/import/export/failure isolation, missing plugins/state round trips,
  v1/v6/v7 migration, normalizer prefixes, callback allocation/state handoff,
  live publication, rate history, clipboard/split and WAV parity.
- Windows x64 Native AOT desktop publish passed without warnings; startup and
  normal close passed with exit code 0.
- Extended the Native AOT real-window smoke test: package library import/export,
  embedded project/native state, grouped controls, detached editor and manager,
  reset without a library entry, ungroup and undo all passed. Existing native
  VST2/VST3 editor/state/processing smoke checks also passed.
- Solution and standalone smoke-project formatting checks and whitespace checks
  passed. Inspected grouped clip/track sections in dark/light themes and the
  management window captures under ignored test `ui-artifacts/`.
- The machine had SDKs 9 and 11 but no compatible .NET 10 SDK. Installed SDK
  10.0.404 into the approved temporary workspace for verification; did not change
  `global.json`, the target framework, or system SDK installation.
- No physical playback/capture was started. Vendor-specific plugin/high-DPI and
  non-Windows acceptance remains manual. No nested packages in this release.
  `TODO.txt` unchanged; no commits or pushes created.

## 2026-12-03 — Package inspector presentation and cross-container dragging

- Implemented the new UI requirements in `TODO.txt` without changing the file.
  Started from a clean working tree.
- Moved enable/bypass checkboxes into every effect/package header, between the
  collapse arrow and name, with accessible enable/bypass hints. They remain
  available while collapsed and cannot initiate a header drag. Packages now also
  expose the ordinary remove button alongside their actions menu.
- Added a theme-aware bordered package container and smaller description strip
  beneath its main header. Child sections use the same header/editor presentation
  as standalone effects. Removed child ordering arrows and the redundant bottom
  Add effect button; Add remains in the actions menu.
- Added header dragging within packages and between root/package/package scopes,
  including empty and collapsed targets. Interior/middle-header drops target
  membership; the left gutter and header edges target root positions. Indented
  insertion guides and a highlighted target border distinguish the destination.
  Whole packages remain top-level and cannot nest.
- Added atomic `EffectChainMoves` source removal/destination insertion through
  the existing prepare-before-history path. Each move is one undoable edit;
  invalid/stale/no-op moves preserve the original chain. Preview cancellation,
  group/individual bypass, live playback device/cursor, failure isolation,
  Escape/capture loss/outside/hidden-view and target/chain cancellation are retained.
- Reconciled editors across the whole target tree rather than separate root/child
  pools. Reparenting retains the exact editor, immutable leaf/settings, collapse
  state, current scope/index and guarded edit/remove/plugin commands through undo.
  Moving out of a disabled group leaves its bypass scope without rewriting the
  effect's own enable flag.
- New exports use Audio package (`.audiopack`) in the save picker. Import continues
  accepting legacy `.audionest-effects` / JSON files. Schema/project versions stay
  unchanged; no installed library/project files are rewritten by this UI change.
- Updated README, architecture, manual acceptance and the native package smoke.
  No new dependencies or app network/browser capabilities.

### Verification

- Full Release suite with native VST fixtures: **378 passed, 0 failed, 0 skipped**,
  no build warnings/errors. Added 30 refinement cases covering geometry/collapse/
  header interaction, real pointer moves in both scopes, empty/collapsed targets,
  cancellation/staleness, identity/settings/history, bypass/device/cursor,
  boundary validation/no nesting, failed-transfer preparation, queued previews,
  `.audiopack` exports and legacy imports.
- Inspected dark/light package boxes, description strips and header toggles at
  200/310/520-pixel inspector widths under ignored test `ui-artifacts/`.
- Windows x64 desktop and smoke Native AOT publishes passed without warnings.
  Native smoke verified `.audiopack` import/export, native plugin/project state,
  grouped controls and identity-preserving reparenting, draft/manager windows,
  reset/ungroup/undo, plus existing VST2/VST3 editor/state/processing checks.
- Published AOT scan helper passed all 3 native tests. Desktop startup and normal
  close passed with exit code 0. Solution/smoke formatting and whitespace checks passed.
- No physical playback/capture was started. Vendor/native high-DPI and non-Windows
  gesture acceptance remains manual. No commits or pushes created.

## 2026-11-21 — Align default inspector and meter dividers

- Changed the default inspector width from 280 to 310 logical pixels in XAML
  and its remembered startup width. This matches the 300-pixel meter column
  plus the toolbar's 10-pixel right padding, aligning the two 5-pixel dividers.
  Both remain independently resizable; responsive hiding/width restoration is unchanged.
- Added layout regression cases at 1100, 1280 and 1920 pixels, checking exact
  divider alignment and independent inspector resizing.
- Full Release suite with native fixtures: **310 passed, 0 failed, 0 skipped**.
  Formatting and diff whitespace checks passed. `TODO.txt` unchanged;
  no commits or pushes created.
