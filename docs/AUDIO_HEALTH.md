# Audio health and acceptance testing

## Reproduce a problem

Open **View → Audio Diagnostics…** and leave the window open while working.
Choose **Reset counters**, reproduce the issue, then **Copy report**. The report
is built from numeric observations and fixed labels. It excludes project names,
paths, device IDs, plugin names, exception messages and audio. Nothing is sent
automatically. The window refreshes once per second. Cache size is sampled on a
worker every 15 seconds, without pruning files or waiting on the publication lock.

| Reading | Interpretation |
| --- | --- |
| Render load | Total timed render duration divided by the corresponding output frame budget. This is not whole-process CPU usage. An over-budget callback took longer than its own block. Timing runs only while enabled. |
| Buffer misses | Callbacks that could not reserve/render their input and retried without advancing the clock. This is not a count of hardware driver dropouts. |
| Disk voices, ready time, pages | Scheduled disk clips in the installed graph, current window coverage ahead of the cursor and actual page fills. Throughput divides logical PCM bytes by time spent reading pages, excluding idle time. It is not physical device bandwidth. |
| PCM, pages and leases | Storage reservations, playback page pool (including a retiring reader until it releases the pool), completed storage-backed buffers and retained references to them. Initial builder ownership is not a lease. History, clipboard and detached work can legitimately keep buffers alive. |
| Managed / process | Estimated managed heap and process working set. These overlap. Neither is the PCM budget. |
| Cache | Hits, attempted misses and entries removed by quota, expiry or clearing. The editor and its drafts can share these counters. Disabled or bypassed cache lookups do not count. |
| Capture | Current or last take. The writer reports queued frames, rejected frames after overflow or failure, and write errors. These cannot diagnose frames lost before the device delivered them. |
| Preparation / export | Completed graph builds include analysis, plugin work and scheduling. Bakes count clip/track replacements, not individual effects. Total export time includes preparation and worker scheduling. Rendering and encoding time runs from worker start through file publication. Speed is audio seconds per total elapsed second. These durations overlap; do not add them. |

`AudioDiagnostics.Snapshot()` samples independent counters, not a transaction.
Each window holds an independent timing request. Closing it leaves other
observers and explicit benchmark timing alone. Reset changes the observer's
baseline, never the device clock or worker state.
A job that spans reset contributes its whole duration on completion. Current
levels and the last take are retained. The callback has no listener or dispatcher
dependency and does not read files, lock or allocate to report timing.

## Reproducible Release workloads

From the repository root, with the normal SDK and native codecs available:

```powershell
./scripts/Test-AudioHealth.ps1 -Output artifacts/health/before.csv
./scripts/Test-AudioHealth.ps1 -Output artifacts/health/after.csv -Baseline artifacts/health/before.csv
./scripts/Test-AudioHealth.ps1 -AudioSeconds 3600
```

Use a quiet machine, the same runtime, build, CPU power mode and storage device.
Run separately from builds and other tests. The comparison CSV includes timing
and allocation deltas. By default increases over 25% are highlighted. Use
`-ThresholdPercent 15 -FailOnRegression` on a stable runner. Zero-byte baselines
flag any increase. Recheck outliers across several independent runs before
attributing a timing regression to code. Cold means an empty AudioNest cache,
not a flushed OS filesystem cache.

- `RenderMatrix` covers overlapping tracks (1–500), sparse timelines
  (100–100,000 clips), 44.1/48/96 kHz, 64/256/1024 frames, RAM, disk and mixed
  **offline** reads, normalization, gain and a deterministic plugin substitute.
  Each render row uses 100 warmups and 501 timed calls, reporting median, p95
  and managed bytes on the calling thread. DSP preparation, WAV decode/cache,
  resampling, waveform construction and export are individual elapsed times.
- `CompareCallbackInstrumentation` uses actual transport callbacks with a fake
  device. It alternates timing off/on and reports median ns per 256-frame
  callback over nine batches per mode after warmup. Run the isolated allocation
  partition in [TESTING.md](TESTING.md) for hard zero-allocation assertions.
- `RepeatedProjectReplacementRetiresVariantsWorkersAndTakes` runs 100 opens,
  2,000 seeded seeks and live edits, undo/redo, rate switches and mock takes.
  After each reset, assert no owned files, RAM reservations, buffers or leases.
  Compare managed heap, private bytes, handles and threads at cycles 10, 50 and
  100. Runtime pools and GC can fluctuate; investigate sustained growth rather
  than expecting process memory to return to its startup value.
- `AcceleratedPlaybackCaptureAndExport` accepts 1–86,400 audio seconds. It feeds
  a synthetic device from disk, requests waveform peaks, exports WAV and sends
  the rendered blocks to the actual asynchronous capture writer. It waits for
  ready pages and ring space, records retries, and verifies clock and take sizes.
  Ten-second segments bound disk usage. This is **not** one continuous file,
  an independent microphone clock or a real-time scheduling test. For genuine
  >4 GiB and >2³¹-frame media use the long-file recipes in [TESTING.md](TESTING.md).

### Windows x64 reference observations

These local .NET 10 Release measurements are examples, not universal thresholds:

| Workload | Observed |
| --- | --- |
| Accelerated 3,600 s at 48 kHz | 122.5 s elapsed; 21,240 page reads, zero playback retries or writer drops |
| 100 project cycles | 2,000 randomized seeks; no retained scratch files; live storage buffers and leases returned to zero in the instrumented repeat |
| 256-frame callback with timing off / on | 2.57 / 2.65 µs median in the repeat; zero managed bytes in the isolated callback test |
| 100,000 sparse clips, 256-frame offline render | 2.0–2.2 µs median in three isolated matrix runs; no measured managed allocations |
| 30 s WAV cold / cached decode | 169 / 19 ms in the repeat |
| Native VST2 and VST3 fixtures | 20 editor opens per format, no earlier instance wrappers retained after collection |

The first comparison flagged five p95 changes above 25% (100 overlapping tracks,
1,000 sparse clips and three 1,024-frame RAM runs). None reproduced in three
isolated matrix reruns. Compare equivalent machine load and warmup conditions;
the reported callback cost does not include the UI timer or cache enumeration.

## Physical devices and platform acceptance

Run these only on a machine set up for audible output or microphone input.
Playback emits a quiet 440 Hz tone. Capture writes a temporary stereo float WAV
from the default input, about 1.29 GiB per hour. Normal test cleanup deletes the
take. A terminated test may leave it under the system temp `AudioNest.Tests` folder.

```powershell
./scripts/Test-AudioDevice.ps1 -Mode Playback -Seconds 3600
./scripts/Test-AudioDevice.ps1 -Mode Capture -Seconds 3600
```

Start with 60 seconds, then 1–8 hours (maximum 28,800 seconds). Check that the
test ran rather than skipped. Verify output cursor, wall time, no reported
underruns, capture length, no writer failure and zero rejected frames. Listen
independently for glitches; a count alone cannot prove acoustic continuity.

On Windows x64, Linux x64 and macOS Intel/Arm, record the OS, RID, runtime,
audio backend, sample rate, buffer size, build revision and duration alongside
each report. Keep device identifiers out of shared reports.

1. Run Debug and Release functional and isolated allocation suites, publish
   Native AOT, then repeat the manual editor checks in `TESTING.md`. On Windows
   run `Test-NativePlugins.ps1 -Scanner <published-exe> -EditorCycles 10` to
   exercise repeated VST2/VST3 Cancel/Apply and retained-instance checks.
2. Test a mixed disk/RAM session during export, zoom, rapid seeks, live effects
   and cache clearing. Compare playback and exported channel order, polarity,
   effect continuity, plugin latency and tails. Compare float paths exactly;
   account for quantization and lossy codec padding on encoded paths.
3. On disposable media exercise missing sources, corrupt cache, read-only and
   full volumes, denied or disconnected devices, failed plugins, cancelled work
   and process interruption during capture. Check the previous project, history,
   originals and existing export destination, then recover complete take frames.
   Record device disconnect limitations separately from writer failures.
4. Retain reports and mark each physical or native check **passed**, **failed**
   or **not run**. Simulation results do not qualify another platform or device.
