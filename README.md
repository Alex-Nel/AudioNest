# AudioNest

A C# / Avalonia audio editor foundation with non-destructive multitrack editing.
SoundFlow + MiniAudio handles native audio I/O; its FFmpeg adapter adds codecs.
Both stay behind replaceable hardware contracts.

## Run

Install the **.NET 10 SDK**, then:

```sh
dotnet restore AudioNest.sln
dotnet run --project src/AudioNest.Desktop
```

Windows, macOS, and Linux are the intended desktop targets. Windows x64 has been
built and tested locally; the CI matrix is provided for the other platforms.
Linux needs Avalonia's normal desktop dependencies and a usable audio backend.
Microphone capture needs OS permission and an available default input device.

## MVP workflow

1. **Import audio** (WAV, MP3, AAC/M4A, OGG, FLAC), or **Record** to see a growing
   waveform draft, then **Stop** to finalize the take.
2. Add stereo/mono tracks from **Edit**, or right-click empty space below the track
   headers. In the selection tool (**V**), drag clip centers to move them and edges
    to trim. **Left Shift + click** adds/removes clips from the selection; drag a
    selected clip's center to move the group. **Click/drag the time ruler** to position the playhead;
   clip and track-header clicks do not seek. Use the magnifier buttons or **Fit**.
3. Press **S** to split the primary clip at the cursor, **Delete** to remove selected clips,
   and use **Undo / Redo** as needed. To remove an interior segment, split at
   both ends, select the middle clip, and delete it. Deletion does not ripple.
   The razor tool (**C**) splits directly where a clip is clicked, without seeking.
4. Use track-header **Mute / Solo**, the volume and stereo-balance sliders,
   and **×** beside the name (undoable track deletion). Clip effects are in the inspector; all
    click a clip or track header, then use **Effects → Add…** to append an effect
    to that target. Split first to process a segment.
   Track controls update the playing mix without stopping or reopening the output.
5. **Save** a `.audionest` project; **File → Export…** opens destination/Browse and
   format options for MP3, WAV, AAC, OGG, or FLAC. MP3 is selected by default,
   with a suggested filename of `Mixdown.mp3`.
   Export renders the same stereo mix as playback.

**Space** toggles playback, **Home / End** skip to the start/end, **Ctrl/Cmd+S** saves,
**Ctrl/Cmd+Shift+S** saves as, **Ctrl/Cmd+Z** undoes, and **Ctrl/Cmd+Shift+Z**
or **Ctrl/Cmd+Y** redoes.
In the editor, **Space** controls transport rather than activating a focused
button or checkbox; text fields still accept spaces normally.
**Ctrl/Cmd+C / X / V** copy, cut, and paste selected clips; keyboard/menu paste
uses the selected track and playhead. Right-click paste/split uses the clicked time.

### Editor UI

- **File / Edit / Effects / Tools / Help** group the available operations.
  macOS exports these to its native menu bar; other platforms use an in-window
  menu, with the same commands and enabled states.
- **Help → Keyboard shortcuts** lists each keyboard/mouse shortcut on its own
  row, with aligned gesture, hyphen and action columns (Ctrl on Windows/Linux,
  Cmd on macOS). General usage notes are not included.
- **Help → About AudioNest** shows the supplied high-resolution logo, application
  name and tagline. The original artwork in `icons/` is embedded for window/taskbar
  icons and the Windows executable; it is not required beside a published build.
- The application starts **maximized**, with its normal OS title bar. Restore it
  with the usual window controls.
- One grouped toolbar provides icon-only play (green), pause, stop, skip-to-start,
  skip-to-end, and record (red), followed by import, selection/razor, snap, zoom,
  and fit controls. Skip buttons are adjacent and toolbar buttons share a 42×42 size.
  Tooltips and accessibility labels identify the icons.
- Magnifier buttons zoom around the playhead, preserving its screen position when
  visible, or bringing it into view when not. **Left Alt + mouse wheel** instead
  keeps the timeline time under the **mouse pointer** anchored.
  Unmodified wheel scrolling navigates the timeline. **Left Shift + ruler drag**
  magnetically snaps the cursor to clip starts/ends on any track within eight pixels.
  The playhead otherwise moves freely, regardless of the Snap toggle.
- **Snap** magnetically aligns moving clips and resized clip edges with the playhead
  or other clip boundaries on **any track**, within eight screen pixels.
  **Left Shift temporarily inverts Snap** during either move or resize: Snap on
  becomes free editing; Snap off becomes snapping. Right Shift does not invert it.
  Shift-click still adds/removes selection; Shift-drag keeps the selected group.
  The existing **Alt** bypass still forces free editing. Resizing always respects
  source limits and keeps at least one frame, even when snapping.
- Dark mode is the startup default. Toggle **Tools → Dark mode** off for light mode.
  The light-mode clip canvas uses a soft gray background; track headers are unchanged.
  App-owned dialogs share the inspector's gray background in dark mode; their
  existing light backgrounds are retained. Native system file pickers use OS styling.
  Theme, mouse tool, and snapping preferences are session-local, not project edits.
- The timeline fills the available viewport; the track headers stay pinned during
  horizontal scrolling and the ruler stays pinned during vertical scrolling.
  Clips have a subtly darker title strip with a thin separator above the waveform;
  the label sits near its top edge in both themes and selection states.
  The visible gaps above and below clips match across stacked tracks.
  Waveforms stay within the body below that strip, even for over-full-scale peaks;
  visual clipping does not change the underlying audio.
  Below 1100 px window width, the inspector hides to give the timeline room.
  Timeline editing/effects remain available through the menus. At wider sizes, drag its left
   divider to resize it (200–1200 px, subject to available space); that width is retained during the session.
   Drag the track controls' right divider to resize their width (200–1000 px), or
   focus it and use Left/Right. Temporary window constraints do not erase either
   width preference; space remains reserved for the timeline.
   **Clip Inspector / Track Inspector** has compact global properties and individual effect
  editors, separated by edge-to-edge, high-contrast 5 px lines rather than boxes.
  Each effect has a shaded header with an expand/collapse arrow, enable/bypass
  checkbox and name on the left, and its remove button on the right.
- The compact status bar shows playhead time to six decimal places plus the exact
  project-frame index. Its left side identifies the selected track and clip;
  operation errors and recording/busy state remain visible.
  Playback position is device-frame-driven, not timer-driven.
- Track volume is a linear amplitude multiplier: **0** is silence, **1** is
  unchanged, **2** is twice the amplitude (+6 dB). A slider drag previews its value
  and commits on release/capture loss as one undo step. Volume and pan use **5%**
  increments; pan ranges from −1 to +1.
  Track volume is independent of ordered Gain effects. Existing saved volume above
  2× is preserved and labeled; moving the volume
  slider chooses a new value within 0–2×.
  Slider drags preview the live mix before committing on release.
- Track pan is **stereo balance**: center leaves both channels unchanged; moving
  toward one ear attenuates the opposite channel. It is saved with the project
  and used identically in playback and every export format. Mono tracks cannot pan.
- Right-click an existing track header to **Rename track…** (undoable and saved).
  The same menu offers **Delete track**; the × button does the same operation.
   Drag the header's full-width bottom border to resize that row between
  **164 and 600 px**. Track heights are session-local and do not dirty the project.
- Two toolbar meters show actual timeline output (speaker) and microphone
  input (microphone), with dBFS readouts and peak decay. Input is metered **only
  while recording**: startup does not open or monitor the microphone.
  These are peak meters, not RMS/perceived-loudness or LUFS analysis.
  Their section defaults to 300 px wide; each meter is 10 px tall with space between.
  Drag the divider beside this section to resize it (140–360 px, subject to window size).

### Editing behavior

- The inspector begins with permanent **Global properties** for the primary clip:
  name, mute, lock, timeline-start text, volume, and pan. Valid text changes apply
  immediately, without an Apply button; invalid input shows an error and leaves
  the project unchanged. Length/source offset are read-only; trim in the timeline
  to change the source region.
- Click a track header to switch to **Track Inspector**: editable name, a two-sided
  **Mono / Stereo** channel selector, and track effect sections. Mute, solo, volume
  and pan remain in the timeline track header, without inspector duplicates.
  Switching channels is undoable and non-destructive: Mono averages source channels
  and centers output; Stereo uses the original channels and saved pan settings.
  Mono source recordings do not gain stereo information. The selector is disabled
  during recording or busy operations. It has no timeline-start or lock control.
  Clicking empty timeline/header space clears focus and shows empty,
  disabled clip properties. The last track may still be remembered as an import/
  paste destination; that does not make it an effect target.
- Clip mute/volume/pan are independent of track controls. Volume is 0–2× and pan
  is stereo balance from −1 to +1, both stepped by 5%. Sliders preview live audio
  and commit one undo step per drag. Mono tracks disable clip pan and ignore saved
  clip/track pan so output remains centered.
- **Locked** prevents timeline/track movement, start-field edits, and edge trimming.
  A selected group containing a locked clip stays anchored as a whole. Explicit
  split/delete and clipboard operations remain available; split/pasted clips retain
  their mute/lock/volume/pan. Unlock before repositioning a pasted locked clip.
- Each clip/track effect has its own section, in processing order, with parameter controls,
  an Enabled/bypass checkbox, and a remove button. Use the **Effects** menu to
  **add** Gain, Compressor, Limiter, Normalizer, Noise Reduction, Amplifier, Reverb,
  Echo, or Distortion to the focused clip/track.
  Each click appends an independent instance with defaults; with nothing focused,
  these menu items are disabled and cannot edit anything. Global volume is applied
  before the corresponding effect chain and combines
  with any existing gain effects. Parameter drags preview audio and commit one undo
  step. Removing/bypassing/editing a section affects only that effect instance.
- **Click a built-in effect's displayed number** to type an exact value in the
  shown units: amplitude multiplier, dB/dBFS, milliseconds/seconds, ratio, or percent.
  Type just the number (e.g. `-6` for −6 dBFS or `33.3` for 33.3%).
  Enter or leaving the field commits one undoable edit; Escape cancels. Finite
  values outside the allowed range clamp to its nearest limit. Invalid/non-finite
  input cannot change the project. Typed values are
  not rounded to slider ticks; sliders retain their normal stepped behavior.
  The short explanatory paragraphs have been removed from built-in sections.
- Effects start **expanded**. Click their header arrow to hide/show the properties;
  the header stays visible. Collapse state is session-local UI state, remembered
  per target/effect through edits, reordering, selection changes, and undo/redo.
  It does not dirty the project and resets on New/Open.
- **Drag an effect header** to change processing order within its clip/track.
  The destination divider turns blue; long inspectors scroll when dragged near an
  edge. Dropping commits one undoable change and updates live audio without
  stopping playback. Arrow/remove buttons and property controls do not start
  reordering. Escape, capture loss, dropping outside the inspector, or changing
  the target/chain cancels the drag. Effect order is saved with the project.

### Built-in effects

- **Gain:** amplitude multiplier, initially 1×.
- **Compressor:** stereo-linked peak compression, initially −18 dB threshold, 4:1
  ratio, 10 ms attack, 100 ms release, 0 dB makeup. All five parameters are editable.
- **Limiter:** stereo-linked sample-peak ceiling, initially −1 dBFS and 50 ms
  release. Attenuation is instantaneous; release recovers smoothly. It has no
  lookahead/latency and is not a true-peak/inter-sample limiter.
- **Normalizer:** non-destructive sample-peak normalization, initially −1 dBFS.
  It measures the full clip source region or overlapping track mix **at that point
  in the effect chain**, including global volume and preceding effects. One fixed
  gain is then used for playback/export, preserving relative dynamics; silence
  stays silent. This is **not** automatic gain riding or RMS/LUFS normalization.
  Later effects/pan can still change the resulting peak.
- **Noise Reduction:** real-time multiband suppression with a manually adjusted
  noise-floor reference (default −45 dBFS), reduction depth (12 dB), attack (5 ms),
  and release (100 ms). It attenuates quiet frequency bands while louder bands stay
  open, rather than simply muting the whole signal between words. Stereo channels
  share each band's gain; 0 dB reduction is transparent. It introduces no buffered
  latency or added output tail.
  This is a basic frequency-selective downward expander, **not** learned-profile,
  AI, or FFT spectral denoising. It can reduce quiet wanted detail/color transients;
  set the floor conservatively and compare with bypass on representative material.
- **Amplifier:** clean dB-based boost/attenuation, default **+3 dB**, adjustable
  **−60 to +36 dB**. It is independent of global volume and the multiplier-based
  Gain effect. It does not automatically normalize, limit, or simulate amp distortion;
  put a limiter after it when stronger boosts need peak control.
- **Reverb:** algorithmic room ambience, with approximate low-frequency decay
  **0.2–10 seconds** (default 1.5 s), high-frequency damping **0–95%** (50%), and
  wet mix **0–100%** (25%). Uses damped comb/allpass delays, not convolution or
  an impulse-response loader. Stereo channels remain independent.
- **Echo:** same-channel repeating delay, **10–2000 ms** (default 250 ms), feedback
  **0–90%** (35%), and wet mix **0–100%** (25%). Zero feedback gives one repeat.
  Feedback tails drain to approximately −80 dB or a **30-second maximum**, whichever
  comes first; extreme settings can end audibly at that cap.
- **Distortion:** symmetric soft saturation with drive **0–36 dB** (default 12 dB),
  wet output trim **−36–0 dB** (−6 dB), and wet mix **0–100%** (100%).
  Output trim affects only the distorted signal; 0 dB drive still soft-clips.
  This is not an amp/cabinet model and is not oversampled, so high drive can alias.
- Existing projects' **Hard limiter** sections remain their original hard clippers.

All three new effects are transparent at 0% wet mix. Echo/reverb have no added dry
latency. **Clip effects stop at the clip edge** (including after a trim); use track
effects to let echoes/reverb ring into gaps. **Track tails stop at the project end**:
playback/export duration is not extended automatically. Reverb has a bounded tail
of twice its decay setting plus 0.1 s. Keep trailing timeline space when needed.
Unchanged delay state survives live mix edits; edited/bypassed effects and seeks
start fresh, without pre-roll or crossfades. Feedback/reverb can raise peaks; use a
subsequent limiter or reduce volume to avoid the final safety clamp.

Normalization analysis happens during graph preparation, not in the audio callback.
Unchanged audio inputs reuse cached peaks (including when renaming or changing only
the target peak). Audio-affecting edits can require another scan; large/dense sessions
may take noticeable preparation time. Progress/cancellation/background analysis UI
is not yet implemented. No source audio is rewritten.

- Edge trimming is non-destructive and source-bounded. Expanding reveals the
  original audio and waveform; it never repeats, stretches, or invents samples.
  At least one source frame remains. One completed trim drag is one undo step.
- Right-click a clip for cut/copy/paste, split-here, and track mute. Empty space
  within a track offers paste (when available) and mute; empty header-column space
  offers stereo/mono track creation. Menus separate related action groups.
- The internal clipboard holds the **selected group**, including source regions,
  effects, relative timing, and relative track offsets, and survives project changes
  within the same app session. PCM is shared, not duplicated. Paste creates fresh
  clip identities and any missing destination tracks in one undoable edit.
  This is not an OS audio clipboard; cross-project paste requires matching project
   sample rates (new projects default to 48 kHz; use Edit → Project sample rate to change it).
- Stereo tracks retain both channels. Mono tracks non-destructively average L/R
  before clip effects and feed that mono signal to the stereo output, with the
  track's normal gain. Mono is recentered after track effects and ignores saved pan.
  Waveforms reflect the same downmix, including anti-phase
  cancellation. Moving a clip back to stereo restores its original channel data.

### Files and safety

- Edits change clip metadata; source audio is never rewritten.
- **Edit → Project sample rate…** opens an editable dropdown with popular rates
  such as 44.1/48/96 kHz. Type a custom whole-number rate from **8,000–192,000 Hz**
  (for example `12345`, `44100 Hz`, or `44.1 kHz`).
  Changing it pauses playback, decodes original media at the new rate, and
  preserves clip timing/source regions and cursor time to the nearest sample;
  this is not a speed/pitch effect. Very short clips retain at least one frame.
  The change is one undoable edit; undo/redo restores matching audio buffers.
  Decode/validation/analysis failures leave the current project unchanged.
  Recording and other project edits are disabled during conversion. New playback,
  recording, imports, and exports use the chosen rate.
  Original files are untouched; converted in-memory buffers are retained for
  undo until New/Open, so trying many rates can increase RAM use. Clipboard audio
  stays in its copied rate: paste requires a matching project rate, or copy again.
- Imports and takes are retained in the app-local `AudioNest/Media` working folder
  (`%LOCALAPPDATA%\AudioNest\Media` on Windows).
- A save creates **both** `Session.audionest` and `Session.audionest.media/`.
  **Keep and move these together.** Media paths in the JSON are relative, and
  files are deduplicated by SHA-256 within that project's media directory.
- Save As creates its own media directory. Repeated saves do not delete unused
  media. Save metadata and exports are published via same-directory replacement.
- Missing/changed-length media or unsupported project versions fail with an error,
  without replacing the current session. Autosave/recovery UI and garbage
  collection are not implemented. Back up valuable recordings.
- New saves use project format **v8**, including embedded applied effect packages.
  V1/v2/v3/v4/v5/v6/v7 projects upgrade in memory, preserving existing
  ordered Gain/Hard limiter effects and adding unity track volume; older clip/layout
  defaults remain neutral. Their files are not rewritten until Save. Older AudioNest
  versions reject v8 rather than silently ignoring these audio semantics.

## Effect Packages

- **Effects → Add Effect Package** appends a saved chain to the focused clip or
  track as a named group. Applying it again creates another independent copy.
  Existing effects are never replaced.
- A package starts expanded. Its header shows its name, effect count, and
  **Modified** when its child settings/order/membership differ from the saved
  configuration. Collapse is UI-only. Group **Enabled** bypasses all its effects
  without changing their individual bypass checkboxes or marking the group modified.
- Existing effect controls and plugin-interface buttons work inside packages.
  Packages have a visible container and a smaller description strip beneath the
  main header. All enable/bypass controls stay in their headers when collapsed.
- **Drag effect headers** to reorder within packages or move effects into/out of
  them, including between packages. The destination divider and package border
  highlight for an inside-package drop. Packages have a start divider below their
  description, matching the root chain's divider below Global properties.
  The middle of a collapsed package header accepts
  effects at its end. Use a package's left gutter or header top/bottom edge to drop
  outside it. Drag the package header to move the whole group; groups cannot nest.
  Each move is one undoable edit and retains settings, individual bypass and
  collapse state. Moving out of a disabled group removes that group's bypass;
  the effect's own enable state is unchanged.
- The package's **⋯** menu offers Add effect, Reset to saved configuration,
  Save as new, Update saved, Ungroup, and Remove. Reset and library replacement
  require confirmation. Ungroup preserves processing order and effective bypass.
  Insertion/removal/reorder/ungroup/reset and child edits are undoable project edits.
- **Save current effects as package…** lets you name/describe a chain and select
  the included effects, in processing order. It creates only a library entry:
  saving does not restructure the current project. Existing groups are flattened
  when saving a larger chain; nested packages are not supported.
- **Manage effect packages…** provides search, New/Edit with the existing effect
  controls, Duplicate, Delete, Import and Export as **Audio package** (`.audiopack`).
  Older `.audionest-effects` and JSON exports remain importable.
  Its library undo/redo is separate from project history (100 in-session changes).
  Search sits above the list; selected-package actions sit above the separated
  details, labeled **Description:** and **Effects:** without repeating the name.
  The note and Close button share a compact footer row.
  Drag list rows to reorder packages, with an insertion line and edge
  scrolling. Order is saved and also used by **Add Effect Package**. Filtered drags
  insert relative to the visible packages without rearranging hidden packages.
  Escape, capture loss, outside drops and changing the search/library cancel a drag.
  Imports create new identities rather than silently overwriting existing packages.
- The package editor matches the inspector theme and frames its effect controls.
  Use the side-by-side **Add Effect** / **Add Plugin** dropdowns below Description;
  choosing an item adds it immediately. Undo/Redo sit at the bottom left, with
  Cancel/Save package on the right. Draft changes remain separate until saved.
- The local library is `%LOCALAPPDATA%\AudioNest\EffectPackages\effect-packages.json`
  on Windows. Library changes never rewrite applied copies. Projects embed the
  applied configuration and an original saved baseline; deleting a library entry
  does not break the project. Reset uses the current library definition when
  present, otherwise the embedded baseline.
- Plugin references and saved settings are supported inside packages. Missing or
  disabled plugins retain their position/state and pass audio through.
  Package files contain metadata/state only, never plugin binaries. Library and
  project metadata each have a 16 MB limit. All package operations are local.

## VST plugins

- **Tools → Plugin manager…** registers installed VST 2/VST 3 effects. Add files,
  select a plugin folder or `.vst3` bundle, or scan standard installation folders.
  Plugins stay in place: copying their binaries can break resources and licensing.
  Scanning is explicit, not a whole-disk search at startup.
- Enable/disable or remove registrations in the manager. Removal never deletes
  plugin files. Registrations are stored in `%LOCALAPPDATA%\AudioNest\Plugins\plugins.json`.
  The list has a thin outer border, row separators and a right-hand status column.
  A reserved area below it shows the selected plugin's path without repeating its
  enabled status; failure diagnostics remain available. Guidance and scan results
  follow underneath.
  Failed scans, incompatible architectures, instruments, and unsupported channel
  layouts are listed with a reason. Each module is scanned in a separate process.
- Plugins must be standalone VST effects compatible with the app's platform and
  architecture. Effects bundled with another host may require that host.
  Plugin management works locally, without downloads or browser-launch actions.
- Select a clip or track, then choose **Effects → Plugins → plugin name**.
  This category sits above a separator and the built-in effects.
  Each applied instance has independent settings and supports bypass, removal,
  collapse, reordering, and undo/redo.
- Click **Open plugin interface…** in the inspector. The plugin's editor opens in
  a separate window; plugins without an editor get a parameter window.
  **Apply** saves one undoable settings change; **Cancel** discards changes.
  Playback continues with the previously applied settings until Apply.
  Native interfaces have matching 8-pixel top/side padding. Below the interface,
  a bold **Note:** labels the host instructions, with compact Cancel/Apply spacing.
- Plugin-containing chains are **prepared into cached audio**, with reported
  latency removed before mixing. Playback and export use the same prepared result.
  Preparation runs on the control thread and can take time and extra RAM for long
  tracks. This release does not provide live plugin-knob audition, automation,
  MIDI instruments, external sidechains, or a 32-bit bridge.
- Project format v8 embeds opaque plugin state and identity, not plugin binaries.
  On another computer, install/register the same plugins. Missing or disabled
  instances pass audio through while preserving their settings and chain position.
  Plugin state is limited to 8 MB of base64 per instance and 16 MB total project
  metadata. Failed saves preserve the previous project file.
- Windows x64 is the verified platform. Other architectures/platforms and
  third-party editor compatibility need acceptance testing. Scan crashes are
  isolated; rendering and editor sessions load native code in the app process.

## Architecture

Start with [docs/CODE_GUIDE.md](docs/CODE_GUIDE.md) for a module map, file guide and
an edit-to-audio walkthrough. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for dependency rules and extension
guidance, [docs/ROADMAP.md](docs/ROADMAP.md) for feature status, and
[AUDIT.md](AUDIT.md) for the implementation/change/verification record.

| Layer | Assemblies |
|---|---|
| Hardware abstraction | `AudioNest.Hardware`, `AudioNest.Hardware.SoundFlow` |
| Real-time audio engine | `AudioNest.Audio` |
| Plugin registration / native hosting / preparation | `AudioNest.Plugins` |
| Project / domain | `AudioNest.Domain`, `AudioNest.Application`, `AudioNest.Persistence` |
| Presentation | `AudioNest.Desktop` |

## Verify / publish

```sh
dotnet build AudioNest.sln -c Release
dotnet test AudioNest.sln -c Release
dotnet publish src/AudioNest.Desktop -c Release -r win-x64 --self-contained true
```

Native AOT is opt-in and requires the native compiler prerequisites for the target:

```sh
dotnet publish src/AudioNest.Desktop -c Release -r win-x64 -p:PublishAot=true -o artifacts/aot/win-x64
```

Windows x64 AOT compilation has been verified locally. AOT on another OS must be
published/tested on that OS. Publish directories contain native dependency files: distribute the
**whole directory**, not only the executable.

Tests cover edits/history, source bounds, effects/mixing, cached peaks,
allocation-free rendering, device-frame transport, export/cancellation, portable
JSON persistence, SoundFlow WAV decoding/resampling, and headless desktop flows.
Automated tests do **not** capture a real microphone or play through speakers.
See [docs/TESTING.md](docs/TESTING.md) for hardware acceptance checks.
`scripts/Test-NativePlugins.ps1` builds pinned native VST fixtures, runs the full
suite including plugin ABI tests, and runs a Native AOT editor-window smoke test.

## Current limits

- New projects default to 48 kHz stereo; the project rate is editable from 8–192 kHz.
  Imported rates/channels are normalized by
  the hardware adapter. Export uses default codec settings (no bitrate/quality UI).
  Individual decoded assets are limited to
  **10 minutes** and kept in RAM; this is not a large-session streaming engine.
- Gain, compressor, limiter, peak normalizer, multiband noise reduction, amplifier,
  reverb, echo, and distortion
  are included. The final mix is
  still safety-clamped, not loudness-normalized. Unchanged dynamics retain envelopes
  across live mix edits; newly edited/bypassed effects and seeks restart their
  envelopes without pre-roll or parameter crossfades.
- Capture uses the default microphone in mono with a live peak-envelope preview,
  but no monitoring, overdub playback, device-settings UI, or recording-time effects.
  The envelope retains at most ten minutes; longer takes still exceed the import cap.
- Pitch/tempo/speed processing, learned-profile/AI denoising, convolution reverb,
  and oversampled distortion are
  **not implemented**. Extension contracts are not claims of those capabilities.
- Undo/redo retains 200 metadata edits and is not persisted across sessions.
- Working media is intentionally retained; clean it manually only after saving
  and verifying all projects that need it.

Dependencies retain their respective licenses. SoundFlow is MIT-licensed; its
FFmpeg codec includes LGPL dependencies. See [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md)
for packaging obligations and bundled notices. Its upstream
maintainer has announced limited support through February 2027.
