using System.Diagnostics;
using System.Globalization;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

/// <summary>Short correctness runs in CI. Test-AudioHealth.ps1 enables the larger measured workloads.</summary>
public sealed class AudioWorkloadTests
{
    private static string? Report => Environment.GetEnvironmentVariable("AUDIONEST_METRICS");

    private static void Record(string name, double value, string unit)
    {
        if (Report is { } path)
            File.AppendAllText(path, $"{name},{value.ToString("R", CultureInfo.InvariantCulture)},{unit}\n");
    }

    private static void Resources(string phase)
    {
        if (Report is null) return;
        // Sample only at quiescent checkpoints, never inside measured loops.
        var managed = GC.GetTotalMemory(true);
        using var process = Process.GetCurrentProcess();
        Record($"{phase}.managed", managed, "bytes");
        Record($"{phase}.private", process.PrivateMemorySize64, "bytes");
        Record($"{phase}.handles", process.HandleCount, "count");
        Record($"{phase}.threads", process.Threads.Count, "count");
    }

    [Fact]
    public async Task RepeatedProjectReplacementRetiresVariantsWorkersAndTakes()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodedFrames = 12000,
            DecodeAudio = (_, format) => new(format, Enumerable.Repeat(.25f, format.SampleRate / 2).ToArray())
        };
        var storage = new AudioStorage(temp.Path, 0);
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, storage));
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        var cycles = Report is null ? 3 : 100;
        var project = TestProjects.Create(backend.DecodedFrames);
        var transport = (AudioTransport)engine.Transport;
        var random = new Random(317);
        for (var i = 0; i < cycles; i++)
        {
            await session.OpenAsync(project, () => { });
            transport.Play();
            for (var j = 0; j < 20; j++)
            {
                var position = random.Next(backend.DecodedFrames - 128);
                transport.Seek(position);
                Assert.True(SpinWait.SpinUntil(() => backend.Output!.Started, 5000));
                var output = backend.Output!.Pull(128);
                Assert.Equal(position + 128, transport.Position);
                Assert.Equal(engine.Media[TestProjects.AssetId, project.MixFormat()].Sample(position, 0), output[0]);
                session.Edit("Live edit", p => p with { Name = $"Pass {j}" }, true);
            }

            transport.Stop();
            await transport.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            for (var j = 0; j < 20; j++) session.RestoreHistory(false);
            for (var j = 0; j < 20; j++) session.RestoreHistory(true);
            await session.ChangeSampleRateAsync(44100);
            await session.ChangeSampleRateAsync(48000);
            engine.Recording.Start(temp.Path, project.Tracks[0].Id, project.MixFormat(), null);
            var take = await engine.Recording.StopAsync();
            File.Delete(take.Path);
            session.New();
            Assert.Empty(Directory.EnumerateFiles(temp.Path));
            Assert.Equal(0, storage.ResidentBytes);
            Assert.Equal(0, engine.Diagnostics.Snapshot().LiveBuffers);
            Assert.Equal(0, engine.Diagnostics.Snapshot().Leases);
            if (i == 9 || i == 49 || i == 99) Resources($"cycle-{i + 1}");
        }
        Assert.Equal(cycles, backend.RecordingStops);
        Assert.Equal(0, transport.State.Underruns);
        Record("lifecycle.seeks", cycles * 20, "count");
    }

    [Fact]
    public async Task AcceleratedPlaybackCaptureAndExport()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("AUDIONEST_AUDIO_SECONDS"), out var value)
            ? Math.Clamp(value, 1, 86400) : 2;
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var storage = new AudioStorage(temp.Path, 0);
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, storage));
        const int rate = 48000;
        const int frames = 256;
        var block = new float[frames * 2];
        var project = TestProjects.Create(rate * 10);
        using var spool = storage.Create(project.MixFormat());
        var signal = Enumerable.Range(0, rate * 2).Select(i => .25f * MathF.Sin(i * .01f)).ToArray();
        for (var i = 0; i < 10; i++) spool.Append(signal);
        var started = Stopwatch.GetTimestamp();
        var buffer = spool.Complete();
        Record("waveform.build", Stopwatch.GetElapsedTime(started).TotalMilliseconds, "ms");
        engine.Media.Add(TestProjects.AssetId, buffer);
        engine.Publish(engine.Prepare(project), false);
        var transport = (AudioTransport)engine.Transport;
        var mix = Path.Combine(temp.Path, "mix.wav");
        var capture = Path.Combine(temp.Path, "capture.wav");
        engine.Diagnostics.TimingEnabled = true;

        // Bound disk use even for day-long runs. Pace the synthetic device against
        // ready pages and ring space; this measures correctness, not hardware xruns.
        long captured = 0;
        started = Stopwatch.GetTimestamp();
        for (var elapsed = 0; elapsed < seconds; elapsed += 10)
        {
            var total = rate * Math.Min(10, seconds - elapsed);
            transport.Play();
            Assert.True(SpinWait.SpinUntil(() => backend.Output!.Started, 5000));
            var export = engine.Export.ExportAsync(project, mix, AudioFileFormat.Wav);
            using (var writer = new TakeWriter(capture, project.MixFormat()))
            {
                for (var at = 0; at < total;)
                {
                    var count = Math.Min(frames, total - at);
                    if (transport.Reader!.Buffered(at) < count || writer.Metrics.PendingFrames > rate)
                        Assert.True(SpinWait.SpinUntil(() => transport.Reader!.Buffered(at) >= count &&
                            writer.Metrics.PendingFrames <= rate, 10000));
                    var output = block.AsSpan(0, 2 * count);
                    backend.Output!.Pull(output);
                    if (transport.Position == at)
                    {
                        // Window changed during reservation; retry the same frame.
                        Assert.True(transport.IsPlaying && transport.State.Underruns < 100 + elapsed);
                        continue;
                    }
                    Assert.Equal(at + count, transport.Position);
                    Assert.Equal(signal[at * 2 % signal.Length], output[0]);
                    Assert.Equal(output.Length, writer.Append(output));
                    if (at % 8192 == 0) buffer.Peak(at, at + count);
                    at += count;
                }
                Assert.Equal(0, writer.Metrics.DroppedFrames);
            }
            await export;
            transport.Stop();
            await transport.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var bytes = new FileInfo(capture).Length - WaveHeader.TakeBytes;
            Assert.Equal(total * 8L, bytes);
            captured += bytes / ProjectPcm.BytesPerFrame;
            File.Delete(capture);
        }
        Record("simulation.elapsed", Stopwatch.GetElapsedTime(started).TotalSeconds, "s");
        Record("simulation.audio", seconds, "s");
        Record("simulation.retries", transport.State.Underruns, "count");
        Record("simulation.pages", engine.Diagnostics.Snapshot().Pages, "count");
        Assert.Equal(seconds * (long)rate, captured);
        Assert.Equal((seconds + 9) / 10, engine.Diagnostics.Snapshot().Exports);
    }

    [Fact]
    public void CompareCallbackInstrumentation()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        const int count = 4096;
        const int frames = 256;
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(frames * count));
        engine.Publish(engine.Prepare(TestProjects.Create(frames * count)), false);
        var block = new float[frames * 2];
        var off = new List<double>();
        var on = new List<double>();
        for (var run = 0; run < 24; run++)
        {
            engine.Transport.Stop();
            var enabled = run % 2 == 0;
            engine.Diagnostics.TimingEnabled = enabled;
            engine.Transport.Play();
            var output = backend.Output!;
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++) output.Pull(block);
            var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
            if (run >= 6) (enabled ? on : off).Add(ns);
        }
        Record("callback.off", off.Order().ElementAt(4), "ns");
        Record("callback.on", on.Order().ElementAt(4), "ns");
        Assert.Equal(12 * count, engine.Diagnostics.Snapshot().Callbacks);
        Assert.Equal(0, engine.Transport.State.Underruns);
    }

    [Fact]
    public async Task RenderMatrix()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var source = TestProjects.Buffer(48000, .001f);

        foreach (var tracks in Report is null ? new[] { 10 } : new[] { 1, 10, 50, 100, 500 })
        {
            var project = TestProjects.Create(48000);
            project = project with
            {
                Tracks = [.. Enumerable.Range(0, tracks).Select(_ => TestProjects.Create(48000).Tracks[0])]
            };
            using var plan = new RenderPlan(project, _ => source);
            Measure($"overlap.{tracks}-tracks", plan, 256);
        }

        foreach (var clips in Report is null ? new[] { 1000 } : new[] { 100, 1000, 10000, 100000 })
        {
            var project = TestProjects.Create(48000) with
            {
                Tracks = [new AudioTrack
                {
                    Clips = [.. Enumerable.Range(0, clips).Select(i => new AudioClip
                    {
                        AssetId = TestProjects.AssetId, Start = i * 512L, Length = 256
                    })]
                }]
            };
            var start = Stopwatch.GetTimestamp();
            using var plan = new RenderPlan(project, _ => source);
            Record($"sparse.{clips}.prepare", Stopwatch.GetElapsedTime(start).TotalMilliseconds, "ms");
            Measure($"sparse.{clips}", plan, 256);
        }

        foreach (var rate in new[] { 44100, 48000, 96000 })
        {
            using var buffer = TestProjects.Buffer(rate, sampleRate: rate);
            using var plan = new RenderPlan(TestProjects.Create(rate) with { SampleRate = rate }, _ => buffer);
            foreach (var frames in new[] { 64, 256, 1024 }) Measure($"ram.{rate}.{frames}", plan, frames);
        }

        var storage = new AudioStorage(temp.Path, 0);
        using var spool = storage.Create(source.Format);
        spool.Append(new float[96000]);
        using var disk = spool.Complete();
        var second = Guid.NewGuid();
        var mixed = TestProjects.Create(48000);
        var track = mixed.Tracks[0];
        using (var plan = new RenderPlan(mixed, _ => disk)) Measure("disk.offline", plan, 256);
        mixed = mixed with
        {
            Assets = [.. mixed.Assets, new AudioAsset(second, "ram.wav", 48000)],
            Tracks = [track, new AudioTrack { Clips = [new AudioClip { AssetId = second, Length = 48000 }] }]
        };
        using (var plan = new RenderPlan(mixed, id => id == second ? source : disk)) Measure("mixed.offline", plan, 256);

        using var engine = new AudioEngine(backend, new PluginRenderCache(new Gain()));
        engine.Media.Add(TestProjects.AssetId, source);
        var effects = TestProjects.Create(48000) with
        {
            Tracks = [track with { Effects = [new(EffectKind.Gain, 2), new(EffectKind.Normalizer, .75f)] }]
        };
        var began = Stopwatch.GetTimestamp();
        using (var plan = engine.Prepare(effects))
        {
            Record("normalizer.prepare", Stopwatch.GetElapsedTime(began).TotalMilliseconds, "ms");
            Measure("effects", plan, 256);
        }

        var plugin = new EffectSpec(EffectKind.Plugin, 0, Plugin: new(PluginTechnology.Vst3, "gain", "Gain", "Test", ""));
        var bake = effects with { Tracks = [track with { Effects = [plugin] }] };
        foreach (var pass in new[] { "build", "reuse" })
        {
            began = Stopwatch.GetTimestamp();
            engine.Publish(engine.Prepare(bake), false);
            Record($"plugin.{pass}", Stopwatch.GetElapsedTime(began).TotalMilliseconds, "ms");
        }
        Assert.Equal(1, engine.Diagnostics.Snapshot().Reuses);
        if (Report is not null) await MeasureCodecs(temp.Path);
    }

    private sealed class Gain : IPluginAudioRenderer
    {
        public void Process(PluginSpec specification, IPluginAudioStream audio) =>
            audio.Transform(block =>
            {
                foreach (ref var sample in block) sample *= .5f;
            });
    }

    private static void Measure(string name, RenderPlan plan, int frames)
    {
        var block = new float[frames * 2];
        var ticks = new long[501];
        var stride = Math.Max(1, plan.Duration / frames);
        for (var i = 0; i < 100; i++) plan.Render(i % stride * frames, block);

        // No assertions, progress callbacks, formatting or report writes in the timed region.
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < ticks.Length; i++)
        {
            var position = (i * 7919L % stride) * frames;
            var start = Stopwatch.GetTimestamp();
            plan.Render(position, block);
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.True(block.All(float.IsFinite));
        Array.Sort(ticks);
        Record($"{name}.median", ticks[250] * 1e6 / Stopwatch.Frequency, "us");
        Record($"{name}.p95", ticks[475] * 1e6 / Stopwatch.Frequency, "us");
        Record($"{name}.allocated", allocated, "bytes");
    }

    private static async Task MeasureCodecs(string root)
    {
        using var codec = new SoundFlowBackend();
        var path = TestProjects.WriteWave(root, 48000 * 30);
        var cache = new AudioCache(Path.Combine(root, "decoded"), Path.Combine(root, "limit"));
        using var library = new AudioLibrary(codec, new AudioStorage(root, 0, cache: cache));
        foreach (var mode in new[] { "cold", "cached", "resample" })
        {
            var rate = mode == "resample" ? 44100 : 48000;
            var start = Stopwatch.GetTimestamp();
            using var buffer = await library.DecodeAsync(path, ProjectPcm.AtRate(rate));
            Record($"import.{mode}", Stopwatch.GetElapsedTime(start).TotalMilliseconds, "ms");
            if (mode != "cached") continue;
            using var plan = new RenderPlan(TestProjects.Create(buffer.FrameCount), _ => buffer);
            start = Stopwatch.GetTimestamp();
            WaveExporter.Export(plan, Path.Combine(root, "export.wav"));
            Record("export.wav", Stopwatch.GetElapsedTime(start).TotalMilliseconds, "ms");
        }
        Assert.Equal(1, cache.Hits);
        Assert.Equal(2, cache.Misses);
    }
}
