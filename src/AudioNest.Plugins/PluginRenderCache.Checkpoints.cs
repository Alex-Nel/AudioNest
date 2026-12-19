using System.Collections.Immutable;
using System.Diagnostics;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Plugins;

public sealed partial class PluginRenderCache
{
    private const int MaxPoints = 4;
    private sealed record Checkpoint(int Length, AudioBuffer Buffer, long Ticks, long LastUse);

    // Never reclaim another plan's leases mid-render. Under pressure drop a
    // less valuable point from the next index, freeing room on publication.
    private sealed class CheckpointPressure
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private double _ram, _disk;

        public void Miss(bool disk, long ticks, long frames)
        {
            ref var value = ref (disk ? ref _disk : ref _ram);
            lock (this) value = Math.Max(value, (double)ticks / frames);
        }

        public void Trim(Dictionary<Guid, Cached> staged, AudioStorage storage)
        {
            if (_ram > 0) TrimOne(false, _ram);
            if (_disk > 0) TrimOne(true, _disk);

            void TrimOne(bool disk, double threshold)
            {
                Guid victim = default;
                Checkpoint? remove = null;
                foreach (var (id, entry) in staged)
                {
                    foreach (var point in entry.Current.Points)
                    {
                        if (point.Buffer.IsDiskBacked != disk || point.LastUse >= _started) continue;
                        var age = Stopwatch.GetElapsedTime(point.LastUse, _started).TotalMinutes;
                        var value = point.Ticks / (point.Buffer.FrameCount * (1 + age));
                        if (value >= threshold) continue;
                        threshold = value;
                        victim = id;
                        remove = point;
                    }
                }
                if (remove is null) return;
                var cached = staged[victim];
                var points = cached.Current.Points.Where(p => p != remove).ToArray();
                staged[victim] = cached with { Current = cached.Current with { Points = points } };
                storage.RecordCheckpointEvictions(1);
            }
        }
    }

    private static ImmutableArray<EffectSpec> EffectsOf(object description) =>
        description is AudioClip clip ? clip.Effects : ((AudioTrack)description).Effects;

    // Each point belongs to exactly one immutable bake. Its key is the first
    // Length active effects of that bake, independent of package boundaries.
    private static int CommonPrefix(Cached prior, EffectSpec[] chain)
    {
        var count = 0;
        foreach (var effect in EffectPackages.Active(EffectsOf(prior.Description)))
        {
            if (count == chain.Length || effect != chain[count]) break;
            count++;
        }
        return count;
    }

    private Bake RenderChain(IPluginAudioRenderer host, AudioStorage storage, PcmFormat format, long duration, object description,
        bool mono, AudioBuffer[] sources, Cached? prior, Action<AudioSpool> renderInput, List<AudioBuffer> created,
        CheckpointPressure pressure, CancellationToken token)
    {
        var chain = EffectPackages.Active(EffectsOf(description)).ToArray();
        var points = new List<Checkpoint>(MaxPoints);
        Checkpoint? resume = null;
        var previous = prior?.Find(duration);
        // Trimming the final output is safe in certain cases, but a newly
        // appended processor may need the exact end of its upstream signal.
        if (previous?.Buffer.FrameCount == duration)
        {
            var common = CommonPrefix(prior!, chain);
            foreach (var point in previous.Points)
            {
                if (point.Length > common) break;
                resume = point;
                if (point.Length < chain.Length) points.Add(point);
            }

            // Appending to a completed chain can start at its final render
            // even when no intermediate buffers were affordable.
            if (common > 0 && common == EffectPackages.Active(EffectsOf(prior!.Description)).Count())
                resume = new(common, previous.Buffer, previous.Ticks, Stopwatch.GetTimestamp());
            else if (resume is not null && resume.Length < chain.Length)
                points[^1] = resume with { LastUse = Stopwatch.GetTimestamp() };
        }

        using var spool = storage.CreateBake(format, duration);
        if (resume is not null && !Restore(resume.Buffer, spool, token))
        {
            // Abandon a damaged private snapshot. A fresh input must start
            // at frame zero, never after a partially restored prefix.
            spool.Dispose();
            return RenderChain(host, storage, format, duration, description, mono, sources,
                null, renderInput, created, pressure, token);
        }
        storage.RecordCheckpointLookup(resume?.Ticks);
        if (resume is null) renderInput(spool);

        var audio = new SpoolAudioStream(spool, format.SampleRate, token);
        var ticks = resume?.Ticks ?? 0;
        var start = resume?.Length ?? 0;
        if (resume is not null && ReferenceEquals(resume.Buffer, previous?.Buffer)) Capture(start);

        for (var i = start; i < chain.Length;)
        {
            token.ThrowIfCancellationRequested();
            var before = Stopwatch.GetTimestamp();
            var end = spool.IsDiskBacked ? PassEnd(chain, i, _capture && points.Count < MaxPoints) : i + 1;
            var inputPeak = i == 0 && chain[i].Kind == EffectKind.Normalizer && description is AudioClip clip
                ? NormalizationAnalyzer.ClipInputPeak(sources[0], clip, mono, token) : null;
            ProcessPass(host, audio, chain.AsSpan(i, end - i), format, inputPeak, token);
            ticks += Stopwatch.GetTimestamp() - before;
            // Only the completed prefix is present in the spool. Intermediate
            // states within a grouped pass cannot be published as checkpoints.
            Capture(end);
            i = end;
        }

        var result = spool.CompleteBake(token);
        lock (created) created.Add(result);
        return new(Guid.NewGuid(), result, ticks, points.ToArray());

        void Capture(int length)
        {
            if (!_capture || length == chain.Length || points.Count == MaxPoints) return;
            var last = points.Count == 0 ? null : points[^1];
            var cost = ticks - (last?.Ticks ?? 0);
            // Spread slots across long chains. Favor expensive native stages
            // and boundaries just before another model or plugin runs.
            var gap = length - (last?.Length ?? 0);
            var slots = MaxPoints - points.Count;
            var expensive = chain[length - 1].Kind is EffectKind.RNNoise or EffectKind.Plugin;
            if (!expensive && cost < Stopwatch.Frequency / 50) return;
            if (gap * slots < chain.Length - 1 - (last?.Length ?? 0) &&
                chain[length].Kind != EffectKind.RNNoise && cost < Stopwatch.Frequency / 5) return;

            // A large disk round trip can cost more than a cheap effect.
            if (duration > storage.AssetLimit / ProjectPcm.BytesPerFrame &&
                duration > 65536 && cost / (double)Stopwatch.Frequency < duration * (double)ProjectPcm.BytesPerFrame / (128 << 20))
                return;

            var snapshot = storage.TryCheckpoint(spool, token, out var full);
            if (full) pressure.Miss(duration > storage.AssetLimit / ProjectPcm.BytesPerFrame, ticks, duration);
            if (snapshot is null) return;
            lock (created) created.Add(snapshot);
            points.Add(new(length, snapshot, ticks, Stopwatch.GetTimestamp()));
        }
    }

    private static bool Restore(AudioBuffer source, AudioSpool spool, CancellationToken token)
    {
        using var rental = new OfflineScratch(32768);
        var scratch = rental.Samples;
        for (long at = 0; at < source.FrameCount; at += scratch.Length / 2)
        {
            var block = scratch[..((int)Math.Min(source.FrameCount - at, scratch.Length / 2) * 2)];
            token.ThrowIfCancellationRequested();
            try { source.Source.Offline.Read(at, block, token); }
            catch (IOException) { return false; }
            spool.Append(block);
        }
        return true;
    }
}
