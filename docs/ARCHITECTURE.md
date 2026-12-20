# Architecture and extension guide

For a shorter file-by-file entry route, see [CODE_GUIDE.md](CODE_GUIDE.md).
Large coordinators use responsibility-named partial files while retaining one
owner for each lifetime. Domain records have individual source files;
render preparation and native codec/session wrappers are separated from their
callback/device entry points.

## Dependency direction

```text
Desktop (Avalonia + explicit DI composition root)
  ├─ Application ── Domain + Audio
  ├─ Persistence ── Application / Domain
  ├─ Audio ──────── Domain + Hardware contracts
  ├─ Plugins ────── Audio + Domain + PluginUI
  └─ Hardware.SoundFlow ── Hardware contracts + SoundFlow/MiniAudio/FFmpeg
```

`Domain` and `Hardware` have no NuGet dependencies. Neither the domain nor the
engine references Avalonia, serialization, DI, or SoundFlow. Persistence and
hardware adapters are replaceable through `IProjectStore` and `IAudioBackend`.

### Ownership boundaries

The eight production projects have an acyclic dependency graph. Keep the
following decisions with their owners when extending the editor:

| Decision | Owner | Boundary |
|---|---|---|
| Data locations | Desktop `ApplicationPaths` | Resolve once for the editor; drafts and recovery use the same layout. Only consumers create directories. |
| Which edit wins | `ProjectAudioSession` | Capture a revision before loading or copying. Only a current result may publish. |
| Which media stays alive | `AudioLibrary` and `StagedMedia` | A batch leases existing variants and owns new decodes. A published index retains its own buffers. |
| Which graph to build | `PlanPreparation` | Resolve staged sources before library sources. Workers receive a pinned snapshot, never the live index. |
| Which graph plays | `AudioTransport` | The installed plan is authoritative. A device callback may finish an older protected window. |
| Which plugins to bake | `PluginRenderCache` | Fork immutable entries for each plan. `PluginBakeScheduler` serializes related jobs and enforces thread affinity. |
| What the UI displays | `MainViewModel` and `TimelineIndex` | Track and clip IDs resolve into the latest immutable track array. Preserve surviving controls and focus. |

`ApplicationPaths` derives `Settings`, `EffectPackages`, `Plugins` and `Cache`
beside the media workspace, including when the workspace has a trailing separator.
The default is `AudioNest` under local application data. Application data paths are
independent of both portable project media paths and the executable location.

## Editor audio API

`DesktopAudio` composes one `IAudioEngine` per editor, with a shared host-owned
backend. The engine owns transport, recording, media, waveform lookup, device
selection, export and the active plan. `IPluginPlanBuilder` is implemented by
`PluginRenderCache` and injected at composition; the engine has no native plugin
dependency. Built-in-only sessions can construct `AudioEngine` directly.

`ProjectPcm` defines the stereo float editing format at the project clock.
Capture preferences, track layout and final device folding apply at different
boundaries. Do not use any of those settings as the media-library key.

Commands run on the control thread. `AudioEngineState` combines transport and
recording snapshots with any plugin refresh failure that prevents playback.
The command services enforce these rules even if a caller retains a reference:
recording and finalization block playback, seeking, device changes and graph
replacement; capture pauses playback first. A failed plugin refresh blocks Play
until a valid graph is published. Disposal closes the services to new work.
Command failures propagate to the caller. The desktop polls the clock, meters,
recording preview and latest job progress; no device callback raises UI events.
Disposing the editor releases its capture and output before the host closes the backend.

## Project state and edits

- A project is an immutable record graph of assets, tracks, clips, and ordered
  effect descriptions. Every timeline time is an integer **project sample frame**.
- Asset frame counts and clip source offsets refer to PCM normalized to the
  project clock, not compressed byte offsets. A clip references a source region
  and a timeline position. Split clips share media and decoded PCM.
- `ProjectEdits` implements pure transformations. `ProjectSession.Apply` validates
  before committing and stores the previous graph in bounded undo history.
  Snapshots share unchanged records and never duplicate PCM.
- Domain invariants are checked after edits, before saving, and on loading. Invalid
  edits leave the current graph unchanged.
- `ProjectAudioSession` coordinates control-thread-owned `ProjectSession` and
  `AudioLibrary`. Before changing history, validate the target, prepare the
  graph and stage the media index. Complete any fallible output release before
  installing the graph and cursor. The index swap and history commit follow
  synchronously. A release failure can pause playback but keeps the old graph,
  media and history. `Changed` only notifies observers; `MarkSaved` skips audio
  publication entirely.
- A newer file preparation cancels its predecessor. Open, import and rate
  changes recheck cancellation and the session revision after each awaited
  stage. Undoing back to the same object cannot revive stale work.
  Open decodes fresh media even if asset IDs match the old project.
  `ProjectAudioSession.Files.cs` distinguishes external imports, which require
  an owned copy, from recorded takes. A failed external import releases its
  private copy; a failed take import leaves the recording available. A save
  marks only the snapshot actually written as clean.
  Recording finalization yields a take with its original path, track, start and
  format; importing it follows the same preparation path as other media.

Add an edit by implementing a pure transform and invoking `Apply` once per user
gesture. Never insert sample buffers, view objects, or device handles into project
records. Add a project format migration before changing persisted semantics;
unknown versions currently fail closed.

## Rendering and thread boundaries

`ValidatedProject` checks changed metadata against the previous immutable
snapshot. Asset changes and track or clip identity changes trigger full
validation. `RenderPlanBuilder` can reuse compatible clip inputs, stateless
processors and timeline indexes after checking source identity. Each plan
owns its mutable processors, media lease, page binding and query scratch.
`NormalizationAnalyzer` borrows the mixer's scratch before publication.
`RenderPlan` owns execution state and handoff. `AudioBlock` supplies common
clip gain, mono input folding and peak measurement for built-ins and plugin
baking. `AudioMixer` uses preallocated scratch for 1,024-frame blocks:

```text
source region → clip volume → clip effect chain → clip stereo balance
              → track sum → track volume → track effect chain
              → stereo balance → master sum → safety clamp → device / audio exporter
```

`TrackSelection` applies mute and solo before preparation. Excluded tracks and
muted clips still set project duration. Their media remains available for
editing and saving. An included track with zero volume or no clips can still
generate audio through its effects. Clip/track chains preserve order.
Structural timeline edits and undo/redo pause playback and rebuild the
graph. Track mixing controls and inspector effect edits instead build a fresh graph
and publish it on the control thread with `AudioTransport.UpdatePlan`. A callback
finishes its protected graph; the previous window can continue playing until
the new graph has resident pages. Position, output device, and playing
state are preserved. Graphs are never concurrently mutated. Output-format changes
are rejected on the live path. Export creates a separate graph, so it never shares
processor state with playback.

`ClipExport.Create` builds a detached metadata snapshot containing only the
requested clip and its parent track. It keeps the source offset/length, processing,
mix settings and layout, shifts the clip to zero, and clears clip/track mute/solo.
Assets/PCM/effect descriptions remain shared immutable data; session/history are
never replaced. The captured clip ID, not later selection or group membership,
drives the context-menu dialog and export, with existence/busy/recording guards.
The normal plugin preparation and exporter paths build private processors and
analyze only the isolated clip. Track effects start fresh; earlier/overlapping
clips and their tails cannot contribute. Duration is exactly the clip length,
without pre-roll or post-clip tail expansion. File-menu export still starts at
project frame zero and ends at the latest clip end.

`ClipSchedule` indexes start times and subtree end frames during preparation.
Mixing, source reservations and read-ahead each have their own preallocated
query workspace. Sparse queries skip unrelated intervals; dense overlaps and
small schedules can use a linear scan. Matches retain project order for
floating-point summation and reverse reservation release. The mixer skips an
empty interval only when every track processor can skip silence. Delay tails
continue to run. Cleared blocks use exact zero checks, and envelope processing
preserves per-frame rounding until the next step leaves the state unchanged.

After reservation, `TakeLiveStateFrom` matches unchanged effect records by
track and clip ID against the last graph that rendered. The callback copies
small envelopes and exchanges compatible built-in Echo, Reverb and Multiband
state. `AdoptStateFrom` copies state for independent renders. **Tools →
Reprocess timeline audio** discards prior analysis, plugin caches and live
state. Its generation follows later edits, even if no callback renders the
intermediate graph.
New, edited, bypassed/unbypassed effects start fresh. Pause/seek/stop quiesce the
device before reset; discontinuous direct renders also reset. There are no
parameter crossfades/pre-roll or native processors to dispose in the live graph.
Plugin-containing chains use the prepared-audio path described below. General
tail/state migration and deferred native retirement remain prerequisites for
future live native processing.

The render callback performs no file access, UI calls, locks, LINQ, or managed
allocation. It is a managed soft-real-time implementation, **not** a hard-real-time
latency guarantee. Before state handoff or any processor runs, the transport
reserves every nonresident source range needed for the **whole callback**,
including all stereo blocks folded into mono. `IRealtimeAudioReader.TryReserve`
must guarantee subsequent `TryRead` calls through `Release`. Failed reservations
leave no pins; earlier successes are released in reverse order. RAM readers
skip reservations. Graphs without processors may instead discard a partial mix.
On a miss, the callback outputs silence, reports `WaitingForAudio` and preserves
both position and processor state for retry. Offline
`Render`, normalization and plugin baking use exact `IOfflineAudioReader.Read`
calls with cancellation. Read errors propagate instead of becoming silent files.

For disk voices, `ReadAhead` primes the output asynchronously. Its single worker
fills 8,192-frame stereo pages, sharing reads across voices by source and page
number. It starts with a one-second target, increasing to at most four seconds
in response to fill latency or underruns and backing off after fast fills.
Nearest slices cover all voices first. Offline PCM, plugin spool and waveform
I/O sharing that storage yield for up to 5 ms per operation during a fill;
playback bypasses the wait. This is cooperative, not OS-level I/O priority.
Each window holds at most 512 pages (32 MiB); the building, published and
callback-protected windows share a reuse pool. The callback publishes its
window reference and rechecks publication before reading. The worker cannot
recycle the published or in-flight pages. Seeking replaces the prime request,
so a stale read cannot restart the device. The transport reports misses,
buffering and read failures for UI polling. Natural completion retires the
worker and drops its page pool. Stop detaches it without joining a blocked
read. A later start waits asynchronously for the previous worker to finish,
so only one fill owns pages and media leases per transport generation at a time.

`AudioTransport` owns the output session and frame position. Only device callbacks
advance playback position; UI timers merely sample `ITransportClock`. Stop/seek
quiesces the device before changing position or resetting processors. The Avalonia
playhead is a separate overlay, so clock ticks do not invalidate waveform content.
The reported position is rendered frames, not hardware-latency-compensated audible
position.

The UI separates a clip canvas from a pinned ruler and actual per-track controls.
Only ruler pointer gestures seek; clip drags preserve the cursor. `ClipSnapping`
resolves frame positions independently of UI, with an eight-pixel tolerance
converted to frames by the presentation layer. One drag is one undoable edit.
Move and trim previews/commits share frame-based resolution. Trim snapping considers
the playhead and every other clip's edges across tracks, including other selected
clips, but rejects targets outside source/one-frame bounds and ignores its own edges.
Left Shift XORs the clip Snap toggle; the legacy Alt bypass still forces free
editing. Physical-left Shift changes invalidate the preview even without pointer
movement. A Shift-click on a selected, draggable clip defers membership removal
until release without a drag, so Shift-drag preserves the anchor/group.
Ruler/clip horizontal scroll offsets are synchronized; vertical track scrolling
moves headers and clips together. Timeline extents grow from the viewport rather
than a fixed minimum width. Clip drawing is limited to its effective viewport.
Clip rendering uses a 24-logical-pixel title band with separate dark/light and
selected/unselected brushes, a one-pixel rule, and a four-pixel label top inset.
Live recording drafts share the same header treatment. Outer selection borders,
waveform placement, viewport clipping and move/trim hit regions are unchanged.
Waveform drawing additionally clips to an inset body rectangle below the header
separator and inside the outer border, for stored clips and live recording.
Peak-column endpoints are bounded before drawing so extreme finite sample values
cannot create huge primitives or paint over titles/borders. This is display-only;
sample data, normal waveform scale and audio processing remain unchanged.
Shared clip bounds use a 6-pixel top inset and 8-pixel bottom inset to compensate
for the track separator's two antialiased raster rows, yielding equal visible
clear gaps. Stored clips, recording drafts, drag outlines and vertical hit testing
all use these bounds.

Panel widths remain session-only: inspector 200–1200 logical pixels, track
controls 200–1000, constrained by available window space. A minimum 440-pixel
timeline area reserves 200 for controls and 240 for the plot. Track controls use
a full-height Thumb (also Left/Right keyboard adjustable); synchronized ruler,
track and scrollbar columns retain the default 228-pixel origin. Temporary size
constraints clamp layout without replacing the requested widths or project state.

Toolbar/menu zoom uses the playhead anchor; left-Alt wheel zoom uses the pointer's
timeline position. Both apply the new layout extent before assigning the new
scroll offset. Only physical-left
Alt/Shift state enables the new gestures; window deactivation clears that state.
Left-Shift ruler snapping reuses frame-based clip boundaries with a screen-pixel
tolerance, independent of the clip move/resize Snap toggle: ruler seeking is free
unless Left Shift is held.

Track slider drags keep a transient presentation preview and commit one metadata
edit on release or capture loss; keyboard steps commit individually. Thus dragging
does not fill the 200-edit history or commit project metadata on every mouse move.
The volume slider is 0–2×, while pre-existing higher saved gains are left intact.
Both sliders quantize to 0.05. Inspector width, track heights (164–600 px), zoom,
theme, and snapping remain view state, not project fields. Shared dynamic track
geometry drives headers, waveforms, hit testing, draft clips, and drag previews.
The editor consumes both Space key-down and key-up before focused controls see
them; key repeat is suppressed. Text-box descendants are exempt for text entry.
Modal dialogs retain their normal keyboard behavior.

`ClipInspectorViewModel` owns a permanent `ClipPropertiesViewModel` and an ordered
observable collection of `ClipEffectEditorViewModel` sections. Global properties
include immediate name/start text, clip mute/lock, and 5%-stepped clip volume/pan.
The same view models/templates serve focused tracks, showing an editable name
and a segmented Mono/Stereo selector instead of duplicate mixing controls.
Track mute/solo/volume/pan remain in timeline headers; clip controls are unchanged.
The selector uses one-way checked bindings and an explicit click handler, so
selection refresh cannot write edits and failed preparation restores the actual
checked state. `SetTrackLayout` changes only the existing layout field, cancels
pending slider/effect gestures and prepares before publishing one history entry,
keeping playback running. Mono ignores saved pan rather than erasing it; stereo
restores original channel/pan behavior. No media conversion or schema change is
required; plugin preparation caches already key on channel layout.
`EffectTarget` captures an ID plus clip/track
scope, independently of the remembered import destination. Blank canvas/header
space clears focus and leaves an empty Clip Inspector. Header clicks focus tracks.
Invalid text remains local without changing persisted metadata. A text-edit's own
notifications preserve the typed form/caret; unrelated property edits do not erase
invalid input. Source-region metadata stays read-only. Effect sections are stable
across ordinary notifications/parameter edits, preserving focused controls. The
inspector reconciles editor identities across chain/selection changes rather than
rebuilding every editor. Commands capture the
target ID/scope, chain index, and expected effect record; detached/stale editors cannot
silently edit another instance after removal. The editor structure itself requires
no new persisted effect IDs.

Global clip/track volume uses dedicated amplitude fields before the respective chains;
existing ordered gain effects remain independent and unchanged. Clip balance is
applied after clip effects and before track summing. Muted clips are omitted from
the prepared graph without shortening the timeline. Mono tracks ignore clip and
track pan and recenter after track processing. `ClipMixSlider` previews a prepared
graph without project mutation and commits one edit on release/capture loss.
Selection changes discard transient mix/effect previews and restore the persisted graph.

Locking prevents individual/group movement, timeline-start edits, and edge trims
in the pure edit operations as well as the pointer UI. Any locked group member
anchors the entire selection. Explicit split/delete/paste remain available, and
record copies preserve all clip properties. Inspector sections use edge-to-edge,
theme-aware high-contrast 5 px dividers with no enclosing boxes. Content padding
belongs to the section bodies, not the scroll container, so separators stay full
width as the inspector resizes/scrolls. Global fields are 26 px tall; checkboxes
size automatically to the theme's indicator row (normally 32 px) to avoid clipping.
Each effect has a persistent shaded header: collapse arrow, enable/bypass checkbox
and name on the left, remove on the right. Expanded-by-default bodies contain the
typed parameter editor; packages also retain their actions menu and description strip.
Header controls have explicit gaps; package bodies remove only their horizontal
inset so child dividers reach the container's inner edges while editors stay padded.
Built-in explanatory footer paragraphs are omitted; package descriptions remain.
The add-only Effects menu has
one item per available effect and dispatches to the current focused target;
no-focus commands are disabled and guarded in the view model.

`EffectParameterValue` is a styled TextBox with formatted display and numeric editing
modes. It binds through `IEffectNumericParameter`, never reflection: single-value
and multi-parameter editors expose display-unit values/ranges and exact setters.
Gain converts dB to the existing 0–16 amplitude multiplier. The slider adds
a silence position below −60 dB; double-clicking resets to unity (0 dB).
Ceilings/normalization convert dBFS to amplitude; percentage parameters scale
0–100 to 0–1. Sliders still quantize to ticks, but typed entry does not. Values
remain bounded finite floats in the existing schema.
Click/keyboard focus selects the numeric value. Enter or blur commits one guarded
edit; Escape cancels. Current/invariant-culture numeric parsing rejects units,
thousands separators and non-finite text. Finite out-of-range entries clamp in the
displayed units before conversion on Enter/blur; exact model setters still guard
their bounds. Untouched focus does not
round stored values into a new history entry. Invalid Enter shows a local error;
invalid blur restores the actual value. Record/target changes and detachment cancel
stale text; event subscriptions are removed with the view.

`ClipEffectEditorFactory` explicitly registers typed gain/dynamics/normalizer/noise/amplifier editors; typed
XAML templates provide their individual controls. The common base owns only section
lifecycle (enabled/bypass/removal), target capture, and gesture-level effect snapshots.
It also owns presentation-only expansion/drag state and a mutable current chain
index. `ClipInspectorViewModel` pools editors per target and matches immutable
effect-record references before falling back to same-index/kind parameter revisions.
Aliases for previously seen revisions let undo/redo and repeated identical effect
kinds retain the correct editor/expansion state. Removed editors are inactive;
New/Open clears the UI pool. No persistent effect IDs or schema changes are needed.

Header pointer capture tracks a fixed editor/record sequence. Reordering does not
mutate metadata during the drag: the view shades the source, shows an insertion
line, and scrolls near viewport edges. Arrow/remove controls are excluded. Escape,
capture loss, detachment, target/chain changes, or an outside drop cancel. On release
the editor supplies its target/index/expected record to `ReorderEffect`; the
immutable array is moved once through the existing prepared-graph/history path.
Active parameter previews are canceled before moving to avoid queued slider releases
editing the new slot. Failed preparation leaves order/history unchanged.
Reordering retains effect descriptions, values, bypass and collapse state; it
rebuilds the actual processing order and invalidates affected normalization prefixes.
Same-format graph publication keeps playback/device/position continuous.
`EffectParameterViewModel` supplies descriptor-based controls for compressor's five
parameters and limiter release, sharing one undoable commit per gesture.
`SingleParameterEffectEditorViewModel` is an optional gesture/preview helper, not
a restriction on future multi-parameter editors. To add an effect editor, register
its model in the factory, add a typed template (or dedicated view), then implement
its validated domain description/DSP/persistence and tests. No reflection scanning
or runtime code generation is used.

Track/effect slider previews publish prepared transient graphs without changing
the project/history; release commits one metadata edit. Canceling a detached effect
preview restores the current project graph. Live publication never performs UI,
allocation, locks, or device restart within the audio callback.

Track `Pan` is an additive version-1 field (missing values default to zero). It is
stereo balance in [-1, 1], not a channel-summing mono panner; center preserves unity.
Track deletion retains media for undo and does not garbage-collect source files.

`ClipTrimming` computes source-bounded start/end metadata. The start edge changes
source offset and timeline start while preserving the opposite end; the end edge
changes only length. Canvas previews use these same calculations and source peaks,
and commit once per pointer gesture. Interior hit testing takes precedence over
neighboring resize halos; short clips retain a movable center.

Selection and razor tools are presentation state. Razor/context-menu split
coordinates are translated to project frames and invoke the same pure split edit.
Left-Shift toggles group membership; an ordinary drag on a selected clip preserves
the group. `MoveClips` clamps a common time/track delta, preserving group offsets.
Clipboard metadata (`ClipClipboardGroup` / `ClipClipboardItem`) is immutable; the
desktop retains associated `AudioBuffer` objects separately. Group move/cut/paste
each commit one edit. Paste resolves safe asset/clip identities, shares PCM, preserves
relative time/track offsets, and creates missing destination tracks within that edit.
The session clipboard is not an OS audio clipboard and requires a matching project
clock. Graph rebuilds preserve the edit cursor, including after deleting the last clip.

Track layouts are stereo by default. Mono tracks average normalized source L/R
before clip effects, duplicate the mono signal into the stereo render bus, then
apply track effects and recenter the result. Saved pan is ignored for mono, and
its pan control is disabled. Assets are never converted destructively.
`WaveformCache` caches both source-envelope and mono-downmix peaks, so mono
anti-phase cancellation is reflected in the waveform as well as playback/export.

`AudioBuffer` pairs an immutable `IAudioSource` with an `IWaveform`.
The RAM implementation owns interleaved normalized float PCM and builds a
256-frame min/max cache. The caller transfers array ownership and must not
subsequently mutate it. Timeline drawing uses `IWaveformProvider` only.
`AudioLibrary` keys buffers by asset ID **and PCM format**, so project history
can reference different rates without re-decoding inside undo/redo or callbacks.
New/Open replaces the index. `ProjectClipboard` retains its own references;
paste reuses an asset only if its metadata and actual buffer still match.
Library publication, clipboard, preparation jobs, plans, plugin caches and
read-ahead fills hold explicit leases. Trimming or branching history releases
unreachable variants. The last lease returns the PCM budget or closes the
backing handle. A callback needs only its managed graph and pinned window.

External imports check only the current project's originals on a worker.
`ImportMedia` skips different lengths and compares equal-length files in
bounded blocks, stopping at the first mismatch. A match places a fresh clip
using the existing asset and project-rate buffer without copying or decoding.
Recording finalization still registers each original take independently.

`StreamingDecoder` reads sequential frames. Mismatched-rate conversion first
spools native PCM because SoundFlow's linear interpolation uses the actual
lengths of both endpoints. `AudioStorage` budgets 16 MiB per asset and 96 MiB
per editor for PCM, including compaction. `AudioSpool` spills once to a private
file with a checked header, interleaved float PCM and waveform levels. Peak,
page, decoder, DSP and native memory are separate from the PCM budget.
`DiskWaveform` reduces 256-frame stereo/mono extrema by 16:1 until at most
1,024 bins remain. Painting uses that overview immediately; `WaveformTiles`
measures partial columns on a worker and the UI polls a completion revision.
Viewport, zoom and project changes discard pending work, retaining ready
columns. Overview columns stay aligned to the clip origin as the viewport
moves. Adjacent narrow columns share an 8,192-frame PCM window; the worker
holds only a weak identity between requests.

`DesktopAudio` shares an `AudioCache` between the editor and drafts. The
desktop uses XXH128 over the decoder recipe/version, extension, target PCM
format and original file content. Project IDs, paths and timestamps alone
cannot authorize reuse. Every hit verifies the original, the complete derived
file checksum and the waveform layout on a worker. Only the peak overview
stays in RAM. A miss decodes normally. The final disk spool can be published
by atomic rename after validation and flush, without copying the PCM again.
In-memory assets, native-rate intermediates and plugin bakes stay session-only.

`Cache/Decoded` holds reusable `.anpcm` files and private `.part` stages.
`Settings/audio-cache.limit` stores the byte budget independently of projects.
The default is 8 GiB; zero disables retention. Cleanup removes abandoned stages,
entries unused for 30 days and then the least recently used files until within
budget. A short exclusive file lock serializes publication across processes.
Clearing invalidates pending publications in the editor; open handles survive
unlink until their final lease ends. Active and temporary working space is
separate from retained bytes. Under disk pressure, storage can reclaim retained
entries before retrying its space check. Projects always save original media.

`ProjectSampleRate` performs pure clock conversion using Int128 rational arithmetic,
rounding frame boundaries to the nearest target sample. Asset lengths come from
fresh decoding of original media, with a small resampler-rounding tolerance;
source offsets/lengths are bounded to the decoded asset, with at least one frame.
Global clock conversion also applies to locked clips, preserving their times
rather than their old frame numbers. Effects, identities, mix and track properties
are unchanged. Extremely distant clips that would overflow the new clock fail
before publication; cursor conversion instead saturates at the timeline limit.

The Edit-menu dialog uses an editable AutoCompleteBox plus an explicit dropdown
button for common rates. Custom whole-Hz values in the existing 8–192 kHz domain
range are accepted, with optional Hz/kHz suffixes. Apply stages decode, metadata
validation, and render/normalization preparation on background tasks before
publishing one history entry and cache variants. Playback pauses; recording and
other edits are disabled while busy. Failures leave old metadata/PCM/history
intact. A sample-rate change (including undo/redo) sets a new transport graph and
rescales cursor time; live same-format handoff is deliberately not used.
The existing project format already stores its rate, so no schema migration is
needed. Save retains original media and records new decoded frame counts; Open
decodes those originals at the saved project rate.

## Adding effects

`IAudioProcessor` is an audio-thread-owned block processor, created outside the
callback through `IAudioEffectFactory`. Implement `Process` without allocation,
blocking, I/O, or UI; implement `Reset` for seek/stop. Inject the factory when
preparing a render plan. Built-in gain, legacy hard clipping, stereo-linked peak
compression, zero-lookahead peak limiting, multiband suppression, a dB amplifier,
echo, algorithmic reverb, and soft saturation
are the reference examples. Dynamics
process by sample frame, preserve stereo balance, and do not depend on block size.

For additional built-ins, extend the effect description, validation, source-generated
serialization if needed, factory, tests, and inspector. Persistent descriptions must
remain separate from runtime DSP. `EffectSpec` stores the primary value plus
ratio/attack/release/makeup/reduction depth/mix/feedback/damping/wet output trim
with explicit optional constructor defaults. Validation
rejects non-finite/out-of-range parameters, including bypassed descriptions.

`IPeakNormalizer` is configured during `RenderPlan` construction. A leading
built-in clip normalizer can use `IExactWaveform` extrema from the same PCM
source, accounting for source bounds, mono folding and clip volume. Display
previews never drive gain. Other clip analysis reads PCM through the preceding
processors; track analysis mixes
non-muted clips, their effects/balance, global track volume, and the track prefix.
It measures pre-safety-clamp sample peaks and sets a fixed double-precision gain.
No full-session PCM copy or callback scan is used; silent sources remain silent.
Merged occupied intervals avoid traversing distant empty timeline regions. Track
intervals extend by the sum of prefix `TailFrames`, capped at the project duration,
so delayed peaks in gaps are measured before silence is skipped.
`AdvanceSilence` analytically decays compressor/limiter release and noise-reduction
filters/per-band gain across these gaps.
Delay effects render their bounded zero-input drain before sparse skipping and
reset once empty. Their `AdvanceSilence` discards unobserved output using bounded
stack scratch or resets directly for gaps longer than the remaining tail.

Analysis results can be reused from the previous prepared plan, with exact input
comparison (PCM reference, source bounds, relevant volume/pan/timing/layout, and
preceding active descriptions, plus project duration for track analysis).
New PCM invalidates the cache, even with the same
asset ID. Target-only/metadata changes reuse peaks. Mutable processor state
and scratch stay private to the plan. Built-in file jobs prepare and
analyze on a worker using a snapshot of the required sources. Disk scans and
long bakes use the same staged path for edits, pastes and undo/redo. Slider
previews debounce for 75 ms on that path. Short edits can prepare synchronously.
The synchronous frame budget is shared across clips and tracks. Each uncached
normalizer scan spends its input length. A plugin bake also charges for input
materialization and each active processing pass. Reused bakes and analyses
cost no scan frames; disk-backed scans always use the staged path.
`ProjectAudioSession.Edit` prepares/validates before committing history, so failed
normalization does not publish a project that differs from the playing graph.

`NoiseReductionProcessor` uses a complementary parallel one-pole filter bank with
cutoffs at 80/250/800/2500/7000 Hz where below 80% of Nyquist, plus the high residual.
It shares soft noise-suppression gain between stereo channels per band, with a
bandwidth-weighted manual broadband noise-floor reference and bounded reduction
depth. Opening/closing gains use attack/release smoothing. A 12-double stack scratch
and constructor-allocated state arrays keep callback work bounded/allocation-free.
Zero reduction passes samples through exactly. Zero-input frames output exact silence
while internal filters/gains decay, preserving this processor's no-output-tail
behavior. Sparse silence advance and unchanged-record graph handoff preserve
state. This is frequency-selective downward expansion, not profile learning, FFT
overlap-add, AI denoising, or a substitute for a later restoration-quality processor.
It can color/attenuate wanted low-level content; listening acceptance remains important.

Noise Reduction offers two methods in one editor. The original `NoiseReduction`
kind means Multiband. `RNNoise` is an appended effect kind, retaining the same
manual settings so switching back is lossless. Older readers reject the new
kind rather than silently using a different processor. Like native plugins,
active RNNoise chains use `PluginRenderCache` for cancellable ordered preparation,
cache reuse, seek and export. `RNNoiseRenderer` processes the private stereo spool
in place with independent channel states, the bundled model and 480-frame
48 kHz calls. Centered windowed-sinc conversion handles other project clocks.
Lookahead and zero padding compensate the model's one-block delay and flush
the last partial block without changing duration. See `third_party/RNNoise/LICENSE.txt`.

Amplifier converts its primary dB value to an amplitude factor at construction.
It reuses the stateless gain processor, with no automatic limiting or saturation;
the existing master ceiling and optional subsequent limiter remain independent.
Dark startup is set in both application XAML and the view-model default to avoid
an initial light-theme transition; the Tools toggle remains session-local.

`DelayEffectProcessor` owns the finite zero-input drain contract and same-format,
same-description state transfer. Echo uses a same-channel feedback ring, with
10–2000 ms delay, feedback below unity, and a −80 dB/30-second tail bound.
Reverb uses four parallel damped feedback combs (29.7/37.1/41.1/43.7 ms) followed
by two serial allpasses (5/1.7 ms) per channel. Feedback is calibrated from the
low-frequency −60 dB decay setting. Its tail is bounded at twice decay plus 0.1 s.
All rings/indices/filter state are preallocated; render and state handoff allocate
nothing. Identical per-channel networks preserve centered mono without crossfeed.
These are basic algorithmic effects, not convolution or a stereo-width model.

Clip DSP only processes the clip's source-bounded region: clip tails are deliberately
cut at its edge. Track DSP processes silence in gaps, allowing tails up to the fixed
project end. The renderer, transport, and exporter do not extend duration. Seeking
and changed descriptions reset delay state with no pre-roll/crossfade. Full
post-project/post-clip tail expansion is not implemented.

Distortion uses symmetric `tanh(input * drive)` with dB-based drive, wet-only output
trim, and dry/wet interpolation. It has no state, oversampling, or amp/cabinet model;
high drive can alias. Zero wet mix is exactly transparent for all three new effects.

Before adding buffering pitch/tempo processors or live native plugins, extend:

1. Tail expansion after clip/project end and processor drain bounds as needed.
2. Latency reporting/compensation and seek pre-roll.
3. Consistent automation/parameter scheduling by project frame.
4. Processor disposal/lifetime ownership for native plugin instances.
5. Bounded error handling and real-time CPU/memory regression tests.

The interface is a starting point for block DSP, not a complete VST host or a
promise that arbitrary stateful effects work without those additions.

## Hardware and recording

`IAudioBackend` groups `IAudioDeviceProvider`, `IAudioOutputFactory`,
`IAudioCaptureFactory`, `IAudioDecoder` and `IAudioEncoderFactory`. Services
consume the capabilities they need. SoundFlow also implements `IAudioDecoderFactory`
for disposable sequential decoder sessions. Their `Read` returns **frames** in
the actual decoder format. Desktop imports use these sessions without a duration
cap. The separate `Decode` convenience API materializes PCM in RAM and limits
each sample array to 1 GiB, including rate/layout conversion intermediates.
Only `Hardware.SoundFlow` imports SoundFlow types.
Native initialization is lazy, allowing projects/UI to open without audio hardware.
Edit → Input/Output Devices… stores device and channel choices outside project metadata using
`AudioDeviceSettingsStore`, a versioned, source-generated JSON settings file under
the application's local `AudioNest/Settings` directory. Writes flush a unique
temporary file before atomic replacement; failures leave previous preferences
and running playback intact. Invalid/unsupported settings report a load error,
use defaults for the session and cannot silently overwrite the original file.

Null preferences follow System default. SoundFlow copies backend-qualified native
device identities (WASAPI UTF-16 endpoint ID, DirectSound GUID, or ALSA/PulseAudio/
CoreAudio/sndio/OSS name-string ID), not list indices, pointer addresses or padded
union bytes. Identity copying happens immediately after enumeration, before a
later native refresh can invalidate pointers. Legacy/index-only backends use the
exact device name and reject ambiguous matches. Renames/backend/driver changes
can still require reselection; native device identities are not portable hardware
serial numbers. Re-enumeration at Apply/open rejects missing/ambiguous explicit
choices instead of silently selecting a different microphone.

The owned dialog edits a detached draft, supports Refresh/Cancel/Apply, retains
unavailable saved/draft choices, and never opens an audio stream. Both in-window
and native Edit menus share the command and busy/recording guards. Startup loads
only JSON, without device enumeration or microphone access. Input changes take
effect on the next recording. Output changes pause/quiesce/dispose the previous
session without moving the cursor or changing project/history; the next Play
opens the chosen output at the project sample rate. Input-only/no-op changes
leave playback running. New/Open/Save/rate changes/history do not reset preferences;
offline export has no relationship to device selection. Existing physical-device
disconnect/dropout recovery and live seamless switching remain outside this feature.

Input and output independently default to stereo, including for older settings
files without `monoInput` or `monoOutput`. Mono playback opens a one-channel
device stream. The transport renders stereo into a preallocated buffer and
averages left and right after all track processing, before output metering.
The graph and offline exports remain stereo.

Capture requests mono or stereo WAV at the project sample rate regardless of the track's
playback layout. It runs without monitoring and imports the finished take at the
cursor on the selected track. Its true length comes from decoding the finalized
file. Original captures remain available in the working-media folder on import
failure. `TakeWriter` accepts complete float frames in a preallocated two-second
ring. A writer thread drains to IEEE float WAV. Stop joins it and finalizes
the header. Queue overflow and write failure stop acceptance and report an error.
Overflow drains the accepted prefix. If the writer itself fails, pending frames
become drops in addition to rejected input. Diagnostics retain the final counts
and failure flag until the next recording, including errors during finalization.
The writer flushes roughly once per second and checks for four seconds of
headroom above the 32 MiB disk reserve. A `.pending` sidecar identifies an
unfinished take. Startup recovery requires exclusive access and verifies the
writer's float WAV layout before trimming partial frames and repairing sizes.
Recovered paths are shown for manual import; no project metadata is inferred.

`WaveHeader` selects classic RIFF or RF64 from the exact byte count, including
header overhead. PCM16 export uses a 44- or 80-byte header. Float capture
reserves a 36-byte `JUNK` chunk that can become `ds64` without moving samples.
Recovery recognizes both the original 56-byte and current 92-byte take layouts
by marker version. `ExtendedWaveDecoder` reads mono/stereo RF64 and BW64
PCM or IEEE float in bounded blocks with 64-bit chunk and frame counts.
Classic WAV still uses SoundFlow. Both paths share the `.wav` picker entry,
project media handling, resampling and cache.

`RecordingPreview` publishes roughly 40 bins/second into a separate bounded queue
with an atomic frame count. The UI maintains a structurally shared overview,
merging adjacent extrema at 32,768 bins. A preview gap is reported separately
from lost audio. A presentation-only
recording draft grows from captured frames, not wall time, and disappears on Stop;
only importing the finalized WAV adds an undoable project clip.

WAV/MP3/FLAC imports retain MiniAudio decoding. AAC/M4A/OGG use the bundled
`SoundFlow.Codecs.FFMpeg` 1.4.2 decoder with explicit rate/channel normalization.
`AudioExporter` streams the shared renderer into `IAudioFileEncoder` for MP3,
AAC/ADTS, OGG, and FLAC; WAV keeps the managed PCM16 writer. Temporary files
are renamed only after successful finalization. `AacFileEncoder` uses source-generated
native interop for the bundled wrapper's ADTS muxer: its stock factory incorrectly
passes the codec name `aac` as a container. No external ffmpeg executable is needed.
Native codec packaging and LGPL obligations are described in `DEPENDENCIES.md`.

SoundFlow 1.4.2 exposes 32-bit sample `Length` and `Seek`. Import counts actual
complete frames in 64 bits through EOF and performs later random reads on the
PCM store. `CodecFile` keeps byte offsets in 64 bits, remembers callback I/O
errors even if native code treats them as EOF, and checks disk headroom every
8 MiB of compressed output. Finalization checks for delayed write failures.
The bundled Windows Ogg muxer currently writes FLAC packets; Ogg is a container.

Native `.flac` export preflights the 36-bit STREAMINFO frame count before
rendering. After FFmpeg drains, the seekable output is patched with the actual
per-channel count without altering sample rate, channels or bit depth. On input
a zero count means unknown. Check a declared count at the native rate only:
MiniAudio may have already resampled the output to the project clock.

`AudioPeakMeter` transfers only peak amplitudes with atomic compare/exchange and
read/reset operations; it performs no UI calls, allocation, locks, or sample
retention. The output callback measures the rendered timeline mix. A separate
meter subscribes to the capture device only for a recording session, and is
unsubscribed/cleared when capture stops. The UI polls these independent meters and
applies display decay / a −60..0 dBFS scale. This is peak level measurement, not
LUFS/RMS loudness analysis and not microphone monitoring at startup.

For recording-time effects, keep a dry take, feed a prepared recording graph, and
separately support monitoring and wet printing. Add input/output latency
compensation and decide the dropped-frame policy explicitly; never silently bake
an effect into the only surviving source.

## Persistence and AOT

`KeyboardShortcutsWindow` uses one shared three-column grid for gesture/hyphen/action
rows, so proportional fonts, wrapping and vertical scrolling do not break alignment.
Each shortcut has its own row and uses the platform modifier name. `AboutWindow`
uses the original high-resolution PNG with high-quality scaling above the name
and tagline, disposing its decoded bitmap on close. Both remain normal modal help
windows using the shared dialog theme.

The root `icons/AudioNest Icon.ico` and PNG are embedded via linked Avalonia resources
under `Assets/AudioNest.ico` / `.png`, without modifying the supplied files.
`ApplicationIcon` embeds the ICO in Windows apphost/Native AOT executables; the
app-wide Window.Icon style uses the same artwork for window/taskbar icons. Runtime
loads use `avares://` assets rather than working-directory-dependent files.

Version 8 is source-generated JSON plus a sibling media directory. V1–V7 upgrade
in memory with neutral defaults and preserved legacy effect
order; older clip/layout defaults remain neutral.
Optional JSON constructor parameters explicitly default missing clip/track volume to
unity (source-generated init-only assignment would otherwise use zero).
The original file is unchanged until Save. The version bump prevents older readers
from ignoring plugin identities and opaque saved state.
Save copies SHA-256-addressed media first and replaces a temporary metadata file
last. `ProjectMediaVerifier` verifies content-addressed originals on open and
before reuse, sharing digests only within a single load or save. A damaged copy
is replaced atomically from an intact source after checking the bytes streamed
to the temporary file. Legacy relative filenames remain readable without a digest.

Save and export snapshot project, history and clipboard paths for worker-side
alias checks. `PortableMedia.CheckDestination` also protects content-addressed
copies. The export dialog checks before prompting for replacement, and the
editor checks again at export. `JsonProjectStore` checks project sources before
creating the media directory. Direct offline renderers guard the plan's inputs.
Save, export and live graph preparation permit
Pause and Stop independently of the job's cancellation token. Export
uses the same temporary-file publication pattern and rechecks cancellation
after encoder finalization, immediately before replacement. These protect the old file on
ordinary operation failure; they are not a database, cross-volume transaction,
media authenticity system, or guarantee against every power-loss scenario.

The loader accepts only project-relative paths within the project directory and
reports missing media. The path check is lexical, not an OS sandbox against
symlink/reparse-point tricks; do not treat project files as trusted executables.
Clip and track deletion drop unreferenced assets in the same history entry.
Muted and locked clips count as uses. Open discards stale entries from older
projects before file access; Save only copies referenced assets.
History and clipboard leases follow normal retirement. No files are collected
from workspace or portable folders. There is no relinking UI or crash-recovery browser.

JSON uses explicit `JsonSerializerContext` metadata, and DI uses explicit factories.
Avalonia uses compiled bindings. AudioNest introduces no dynamic assembly scanning
or runtime code generation. Windows native AOT is checked; OS-specific native
libraries and future VST bridges must still be packaged and tested per RID.

## VST 2 / VST 3 preparation and editors

App-wide `:is(Window)` styling provides a dynamic DialogBackground brush for
code-created confirmations and derived XAML windows alike. It matches EditorPanel
in dark mode and retains white in light mode; explicit main/editor surfaces keep
their own brushes. Native system pickers and vendor plugin content remain OS/vendor
owned. The package manager uses the shared dialog brush rather than its own dark
background override.

`AudioNest.Plugins` isolates PluginUI.Host / PluginUI.Host.Vst2 0.5.0 from the
domain and live audio engine. These MIT libraries are built as AnyCPU from the
pinned compatibility sources under `third_party/PluginUI` on every platform
(see `docs/DEPENDENCIES.md`). They implement native ABI calls with
function pointers and AOT-safe host callbacks. There is no dynamic managed plugin
assembly loading or requirement for a locally installed Steinberg SDK.

The registry holds explicitly added/scanned module paths, class IDs, format,
description, availability and enable choices. Scans use the desktop executable's
`scan-module` entry point in a helper process, before Avalonia/device startup,
with a 30-second inactivity timeout. Standard-folder scanning and file/folder/
bundle selection leave plugin installations untouched. Registration JSON is
source-generated and atomically replaced. Successful rescans preserve disable
choices and can relocate a plugin by format/class identity. Failed rescans retain
identity and enable preference while preventing loading. Instruments, unsupported
layouts, and incompatible architectures stay visible but cannot be enabled.

Plugin-manager rows use a theme-aware bottom rule and separate identity/status
columns, with wrapped identities and a bounded, right-aligned status column.
Concise row statuses never replace full selected-row diagnostics. A thin outer
border defines the list. The footer reserves at least two 18-pixel lines for the
selected file location, with an 8-pixel top gap, even with no selection. Long paths
and failure diagnostics can expand naturally. Enabled/disabled and ordinary
availability statuses appear only in the list, not beneath the selected path.
The footer orders location/diagnostics, scan/status guidance,
installation/compatibility notes, then right-aligned actions.
The old top note and its implementation-detail sentence are absent from the UI.

`EffectSpec.Plugin` holds format, class ID, display metadata and an immutable
base64 state snapshot. Project files contain no executable path: only enabled,
registered identities resolve. Missing/disabled effects pass through and retain
their saved bytes and position. Each applied effect's snapshots are independent;
clipboard/history can safely share immutable descriptions. State validation bounds
base64 snapshots to 8 MB; both save and load enforce the 16 MB project metadata cap.

`PluginRenderCache` prepares only chains containing plugins. Clip volume and mono
input conversion precede the clip chain; track summing and volume precede its
chain; pan, final mono centering, and the master ceiling retain their normal order.
Raw track rendering suppresses the final ceiling/centering until after its chain.
Prepared clip IDs prevent a second mono-input conversion of processed audio.
Built-in normalizers in these chains measure their actual prepared prefix.
`IPluginAudioStream` gives each chain private working media. Native effects
read bounded blocks before writing latency-corrected output over frames already
consumed. Bakes use `AudioSpool` with the same PCM budget as imported media.
Native effects use planar preallocated blocks, mono/stereo adaptation, silent
auxiliary inputs, and zero-input draining to remove reported latency before the
next effect/mixing. A changing or invalid latency aborts preparation.
Clip tails end at the clip edge; track tails render through gaps up to project end.

Prepared buffers are keyed by audio inputs, source buffer identity, format,
mono layout and duration. Clip position and pan are applied after clip baking
but are inputs to track baking. Names, lock state and track pan don't require
new bakes. Registry/availability changes invalidate the cache. The engine's
`PreparationCost` checks existing bakes and normalization analyses before
scheduling a long edit. Preparation independently verifies reuse at build time.
Unchanged excluded chains can retain a completed render. Re-enabling a chain
checks its inputs, duration and plugin availability before using that render.
Up to four intermediate checkpoints per chain allow reuse of unchanged
prefixes within the shared memory and temporary disk limits.
Disk processing batches 8,192-frame transfers while retaining 1,024-frame
DSP blocks. A pass groups up to 16 compatible built-ins, including at most
one delay effect. Native plugins, RNNoise and normalizers run separately.
Plugin preparation forks the active plan's index and stages replacements
privately. Only publishing a plan selects its cache for future reuse. A detached
export or abandoned preparation cannot evict playback's entries. Native sessions
and modules are disposed before publishing a graph. Playback/export share
immutable sample data, not mutable processors. Seeks into baked chains read already prepared
history. Built-in-only chains retain the live processor/reset path. Preparation
and history restoration complete before publishing metadata; failures retain the
previous project. Native preparation during Open is staged before clearing media.
Registry changes during a background refresh cancel the obsolete candidate
and queue one refresh against the latest catalog. Explicit cancellation also
clears that retry. Cancellation leaves playback and prior error state intact;
a failed refresh still pauses playback. Tools → Refresh plugins retries the graph.

The inspector presents Open plugin interface plus the usual section bypass/header.
A modal `PluginEditorWindow` owns a separate instance, Avalonia native child host,
and UI idle timer. The native editor is detached/disposed before its instance;
plugins without native editors get a separate generic parameter window. Silent
editor processing flushes queued controller edits before state capture. Apply
commits one guarded, undoable snapshot and rebuilds affected audio; Cancel/close
discards it. Playing audio retains the last applied settings until Apply.
The host uses matching 8-pixel top/side padding. Native size requests set the
layout width as well as the child dimensions so the host note wraps instead of
widening the side gutters. The bold "Note: " prefix distinguishes host instructions;
empty error space is hidden and the footer uses a compact 4-pixel gap.

Asynchronous bakes use dedicated workers (STA on Windows). Independent chains
can run in parallel with separate instances. Effects within each chain run in
order. Automatic mode requires a successful isolated test of the current plugin
binary; Enabled bypasses the test and Disabled keeps processing serial.
VST3 workers share loaded modules and release them on their owning threads
after all instances close. macOS retains main-thread hosting.
This is a prepared-effects host, not a low-latency live plugin rack: no live knob
audition, automation, MIDI instruments, external sidechain routing, architecture
bridge, or post-project tail extension is supplied. Scans and compatibility
tests run in separate processes. Native editor or preparation faults can
terminate the app. Windows x64 has native
fixture coverage; other platforms and vendor editors still need acceptance.

## Effect Packages

V8 adds `EffectKind.Package` / `AppliedEffectPackage` at clip/track chain slots.
Each applied wrapper holds a chain-scoped instance ID, an embedded saved
`EffectPackageDefinition` (library ID/name/description/baseline) and its independent
ordered child effects. Children and baselines are immutable, leaf-only descriptions;
validation rejects nested packages, duplicate wrapper IDs in one chain, invalid
metadata and oversized/default chains. Explicit application copies leaf descriptions
and assigns a fresh wrapper identity; immutable clipboard/split sharing remains safe
because edits replace only the selected target's wrapper/child.

`EffectPackages.Active` flattens enabled groups during graph preparation, never in
the audio callback. Child record references are retained for DSP-state handoff and
normalizer prefix analysis. Group bypass removes its children from processing but
does not change their stored flags. The plugin-preparation cache uses this same
active-leaf order, so plugins within packages use the existing latency-compensated
path. No package processor or extra runtime lock/allocation is introduced.

The inspector uses a common section template for roots and package children,
with enable/bypass between the collapse arrow and title. Packages have a bordered
container and subordinate description strip. The redundant add button and child
ordering arrows are absent; the actions menu retains Add effect.
`ClipInspectorViewModel` reserves identities across the entire target tree before
same-scope/index/kind revision fallback. A single target-scoped pool preserves the
same leaf editor, index, expansion and typed controls across reparenting and undo.
Child commands capture target, parent wrapper ID, current child index and expected
leaf record; outer commands also guard wrapper identity.

Header dragging computes insertion boundaries in either the root or a package.
Package interiors and the middle of a collapsed header accept leaves; the gutter
and header edges target root slots. The guide covers the actual destination
divider's bounds, clipped to the scroll viewport, rather than floating at header
edges. The root and each package have a start divider, including property-free
draft inspectors; subsequent boundaries use each section's end divider.
The target package border also highlights. Collapsed packages use their visible
outer end divider for appending without expanding their hidden contents.
Empty packages accept drops. Groups stay
top-level. `EffectChainMoves.Move` performs source removal and destination insertion
as one immutable operation, resolving shifted root packages by scoped ID. Invalid,
stale and no-op moves return the original chain; graph preparation still precedes
history publication. Moves preserve leaf references/settings/individual bypass,
and active previews are cancelled before committing. Pointer cancellation,
capture loss, hidden/detached views, target/chain changes and outside drops cannot
publish moves. Collapse is session-only and resets on New/Open.

Modified compares the current children to the saved library definition when it
exists, otherwise the embedded baseline. Library renaming/deletion never changes
the applied name/configuration or project history. Reset explicitly adopts the
current saved definition (or embedded baseline) in one guarded project edit.
Ungroup propagates a disabled wrapper's effective bypass to its leaves before
removing the wrapper, preserving sound and order.

`EffectPackageLibrary` owns separate source-generated, versioned local JSON and
session-local library history (100 changes). Save/update/delete/import/duplicate/reorder,
undo and redo write/flush a unique temporary file before publishing metadata and
events; failed validation/I/O leaves live definitions/history unchanged. Imports
always get new library IDs. Corrupt libraries are reported and never overwritten.
Exports contain leaf descriptions/plugin snapshots, not executable paths/binaries.
Library/import/export metadata is capped at 16 MB, as is project metadata.
New exports use the Audio package (`.audiopack`) file type; the import picker also
accepts legacy `.audionest-effects` / JSON files with the same versioned schema.

`MoveBefore` reorders stable library IDs in the existing schema-v1 array, with
one atomic publication/history step and no project edits. Manager and Add Effect
Package menus use that saved array order, not alphabetical sorting. Manager rows
have separators; search and selected-item actions align with the two panes inside
one bordered box. Bold Description/Effects headings label the two separated
detail sections; package names appear only in the list. Header actions are
vertically centered, and the note shares a footer row with Close. The error
message occupies space above that row only when present.
Pointer reordering uses visible-row insertion boundaries, source shading, a guide
and edge scrolling. Filtered drops insert before a visible ID (or library end),
leaving hidden entries in their relative order. Filter/revision changes, Escape,
capture loss, deactivation, closing and outside drops cancel pending moves.
Manager library subscriptions last only while the window is open; selection
survives refresh/history by package ID. Errors remain separate from the fixed note.

Save-current presents leaf selection in processing order without changing a target.
Management uses a detached `MainViewModel` draft and the same inspector/editor
templates, with the properties section hidden. Drafts have no media/output device;
the editor uses dynamic EditorPanel/EditorText resources and a bordered inspector
area. Side-by-side DropDownButtons open immediate-add built-in and registered
plugin menus below Description. Plugin choices refresh when opening and re-resolve
enabled/available identities at execution, avoiding stale registry snapshots.
Undo/Redo follow draft history at the bottom left; Cancel/Save align right.
Editing/cancelling never mutates the project/library until explicit save. Native
plugin editor sessions retain the existing private-instance ownership. Library
updates and package resets have explicit confirmation; library history is separate
from project undo/redo. No network/download/browser actions are involved.
