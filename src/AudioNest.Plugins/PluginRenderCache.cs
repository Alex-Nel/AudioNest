using System.Collections.Immutable;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Plugins;

/// <summary>
/// Bakes only chains containing plugins, preserving source media/domain records.
/// Latency is removed per plugin before mixing. Native lifetimes end here.
/// Playback, seek, live graph replacement, and export use ordinary managed buffers.
/// </summary>
public sealed class PluginRenderCache(IPluginAudioRenderer renderer, PluginRegistry? registry = null) : IPluginPlanBuilder
{
    private string? _availability;
    private sealed record Cached(object Description, int Rate, bool Mono, long Duration, AudioBuffer[] Sources, Guid Asset, AudioBuffer Buffer);
    // Indexes are immutable after publication. Each staged plan replaces its own
    // index, so an export or failed preparation cannot evict playback's bakes.
    private IReadOnlyDictionary<Guid, Cached> _cache = ImmutableDictionary<Guid, Cached>.Empty;

    public IPluginPlanBuilder Fork() => new PluginRenderCache(renderer, registry)
    {
        _availability = _availability,
        _cache = _cache
    };

    /// <summary>Invalidate prepared audio when plugin availability or registry state changes.</summary>
    public void Clear() => _cache = ImmutableDictionary<Guid, Cached>.Empty;

    /// <summary>Bake plugin-containing chains into managed buffers before building a playback graph.</summary>
    public RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (registry is not null)
        {
            var stamp = $"{registry.Revision}:" + string.Join("|", registry.Entries.Select(e => $"{e.Key}:{e.Available}"));
            if (_availability != stamp) Clear();
            _availability = stamp;
        }
        project.Validate();

        var format = new PcmFormat(project.SampleRate, 2);
        var assets = project.Assets.ToBuilder();
        var buffers = new Dictionary<Guid, AudioBuffer>();
        var staged = new Dictionary<Guid, Cached>();
        var preparedClips = new HashSet<Guid>();

        // Synthetic assets exist only in the prepared graph; the serializable project stays untouched.
        AudioBuffer Resolve(Guid id) => buffers.TryGetValue(id, out var buffer) ? buffer : getBuffer(id);
        static bool HasPlugins(ImmutableArray<EffectSpec> chain) => EffectPackages.Active(chain).Any(e => e.Kind == EffectKind.Plugin);

        // Reuse unchanged audio or stage a replacement without changing the working cache yet.
        Cached PrepareBuffer(Guid id, object description, bool mono, long duration, AudioBuffer[] sources, Func<float[]> render)
        {
            // Layout/rate/source identity all affect audio, even when effect settings are unchanged.
            if (!_cache.TryGetValue(id, out var cached) || !Equals(cached.Description, description) ||
                cached.Rate != project.SampleRate || cached.Mono != mono || cached.Duration != duration ||
                !cached.Sources.AsSpan().SequenceEqual(sources))
            {
                var audio = new AudioBuffer(new DecodedAudio(format, render()), cancellationToken);
                cached = new(description, project.SampleRate, mono, duration, sources, Guid.NewGuid(), audio);
            }

            staged.Add(id, cached);
            assets.Add(new AudioAsset(cached.Asset, "prepared-plugin-audio", cached.Buffer.FrameCount));
            buffers.Add(cached.Asset, cached.Buffer);
            return cached;
        }

        var tracks = ImmutableArray.CreateBuilder<AudioTrack>();
        foreach (var track in project.Tracks)
        {
            var mono = track.Layout == TrackChannelLayout.Mono;
            var clips = ImmutableArray.CreateBuilder<AudioClip>();

            foreach (var clip in track.Clips)
            {
                if (!HasPlugins(clip.Effects) || clip.Muted)
                {
                    clips.Add(clip);
                    continue;
                }

                var source = getBuffer(clip.AssetId);
                if (source.Format != format) throw new InvalidDataException("Plugin source format differs from project.");

                var cached = PrepareBuffer(clip.Id, clip, mono, clip.Length, [source], () =>
                {
                    // Clip gain and mono folding precede its effect chain; pan stays in the live mixer.
                    var samples = Allocate(clip.Length);
                    var reader = source.Source.Offline;
                    for (long at = 0; at < clip.Length; at += AudioBlock.Frames)
                    {
                        var block = samples.AsSpan((int)at * 2, (int)Math.Min(AudioBlock.Frames, clip.Length - at) * 2);
                        reader.Read(clip.SourceOffset + at, block, cancellationToken);
                        AudioBlock.ApplyClipInput(block, mono, clip.Volume);
                    }

                    return Process(samples, clip.Effects, format, cancellationToken);
                });

                // The baked source already includes clip effects and gain, so remove
                // those from the prepared record to avoid applying them a second time.
                clips.Add(clip with { AssetId = cached.Asset, SourceOffset = 0, Volume = 1, Effects = [] });

                // Remember folding was already done; downstream mixing must not average it again.
                preparedClips.Add(clip.Id);
            }

            var prepared = track with { Clips = clips.ToImmutable() };

            // Effects can be inserted on an empty track before any media exists.
            // Keep their descriptions in the domain, but no native/built-in chain
            // should be instantiated for a zero-duration prepared project.
            if (HasPlugins(track.Effects) && project.Duration == 0)
                prepared = prepared with { Effects = [] };

            if (HasPlugins(track.Effects) && project.Duration > 0)
            {
                var cached = PrepareBuffer(track.Id, track, mono, project.Duration, prepared.Clips.Select(c => Resolve(c.AssetId)).ToArray(), () =>
                {
                    // Raw track mix: final output ceiling belongs after all track processing.
                    var sourceProject = project with
                    {
                        Assets = assets.ToImmutable(),
                        Tracks = [prepared with { Muted = false, Solo = false, Pan = 0, Effects = [] }]
                    };

                    var sourcePlan = new RenderPlan(sourceProject, Resolve, limitOutput: false, preparedClips: preparedClips,
                        centerMonoOutput: false, cancellationToken: cancellationToken);
                    var samples = Allocate(project.Duration);
                    sourcePlan.Render(0, samples, cancellationToken);

                    return Process(samples, track.Effects, format, cancellationToken);
                });

                // Replace the baked track mix with one synthetic full-duration clip.
                // Track pan and final mono centering still belong to the live render plan.
                prepared = prepared with
                {
                    Volume = 1,
                    Effects = [],
                    Clips = [new AudioClip { Id = Guid.NewGuid(), AssetId = cached.Asset, Length = project.Duration, Name = track.Name }]
                };
            }

            tracks.Add(prepared);
        }

        var plan = new RenderPlan(project with { Assets = assets.ToImmutable(), Tracks = tracks.ToImmutable() }, Resolve,
            previous: previous, preparedClips: preparedClips, cancellationToken: cancellationToken);

        // Publish the cache only after the entire graph succeeds; failed native
        // preparation must not retain partial buffers or evict the working ones.
        cancellationToken.ThrowIfCancellationRequested();
        _cache = staged;
        return plan;
    }

    /// <summary>Process active built-in and native effects in their original serial order.</summary>
    private float[] Process(float[] samples, ImmutableArray<EffectSpec> chain, PcmFormat format, CancellationToken cancellationToken)
    {
        // Preserve serial order across built-in/native boundaries, including normalizer input scans.
        var audio = new PluginAudioStream(samples, format.SampleRate, cancellationToken);
        foreach (var spec in EffectPackages.Active(chain))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (spec.Bypassed) continue;

            if (spec.Kind == EffectKind.Plugin)
            {
                renderer.Process(spec.Plugin!, audio);
                continue;
            }

            var effect = BuiltInEffectFactory.Shared.Create(spec, format);
            if (effect is IPeakNormalizer normalizer)
            {
                // This array contains the actual output of every preceding effect,
                // including plugins, so normalization measures the correct input.
                double peak = 0;
                audio.Transform(block => peak = AudioBlock.Peak(block, peak));
                normalizer.SetInputPeak(peak);
            }

            audio.Transform(block =>
            {
                effect.Process(block);
                foreach (var sample in block)
                    if (!float.IsFinite(sample)) throw new InvalidDataException("Effect chain produced non-finite audio.");
            });
        }

        return samples;
    }

    /// <summary>Allocate stereo preparation storage only when its sample count fits a managed array.</summary>
    private static float[] Allocate(long frames)
    {
        if (frames > Array.MaxLength / 2) throw new InvalidDataException("This plugin chain is too long to prepare in memory.");
        return new float[checked((int)frames * 2)];
    }
}
