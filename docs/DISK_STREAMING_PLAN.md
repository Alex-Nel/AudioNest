# Disk-backed audio streaming plan

**Status:** hybrid streaming implemented. Desktop imports have no fixed
duration limit. Sustained device and platform acceptance remains open. See
[architecture](ARCHITECTURE.md) for the implementation and
[testing](TESTING.md#disk-streaming) for measurements and open gates.

**Engine prerequisite:** the [modular engine](ARCHITECTURE.md#editor-audio-api)
now provides frame-based readers, callback range reservations, waveform lookup,
staged media operations, sequential decoder sessions and block-based plugin processing. Reuse these
contracts. The findings
below describe the original baseline before this refactor.

## Decision and scope

Keep the existing editor, project format, mixer, transport clock and hardware
adapters. Change how decoded audio is stored and supplied to them. Use one
block-reading path with two stores: RAM for small assets and a disposable,
seekable PCM cache for larger assets. Choose by **bytes and available budget**,
not extension or duration. One project can use both.

First release: decode an asset once, to completion, before it is editable.
Stream **playback and offline reads** from that result. This trades import time
and local disk space for predictable seeking and bounded RAM. Show progress and
allow cancellation. Do not require an initial release to support editing during
decode, live recording monitoring or network streaming. Desktop builds now
reuse verified disk-backed PCM and waveform levels across sessions.

Success means a long asset can be imported or recorded, edited, played from
any position, processed, saved, reopened, and exported within supported format
and resource limits. Moving the failure from import to the first effect, seek,
or project reopen is not success. Never silently truncate audio, discard a take,
substitute silence in a file, drop an effect, or reduce the project rate.

## Original findings and smallest useful changes

| Original code | Finding | Decision |
|---|---|---|
| `AudioNest.Hardware.SoundFlow/SoundFlowBackend.Codecs.cs`, `SoundFlowBackend.cs` | Reads decoder blocks, then accumulates `List<float>`, copies to an array and may resample/convert entire arrays. `MaximumAssetSeconds = 600` protects this path. | Keep the codec selection. Add a bounded block-output path and a stateful conversion fallback. |
| `AudioNest.Hardware/AudioContracts.cs` | `DecodedAudio` requires one `float[]`. SoundFlow 1.4.2's `ISoundDecoder.Decode(Span<float>)` returns sample counts; `Length` can be unknown and `Seek` takes an `int`. | Add a small synchronous block sink contract at the hardware boundary. Don't make live playback seek compressed decoders. |
| `AudioNest.Audio/AudioLibrary.cs` | `AudioBuffer` owns all PCM and two peak arrays. Library keys are already `(asset ID, PCM format)`. | Keep the public buffer identity, library lookup and in-memory constructor. Hide storage inside the buffer. |
| `RenderPlan.cs`, `RenderPlan.Preparation.cs`, `AudioTransport.cs` | Stereo DSP already uses 1,024-frame quanta, but `FillClip` reads one sample at a time. Normalization uses the same mixer outside playback. | Read contiguous ranges into existing scratch. Distinguish realtime from exact offline reads; share all DSP. |
| `AudioExporter.cs`, `WaveExporter.cs`, `ClipExport.cs` | Both export paths already use bounded blocks, temporary output and independent graphs. Classic RIFF sizes are 32-bit. | Keep exporters and clip isolation. Preserve the explicit WAV size check. |
| `AudioNest.Plugins/PluginRenderCache.cs`, `PluginAudioRenderer.cs` | A plugin can allocate the **whole clip or project**, then another array per plugin. Native processing itself already uses 1,024-frame blocks. | Change offline baking to read/write blocks with the same storage builder. Keep native instances out of live playback. |
| `MainViewModel.Files.cs`, `.Effects.cs`, `.Playback.cs`, `MainViewModel.cs` | Import, Open and rate conversion call `Decode` directly. Stop reuses import. Some expensive preparation still runs synchronously after `await` or inside `Edit`. | Route these paths through one staged loader. Move only potentially long scans/bakes to background work. |
| `TimelineControl.cs`, `TimelineRulerControl.cs`, `RecordingPreview.cs` | Painting already clips to the viewport. Partial peak ranges scan PCM. Recording stores `40 * 600` peaks and copies the growing prefix each tick. | Keep viewport drawing; provide bounded peak tiles and incremental recording updates. |
| `ProjectSession.cs`, `JsonProjectStore.cs`, `MainViewModel.Timeline.cs` | History retains metadata for 200 edits. Save copies original media by content hash. Clipboard buffers survive New/Open. | Preserve source paths, IDs and project version. Manage derived data lifetimes separately. |

**Alternatives considered.** Raising the cap or mapping one giant array still
risks peak RAM spikes or page faults on the audio thread. Seeking original
compressed files per clip adds decoder state, unreliable seek precision and
repeated resampling. Rendering the entire mix ahead on another thread would
change seek, meter, live-edit and DSP handoff timing. Start with source
read-ahead instead. Revisit only if measured callback costs justify it.
No new solution project, database, native dependency or domain storage type
is needed for this design.

## Boundaries and ownership

```text
original import / finalized take / project media
    -> SoundFlow decoder + conversion (worker)
    -> bounded AudioBuffer builder -> RAM or session PCM + peaks
                                    -> exact reads: analysis, plugin bake, export
                                    -> peak tiles: timeline
                                    -> read-ahead worker -> resident PCM pages
                                                        -> RenderPlan -> output
project save -> original media only; never cache files
```

### 1. Decode and storage

- Use `IAudioDecoderFactory.OpenDecoder` and read sequential frames into
  borrowed blocks. Check the actual decoder format before conversion and
  pass cancellation through `IAudioFileDecoder.Read`. Keep `Decode` as a size-guarded convenience where
  arrays are explicitly needed; **no** fallback to whole-file decode for a
  long or unknown-length production file.
- Keep the existing MiniAudio/FFmpeg routing. Count actual complete frames with
  `long`; metadata is an estimate, not an allocation or end condition. Carry
  incomplete interleaved frames across reads, reject malformed final frames,
  empty input, invalid counts and nonfinite output. Check cancellation between
  decode, conversion, write and peak blocks.
- Use decoder-native target conversion when it matches current behavior.
  For mismatched rates, characterize the existing one-shot `ResampleLinear`
  first. Carry fractional phase and boundary samples across chunks, preserve
  rounding, channel conversion order and final sample count. Compare against
  the old path for every codec. Existing saved projects require exact decoded
  lengths on reopen; do not relax that validation to mask a discrepancy.
- Keep `AudioBuffer.Format`, `FrameCount`, identity and existing RAM behavior.
  Implement `IAudioSource` with separate real-time and offline readers.
  RAM uses a slice copy. Disk uses checked 64-bit offsets, positional
  reads and a read-exactly loop on workers. Limit `int` to bounded block
  lengths. Keep production mixing and plugin baking block-based.
  `Sample` must never hide a synchronous disk read in a real-time/UI caller.
- Build in bounded chunks. For known large inputs write to disk immediately.
  For unknown lengths, spill once at the RAM threshold, writing prior chunks
  in order and releasing them. Reserve memory before growing; account for any
  final compaction copy. Use the same builder for synthetic plugin sources.
- Store project-rate, interleaved float32 stereo, preserving current gain and
  headroom. A mono source is duplicated for the graph. Never fold a stereo
  source because its track or playback device is mono. Keep the original file
  and original channel count intact. Use a simple versioned cache header
  (format, frame count, data length, identity) and peak sidecar. Validate sizes
  and offsets on read. Do not use RIFF for internal data.

### 2. Cache budget, lifetime and failure recovery

At 48 kHz, stereo float PCM costs `48,000 × 2 × 4` bytes/sec: **1.38 GB/hour**
in decimal units, or **5.53 GB/hour** at 192 kHz. A second rate, plugin
intermediate, saved media and export can coexist. Disk-backed is not disk-free.

- Start experiments with a **256 MiB shared managed media budget**: 96 MiB
  small PCM (16 MiB per asset), 96 MiB playback pages, 32 MiB waveform tiles,
  32 MiB staging/scratch. These are tuning hypotheses, not measured guarantees
  or a process-wide limit. Account for concurrent jobs, clipboard, rate variants
  and plugin results. Track DSP, native codecs and OS file cache separately.
  Spill new assets instead of repeatedly evicting active small ones.
- Use an app-local `AudioNest/Cache` directory separate from `Media`, settings
  and project folders. Start with a unique session directory and ownership
  lock. Stage files privately; close/validate and publish a complete entry only
  on success. Restrict cleanup to owned entries, avoid following links, and
  skip active sessions. Recover abandoned partials after crashes. Never delete
  original takes, imported working media or portable project media as cache.
- Estimate needed bytes before known-size jobs; check remaining space while
  writing, reserve headroom for finalization, handle full disk, access denial,
  short reads and ejected volumes. Bound concurrent jobs and open handles.
  Remove failed stages. Report the operation, path and recovery action.
  A damaged cache can be rebuilt from an unchanged original off-thread; never
  silently swap in changed media. See [architecture](ARCHITECTURE.md) for
  the content-hash cache, eviction policy and active handle ownership.
- Make ownership explicit: staged jobs, library variants, clipboard, prepared
  plans, plugin cache and independent exports retain the backing store while
  needed. Keep reachable undo/redo variants available, including prior rates.
  Start with session retention for library variants, releasing on New/Open;
  if disk pressure requires earlier reclamation, enumerate reachable snapshot
  keys before pruning. Clipboard pins survive library clear, and pasted aliases
  can share one backing store. Never key a file by GUID alone across projects.
- Release replaced plans only after the callback has acknowledged the new
  generation or the device is quiescent. Retire files, handles and workers on
  a control/background thread, including superseded unrendered plans. Stop
  workers before closing handles. Test shutdown, repeated Open and cancelled
  staging. Avoid making domain records disposable.

### 3. Playback, seeking and live edits

- Keep `AudioTransport` the clock owner. `RenderPlan` resolves audible clips
  and source offsets as today. Derive a compact read-ahead schedule from
  prepared clips, including plugin results. Intersect the upcoming timeline
  interval with clip ranges and translate to source frames. Include upcoming
  starts, overlapping clips, repeated assets and distant source offsets;
  deduplicate identical page requests. Skip gaps and muted material.
- A bounded worker pool fills preallocated pages using positional reads.
  Prototype 8,192-frame stereo pages (64 KiB), targeting ~1 second ahead
  at normal load. Prioritize the next callback across **all** voices before
  extending any one voice. Adapt lookahead to rate, overlap, measured disk
  latency and budget. Reserve a minimum working set for the largest tested
  callback plus boundary pages. If it cannot fit, fail preparation explicitly
  rather than thrashing. Never allocate a full-project page table per clip.
- Publish immutable ready ranges with generation tags. Prototype a bounded
  slot table with reader pins and revalidation or a double-buffered read view
  with callback acknowledgement. A worker must not overwrite a page until
  readers have finished. Prove the protocol under delayed completion, rapid
  reuse and shutdown before selecting it. No callback locks, waits, file I/O,
  decoding, memory mapping faults, task creation, allocation, logging or UI.
- Prime disk-backed playback asynchronously before starting the device;
  preserve immediate play for resident sources. Cancel outdated primes on
  seek, pause, stop, device/rate change, New/Open and close. Ruler drags
  coalesce to the latest position. Never resume after a later pause. Keep
  position tied to consumed frames, not bytes prefetched or rendered ahead.
- For same-format live edits, reuse unchanged pages. Prime newly audible
  ranges against the **current** cursor before exchanging plans. Keep the
  previous valid graph playing while preparing; reject stale results. Preserve
  `AdoptStateFrom`, seek resets, track pan/layout, mono output fold and meters.
- Implement `TryReserve`/`Release` by pinning resident pages for the requested
  range. Support overlapping reservations and roll back partial pins on failure.
  Preserve the engine's **whole-callback** retry: silence the callback, hold
  position and processor state at its start, count one underrun and request
  refill via bounded shared state. Resume there once ready. A persistent read
  failure pauses playback and reports an error from the control thread. Test
  device block sizes smaller/larger than a quantum and the mono output adapter.
  Offline reads must instead wait for correct data or fail the operation.

### 4. Waveforms and recording

- Build both source extrema and true mono-fold extrema incrementally using
  the existing 256-frame base; preserve anti-phase cancellation. Aggregate
  coarser levels on disk. Keep a small overview and only visible/nearby tiles
  resident within budget. Load asynchronously on viewport/zoom changes; paint
  a coarse preview until exact tiles arrive. Preserve partial-edge accuracy
  using worker-generated detail tiles. No disk reads in `TimelineControl.Render`.
  Check long timeline pixel casts, zoom-to-fit, high DPI and distant offsets.
- Replace the fixed preview prefix and full-prefix `Snapshot()` copy with a
  bounded single-producer queue of peak windows, absolute frame indices and
  incremental UI/worker aggregation. Retain older peaks in tiles. Preview lag
  must never stall capture; distinguish lost preview data from lost audio.
  Rebuild authoritative peaks from the finalized take.
- Keep `Record` → `StopAsync` → `ImportCoreAsync`. Validate the installed
  SoundFlow recorder's actual WAV encoding, bytes/frame, large-file support,
  callback behavior and finalization errors **before** promising take lengths.
  If classic RIFF is the constraint, calculate a safe stop boundary from the
  actual format, warn in advance and finalize before overflow. Test at 192 kHz.
  Treat RF64 or seamless segmentation as a separate decision requiring
  decoder, portability and one-take editing tests.
- The stock recorder currently handles file output on capture callbacks.
  Measure sustained capture under disk contention. If unsafe, move only the
  adapter's writer behind a preallocated ring and background encoder; quiesce,
  drain, finalize and close in that order. On overflow/write failure stop and
  report the affected take; never silently skip recorded frames. Do not claim
  reliable long capture until verified. Preserve finalized takes on cancelled
  import or insufficient cache space and display their recovery path.

### 5. Offline effects, plugins and export

- Use exact worker reads for normalization scans, clip/track plugin preparation
  and export. Share the same range math, mix order and processors as playback,
  with independent cursor, scratch and DSP state. Retain analysis reuse and
  existing gap/tail handling. Never analyze an incomplete live cache view.
- Replace whole-array `IPluginAudioRenderer.Render` inputs/results for long
  jobs with a block reader/writer. One instance per stage for the entire pass,
  not per block. Preserve the 1,024-frame native block contract, routing,
  latency drain/discard, state, unavailable-plugin behavior, exact length and
  finite-sample checks. Respect plugin thread affinity; verify on native VST
  fixtures before moving work between threads.
- Start with sequential staged passes, releasing intermediates after their last
  reader. Measure the actual preceding output for each normalizer; never reset
  delays at page boundaries. Track bakes currently span the whole project,
  including silence. Do not skip gaps in stateful plugins. Preflight sparse
  timelines and temporary disk cost. Fuse compatible stages only if measured
  I/O warrants it. Publish prepared entries atomically after graph success.
- Keep `AudioExporter.RenderBlocks` and atomic destination replacement. Check
  cancellation through graph preparation, encoding and finalization. Prioritize
  playback over concurrent offline I/O. Preserve clip export isolation and
  stereo export with mono output selected. Test large encoder counters and
  surface format-specific limits before lengthy work where possible.

### 6. Desktop integration and consistency

- Extend `AudioLibrary.DecodeAsync` and `StageAsync` with storage selection.
  Preserve `ProjectAudioSession` staging for import, recording finalization,
  Open and sample-rate conversion. Keep the previous project, clock, history
  and cache on failure.
- Continue using immutable project snapshots and UI-thread publication.
  Reuse `RunAsync` for progress, cancellation and busy guards. Avoid running
  mutable library/registry operations concurrently. Snapshot dependencies,
  serialize conflicting preparation jobs, and check project revision and
  cancellation before commit. Use an asynchronous slow path for disk scans
  and large plugin bakes triggered by edits, history or previews. Coalesce
  superseded slider previews; release commits once. Keep ordinary edits fast.
- Preserve device preferences, same-rate clipboard rules and project-rate
  conversion from original media. Cancel/close must drain pending work safely.
  Surface buffering, out-of-space, unreadable media and recording recovery
  through the existing status/error UI; no new settings screen initially.

## Delivery sequence and gates

Each step should be independently reviewable. Force the disk path in tests with
tiny budgets instead of adding a user-facing experimental mode.

1. **Baseline and spikes.** Capture reference PCM, waveform peaks, frame
   counts, allocations and timings. Probe decoder/resampler parity, recorder
   limits, plugin affinity and page publication. Prototype one long WAV with
   seek, overlapping clips and a slow reader. Record results and revise budgets
   before committing to concurrency or recording changes.
2. **Block seam in RAM (implemented in the engine refactor).** Keep contiguous
   reads in `AudioMixer` and offline consumers. Require matching audio, effect
   state handoff, export and zero callback allocation on the current suite.
3. **Bounded ingestion and cache.** Implement spill, validation, lifetimes,
   exact reads and peak creation. Exercise real codecs, cancellation, rollback,
   clipboard and rate variants with forced spill. No disk playback yet.
4. **Playback and timeline.** Add prefetch, priming, seek cancellation, miss
   recovery, retirement and viewport tiles. Require deterministic slow-disk
   tests and memory/latency measurements before enabling disk-backed plans.
5. **Long-job integration.** Wire staged desktop operations, background scans,
   bounded plugin passes, exports and cancellation. Verify failure atomicity
   and UI responsiveness during long projects and edits.
6. **Long takes.** Implement incremental previews, verified recorder limits
   and any justified writer changes. Confirm a take beyond ten minutes imports
   as one undoable clip and remains recoverable after a failed import.
7. **Release.** Remove the duration guard from streaming application paths,
   retain explicit resource/format checks, update README, architecture,
   testing and roadmap, and run the matrix below. A failed gate keeps the
   feature gated; do not revert to unbounded whole-file decoding.

## Verification and acceptance

| Area | Required evidence |
|---|---|
| Audio parity | Force RAM and disk for the same source; compare frame counts, exact lossless PCM where unchanged, established codec tolerances otherwise. Cover odd block boundaries, source offsets, trim, split, groups, overlap, silence, last frame, anti-phase, effects, normalization and plugin latency. |
| Channels and persistence | Stereo take on mono track → save/reopen → stereo track restores L/R and original bytes. Mono take on stereo track duplicates L/R. Independent input/output settings, pan, channel changes during playback, mono output clock and stereo exports. |
| Large data | Generate 599/600/601-second cases, unknown lengths, 8–192 kHz conversions, empty/truncated data, page boundaries and sparse synthetic offsets above 2 GiB, 4 GiB and `int.MaxValue` frames. Simulate large offsets cheaply in CI. |
| Real-time behavior | Existing `AudioAllocation` gate plus forced disk hits, misses, seek, live replacement and mono output. Instrument reads to fail if invoked by callback or UI draw. Inject slow, partial, stale and failing reads deterministically; verify clock, silence, recovery and no recycled-page corruption. |
| Lifetime and errors | Cancel every stage; inject disk-full, locked files, invalid cache, device failure and abrupt shutdown. Exercise clipboard across New/Open, undo/redo rate changes, duplicate IDs across projects, export while playing, two app instances, and repeated disposal. No leaked handles, lost media or half-published project. |
| Performance | Compare 10-minute, 1-hour and 4-hour sessions at the same active voice count. Track managed/native memory, disk usage, open handles, import time, seek-to-audio, callback duration, queue depth and underruns. Managed PCM/peak/page use must plateau within budget, not scale with duration. |
| Platform | Run CI's Debug/Release compatibility, functional and isolated allocation groups on Windows x64, Linux x64 and both macOS architectures, macOS library checks and Windows Native AOT. Run native VST smoke tests and real capture/playback separately. |

Initial manual benchmark targets, to validate in step 1: eight concurrent
48 kHz stereo tracks on a local SSD, 256-frame callbacks, no steady-state
underruns in 30 minutes, p99 callback below half the device period, p95
seek-to-audio under 250 ms. Repeat under background export and at high rates,
reporting supported concurrency separately. Run multi-hour soak, sustained
capture, low-space and recovery checks outside routine CI. Publish the machine,
device, storage and measured results; timing-sensitive thresholds do not belong
in shared-runner unit tests.

**First implementation milestone:** prove bounded decode → disk → exact offline
read → prebuffered playback for one WAV, with an unchanged project file and a
RAM/disk comparison test. Use that evidence to decide whether any broader
architectural change is warranted.
