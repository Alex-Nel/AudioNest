using System.Runtime.InteropServices;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;
using Xunit;

namespace AudioNest.Tests;

public sealed class IncrementalGraphTests
{
    private static AudioProject Timeline(long start = 0)
    {
        var project = TestProjects.Create(512);
        var track = project.Tracks[0];
        var clip = track.Clips[0];
        return project with
        {
            Tracks = [track with
            {
                Effects = [new(EffectKind.Gain, .5f)],
                Clips = [.. Enumerable.Range(0, 16).Select(i => clip with
                {
                    Id = Guid.NewGuid(), Start = start + i * 512, Volume = .5f,
                    Effects = [new(EffectKind.Gain, .5f)]
                })]
            }]
        };
    }

    [Fact]
    public void MovingAndTrimmingShuffledClipsMatchesProjectOrderWithoutChangingOlderQueries()
    {
        using var buffer = TestProjects.Buffer(512);
        var random = new Random(926);
        const long origin = (long)int.MaxValue + 1;
        var clips = Enumerable.Range(0, 103).Select(_ => new PreparedClip(
            new AudioClip { AssetId = TestProjects.AssetId, Start = origin + random.Next(32) * 100, Length = 512 },
            buffer.Source, [], [], 1, 1, false)).ToArray();
        var schedule = new ClipSchedule(clips);

        // Compare with a linear scan in summation order, including equal
        // starts, empty intervals between clips and dense overlaps.
        void Check(ClipSchedule current, PreparedClip[] inputs)
        {
            for (var i = 0; i < 12; i++)
            {
                var from = origin + random.Next(4000);
                var to = from + random.Next(1, 701);
                var expected = Enumerable.Range(0, inputs.Length)
                    .Where(j => inputs[j].Clip.Start < to && inputs[j].Clip.End > from);
                Assert.Equal(expected, current.Overlapping(from, to).ToArray());
            }
        }

        for (var i = 0; i < 80; i++)
        {
            var next = clips.ToArray();
            for (var j = 0; j < (i % 5 == 0 ? 2 : 1); j++)
            {
                var index = random.Next(next.Length);
                var old = next[index].Clip;
                next[index] = next[index] with { Clip = old with
                {
                    Start = i % 3 == 0 ? old.Start : origin + random.Next(32) * 100,
                    Length = random.Next(1, 513)
                } };
            }
            var updated = new ClipSchedule(next, schedule);
            Check(updated, next);
            Check(schedule, clips);
            schedule = updated;
            clips = next;
        }
    }

    [Fact]
    public void ReusedDiskVoicesKeepIndependentWindowsQueriesAndLeases()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        using var spool = storage.Create(new(48000, 2), 512);
        var page = Enumerable.Repeat(.5f, 1024).ToArray();
        spool.Append(page);
        using var buffer = spool.Complete();
        const long start = (long)int.MaxValue + 97;
        var project = Timeline(start);
        var track = project.Tracks[0];
        var resolutions = 0;
        AudioBuffer Resolve(Guid id)
        {
            Assert.Equal(TestProjects.AssetId, id);
            resolutions++;
            return buffer;
        }

        using var first = new RenderPlan(project, Resolve);
        first.Binding.Pages = new() { [new(buffer.Source, 0)] = page };
        var originalMatches = first.DiskVoices.Overlapping(start, start + 512);
        var edited = ProjectEdits.UpdateTrack(project, track.Id, t => t with { Volume = .5f });
        using var second = new RenderPlan(edited, Resolve, previous: first);
        Assert.Equal(2, resolutions);
        Assert.NotSame(first.DiskVoices, second.DiskVoices);
        for (var i = 0; i < 16; i++) Assert.Same(first.DiskVoices[i], second.DiskVoices[i]);
        Assert.Equal(12, second.DiskVoices.Overlapping(start + 12 * 512, start + 13 * 512)[0]);
        Assert.Equal(0, originalMatches[0]);

        var block = new float[256];
        Assert.False(second.TryReserve(start, 128));
        Assert.False(second.TryRender(start, block));
        Assert.True(first.TryReserve(start, 128));
        Assert.True(first.TryRender(start, block));
        first.Release(start, 128);
        Assert.All(block, sample => Assert.Equal(.0625f, sample));

        second.Binding.Pages = new() { [new(buffer.Source, 0)] = page };
        first.Binding.Pages = null;
        buffer.Dispose();
        first.Dispose();
        Assert.Equal(1, storage.Leases);
        Assert.True(second.TryReserve(start, 128));
        Assert.True(second.TryRender(start, block));
        second.Release(start, 128);
        Assert.All(block, sample => Assert.Equal(.03125f, sample));
        second.Render(start, block);
        Assert.All(block, sample => Assert.Equal(.03125f, sample));
        second.Dispose();
        Assert.Equal(0, storage.LiveBuffers);
    }

    [Fact]
    public void ReservationsFollowEffectChangesAndCancelledEditsLeaveThePriorGraphUsable()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        using var spool = storage.Create(new(48000, 2), 32);
        var page = Enumerable.Repeat(.5f, 64).ToArray();
        spool.Append(page);
        using var buffer = spool.Complete();
        var project = TestProjects.Create(32);
        var row = project.Tracks[0];
        var wet = ProjectEdits.UpdateTrack(project, row.Id, t => t with { Effects = [new(EffectKind.Gain, .25f)] });
        using var dry = new RenderPlan(project, _ => buffer);
        using var added = new RenderPlan(wet, _ => buffer, previous: dry);
        using var removed = new RenderPlan(project, _ => buffer, previous: added);
        Assert.Same(dry.DiskVoices[0], added.DiskVoices[0]);
        Assert.Same(added.DiskVoices[0], removed.DiskVoices[0]);
        Assert.True(dry.TryReserve(0, 32));
        dry.Release(0, 32);
        Assert.False(added.TryReserve(0, 32));
        Assert.True(removed.TryReserve(0, 32));
        removed.Release(0, 32);

        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => new RenderPlan(wet, _ =>
        {
            stop.Cancel();
            return buffer;
        }, previous: added, cancellationToken: stop.Token));
        Assert.Equal(3, storage.Leases);
        added.Binding.Pages = new() { [new(buffer.Source, 0)] = page };
        var block = new float[64];
        Assert.True(added.TryReserve(0, 32));
        Assert.True(added.TryRender(0, block));
        added.Release(0, 32);
        Assert.All(block, sample => Assert.Equal(.125f, sample));
    }

    [Fact]
    public void AClipEditRetainsOnlyUnchangedInputsAndRechecksReplacementMedia()
    {
        using var original = TestProjects.Buffer(512);
        using var replacement = TestProjects.Buffer(512, .75f);
        using var shortSource = TestProjects.Buffer(511);
        var project = Timeline();
        var track = project.Tracks[0];
        var key = (track.Id, true, 0);
        project = ProjectEdits.UpdateTrack(project, track.Id, t => t with { Effects = [new(EffectKind.Normalizer, .7f)] });
        using var first = new RenderPlan(project, _ => original);
        var panned = ProjectEdits.UpdateTrack(project, track.Id, t => t with { Pan = .3f });
        using var second = new RenderPlan(panned, _ => original, previous: first);
        Assert.Same(first.Analyses[key].Clips, second.Analyses[key].Clips);
        Assert.Equal(0, second.NormalizationAnalysisCount);

        var edit = ProjectEdits.UpdateClip(panned, track.Clips[3].Id, c => c with { Volume = .73f });
        using var third = new RenderPlan(edit, _ => original, previous: second);
        Assert.Equal(1, third.NormalizationAnalysisCount);
        for (var i = 0; i < 16; i++)
        {
            var before = second.Analyses[key].Clips[i];
            var after = third.Analyses[key].Clips[i];
            Assert.Equal(i != 3, ReferenceEquals(before, after));
            Assert.Same(before.Effects, after.Effects);
        }

        using var replaced = new RenderPlan(edit, _ => replacement, previous: third);
        Assert.Equal(1, replaced.NormalizationAnalysisCount);
        Assert.All(replaced.Analyses[key].Clips, c => Assert.Same(replacement.Source, c.Source));
        Assert.Throws<InvalidDataException>(() => new RenderPlan(edit, _ => shortSource, previous: replaced));
        Assert.Throws<IOException>(() => new RenderPlan(edit, _ => throw new IOException(), previous: replaced));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncrementalEditsAndUndoMatchFreshPlans(bool disk)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 16 << 20);
        using var spool = storage.Create(new(48000, 2), 512);
        spool.Append(Enumerable.Range(0, 1024).Select(i => .27f * MathF.Cos(i * .373f)).ToArray());
        using var buffer = spool.Complete();
        var project = Timeline();
        var row = project.Tracks[0];
        var id = row.Clips[5].Id;
        var other = new AudioTrack
        {
            Effects = [BuiltInEffects.Create(EffectKind.Compressor)],
            Clips = [row.Clips[2] with { Id = Guid.NewGuid(), Effects = [BuiltInEffects.Create(EffectKind.Limiter)] }]
        };
        project = project with { Tracks = [row, other] };
        var overlap = ProjectEdits.UpdateClip(project, id, c => c with { Start = 21, Length = 421, SourceOffset = 15 });
        var fx = ProjectEdits.UpdateClip(overlap, id, c => c with
        {
            Effects = [EffectPackages.Apply(new(Guid.NewGuid(), "Chain", "",
                [new(EffectKind.Distortion, 5), new(EffectKind.Normalizer, .21f)]))]
        });
        var mono = ProjectEdits.UpdateTrack(fx, row.Id, t => t with { Layout = TrackChannelLayout.Mono });
        var muted = ProjectEdits.UpdateClip(mono, id, c => c with { Muted = true });
        var solo = ProjectEdits.UpdateTrack(muted, other.Id, t => t with { Solo = true });
        var split = ProjectEdits.Split(mono, id, 125);
        var move = ProjectEdits.Move(split, id, other.Id, 7);
        var reordered = move with { Tracks = [move.Tracks[1], move.Tracks[0]] };
        var shorten = ProjectEdits.Delete(reordered, row.Clips[^1].Id);
        AudioProject[] edits = [project, overlap, fx, mono, muted, solo, split, move, reordered, shorten];

        RenderPlan? previous = null;
        try
        {
            foreach (var next in edits.Concat(edits.Reverse()))
            {
                var candidate = new RenderPlan(next, _ => buffer, previous: previous);
                previous?.Dispose();
                previous = candidate;
                using var fresh = new RenderPlan(next, _ => buffer);
                var actual = new float[next.Duration * 2];
                var expected = new float[actual.Length];
                candidate.Render(0, actual);
                fresh.Render(0, expected);
                Assert.True(MemoryMarshal.AsBytes(actual.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(expected.AsSpan())));
            }
        }
        finally { previous?.Dispose(); }
    }

    [Fact]
    public void MonoPreparationMembershipIsCheckedEvenWithIdenticalProjectAndSource()
    {
        var project = TestProjects.Create(1);
        var row = project.Tracks[0];
        project = project with { Tracks = [row with { Layout = TrackChannelLayout.Mono }] };
        using var buffer = new AudioBuffer(new DecodedAudio(new(48000, 2), [.25f, -.75f]));
        using var dry = new RenderPlan(project, _ => buffer, centerMonoOutput: false);
        using var baked = new RenderPlan(project, _ => buffer, previous: dry, centerMonoOutput: false,
            preparedClips: new HashSet<Guid> { row.Clips[0].Id });
        using var again = new RenderPlan(project, _ => buffer, previous: baked, centerMonoOutput: false);
        var block = new float[2];
        baked.Render(0, block);
        Assert.Equal([.25f, -.75f], block);
        again.Render(0, block);
        Assert.Equal([-.25f, -.25f], block);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetachedAnalysisCannotResetLiveDelayAndOnlyHandoffTransfersState(bool onTrack)
    {
        var project = TestProjects.Create(2048);
        var row = project.Tracks[0];
        var echo = new EffectSpec(EffectKind.Echo, 10, Mix: 1, Feedback: 0);
        project = project with { Tracks = [onTrack ? row with { Effects = [echo] } :
            row with { Clips = [row.Clips[0] with { Effects = [echo] }] }] };
        var data = new float[4096];
        data[0] = .75f;
        using var source = new AudioBuffer(new DecodedAudio(new(48000, 2), data));
        using var live = new RenderPlan(project, _ => source);
        live.Render(0, new float[480]);
        var edited = ProjectEdits.UpdateTrack(project, row.Id, t => t with
        {
            Effects = t.Effects.Add(new(EffectKind.Normalizer, .5f))
        });
        using var next = new RenderPlan(edited, _ => source, previous: live);
        var output = new float[960];
        next.Render(240, output);
        Assert.True(AudioBlock.IsSilent(output));
        next.Reset();
        next.AdoptStateFrom(live);
        next.Render(240, output);
        Assert.Equal(.5f, output[480]);
        live.Render(240, output);
        Assert.Equal(.75f, output[480]);
    }

    private sealed class Factory : IAudioEffectFactory
    {
        public int Created;
        public IAudioProcessor Create(EffectSpec description, PcmFormat format)
        {
            Created++;
            return BuiltInEffectFactory.Shared.Create(new(EffectKind.Gain, .75f), format);
        }
    }

    [Fact]
    public void CustomFactoriesAlwaysOwnTheirProcessors()
    {
        var project = Timeline();
        using var buffer = TestProjects.Buffer(512, 1);
        var factory = new Factory();
        using var first = new RenderPlan(project, _ => buffer);
        using var custom = new RenderPlan(project, _ => buffer, factory, first);
        using var again = new RenderPlan(project, _ => buffer, factory, custom);
        Assert.Equal(34, factory.Created);
        using var last = new RenderPlan(project, _ => buffer, previous: again);
        var output = new float[2];
        again.Render(0, output);
        Assert.Equal(.28125f, output[0]);
        last.Render(0, output);
        Assert.Equal(.125f, output[0]);
    }

    [Fact]
    public void IncrementalValidationRejectsInvalidEditsBeforeHistoryOrPlaybackChanges()
    {
        var project = Timeline();
        var track = project.Tracks[0];
        var id = track.Clips[1].Id;
        using var source = TestProjects.Buffer(512);
        using var first = new RenderPlan(project, _ => source);
        var session = new ProjectSession();
        session.Open(project);
        AudioProject[] invalid =
        [
            project with { Name = "" },
            project with { Assets = [project.Assets[0] with { FrameCount = 1 }] },
            ProjectEdits.UpdateTrack(project, track.Id, t => t with { Volume = float.NaN }),
            ProjectEdits.UpdateTrack(project, track.Id, t => t with { Id = id }),
            ProjectEdits.UpdateTrack(project, track.Id, t => t with { Clips = default }),
            ProjectEdits.UpdateTrack(project, track.Id, t => t with { Muted = true, Effects = [new(EffectKind.Gain, -1)] }),
            ProjectEdits.UpdateClip(project, id, c => c with { Id = track.Clips[0].Id }),
            ProjectEdits.UpdateClip(project, id, c => c with { AssetId = Guid.NewGuid() }),
            ProjectEdits.UpdateClip(project, id, c => c with { Start = long.MaxValue }),
            ProjectEdits.UpdateClip(project, id, c => c with { SourceOffset = 1 }),
            ProjectEdits.UpdateClip(project, id, c => c with { Muted = true, Effects = default })
        ];
        foreach (var edit in invalid)
        {
            Assert.Throws<InvalidDataException>(() => edit.Validate());
            Assert.Throws<InvalidDataException>(() => session.Apply("Invalid", _ => edit));
            Assert.Throws<InvalidDataException>(() => new RenderPlan(edit, _ => source, previous: first));
        }
        Assert.Same(project, session.Project);
        Assert.False(session.CanUndo);
    }
}
