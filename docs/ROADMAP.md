# Feature status and next milestones

| Technical-document requirement | MVP status |
|---|---|
| Multitrack timeline with waveforms | Implemented; grouped selection/dragging, rename, resizable tracks |
| Split/delete/move shortcuts | Implemented; razor, edge trims, cut/copy/paste, and context menus |
| Non-destructive editing | Implemented; shared sources and bounded undo/redo |
| Clip, segment, and track effects | Focused Clip/Track Inspector; collapsible, drag-reorderable sections; add-only scoped Effects menu; independent global volume; split clips define segments |
| Effect Packages | Named local library; independent grouped clip/track instances; existing built-in/plugin editors; group bypass, explicit reset/update, import/export, project/library history; no nesting |
| Compressor/limiter/normalizer | Implemented: stereo-linked dynamics and analyzed sample-peak normalization; legacy hard clipper retained |
| Noise reduction/amplifier | Implemented: manual-floor multiband downward expansion and dB gain; no learned-profile/AI denoising |
| Reverb/echo/distortion | Implemented: bounded algorithmic reverb/feedback delay and soft saturation; clip/project edges truncate tails |
| Independent pitch, tempo, speed | Not implemented |
| VST 2.x / 3.x | Registered mono/stereo effects; isolated scans, native/generic editors, saved state, latency-compensated prepared audio; Windows x64 verified |
| Microphone recording | Stereo or mono capture from the selected input, live waveform draft, finalized WAV imported as a clip |
| Audio device selection | Edit-menu input/output window; app-wide persistent preferences, System default, Refresh and missing-device diagnostics |
| Effects automatically applied while recording | Not implemented; raw capture preserved |
| Save/open projects | Versioned JSON and portable sibling media folder |
| Multiple formats/rates | WAV/MP3/FLAC through MiniAudio; AAC/M4A/OGG through FFmpeg; normalized to project rate |
| Disk-backed media | Hybrid RAM/disk PCM without a fixed import duration limit, playback read-ahead, viewport waveform refinement, bounded plugin bakes and capture writer |
| Audio cache | Persistent decoded PCM and peaks, content validation, automatic eviction and Edit-menu usage, limit and clear controls |
| Audio diagnostics | Modeless View-menu report, repeatable benchmarks, lifecycle stress, accelerated playback/capture and opt-in physical device runs |
| Large WAV files | One WAV option; automatic RIFF/RF64 export, capture and recovery, plus BW64 import |
| Editable project sample rate | Edit-menu typed/preset 8–192 kHz conversion from original media; time-preserving, undoable |
| Multiple output codecs | Project mixdown and right-click individual clip export with clip/track processing; WAV PCM16, MP3, AAC/ADTS, OGG, FLAC with 36-bit frame counts |
| Avalonia / C# / four layers | Implemented |
| Decoupled playhead | Device-frame clock; live graph handoff keeps track controls from stopping playback |
| Ahead-of-time compilation possible | Windows x64 Native AOT verified; other RIDs pending |

## Suggested sequence

1. **Recording reliability and larger projects**
   - [Disk-backed audio streaming implementation plan](DISK_STREAMING_PLAN.md)
   - Sustained capture/playback and cross-platform validation, device latency
     settings and dropout recovery.
   - [Audio health](AUDIO_HEALTH.md): collect platform baselines and sustained physical device results.
   - Autosave/recovery, relinking, project rename UI.
2. **Editing ergonomics**
   - Range selections, fades/crossfades, ripple options, duplicate, accessibility,
     and configurable shortcuts; group clipboard/dragging, trims, and snapping exist.
3. **DSP**
   - Post-clip/project tail expansion, pre-roll, latency compensation, meters, automation.
   - Convolution reverb, oversampled distortion, learned noise profiles/advanced denoising, true-peak/LUFS analysis.
   - Background/progress/cancel orchestration for normalization/noise profiling.
   - Independent time stretch/pitch shift behind a dedicated processor adapter.
4. **Production recording**
   - Dry/wet recording policy, effects monitoring, overdub transport, latency calibration.
5. **Plugins and formats**
    - Live native processing with bounded retirement/reset, automation, and crash
       recovery/isolation; finer-grained plugin progress and macOS worker validation.
    - Wider plugin/editor/platform acceptance, sidechains, MIDI/instruments, and
      optional architecture bridges.
   - Codec quality/bitrate controls and per-platform codec acceptance; complete
     release-specific FFmpeg source/relink packaging and license review.
6. **Distribution**
   - Per-platform hardware acceptance and AOT smoke tests, installers, signing,
     microphone permission manifests, dependency notices, and update strategy.
