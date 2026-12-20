using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using Xunit;

namespace AudioNest.Tests;

public sealed class SessionOwnershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedVariantSurvivesLibraryReplacementAndReleasesWithLastOwner(bool disk)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 1024 * 1024);
        using var library = new AudioLibrary(backend, storage);
        var project = TestProjects.Create();
        var format = project.MixFormat();
        var source = library.Load(TestProjects.AssetId, "original.wav", format);
        var sample = source.Sample(5, 0);

        using (var batch = await library.StageAsync(project, project.SampleRate, reuseVariants: true))
        {
            library.Clear();
            Assert.Same(source, batch.Buffers[TestProjects.AssetId]);
            Assert.Equal(sample, source.Sample(5, 0));
            if (!disk) Assert.True(storage.ResidentBytes > 0);

            using var publication = library.StagePublication(batch.Buffers, replace: true);
            publication.Commit();
            publication.Commit();
        }

        Assert.Equal(sample, library[TestProjects.AssetId, format].Sample(5, 0));
        Assert.Equal(1, backend.DecodeCalls);
        library.Clear();
        Assert.Equal(0, storage.ResidentBytes);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    private sealed class DelayedStore : IProjectStore
    {
        public readonly TaskCompletionSource<AudioProject> Loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Saving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AudioProject> LoadAsync(string path, CancellationToken cancellationToken = default) => Loaded.Task;

        public Task SaveAsync(AudioProject project, string path, CancellationToken cancellationToken = default)
        {
            Saving.SetResult();
            return Saved.Task;
        }
    }

    [Fact]
    public async Task SaveAllowsPauseAndStopWithoutUnlockingEditsOrCancellingSave()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var audio = DesktopAudio.Create(backend, Path.Combine(temp.Path, "Media"));
        var store = new DelayedStore();
        using var editor = new MainViewModel(new ProjectSession(), audio, store);
        await editor.ImportAsync(TestProjects.WriteWave(temp.Path));
        var project = editor.Project;
        editor.StartPlayback();
        backend.Output!.Pull(3);
        var saving = editor.SaveAsync(Path.Combine(temp.Path, "mix.audionest"));
        Assert.True(editor.IsBusy);
        Assert.True(editor.CanPause);
        editor.Pause();
        Assert.Equal(3, editor.Position);
        Assert.False(backend.Output.Started);
        Assert.False(editor.CanPlay);
        Assert.True(editor.CanStop);
        await editor.StopAsync();
        Assert.Equal(0, editor.Position);
        editor.AddTrack();
        Assert.Same(project, editor.Project);
        Assert.False(saving.IsCompleted);
        store.Saved.SetResult();
        await saving;
        Assert.False(editor.IsDirty);
        Assert.True(editor.CanPlay);
    }

    [Fact]
    public async Task LateProjectLoadCannotReplaceNewerHistoryEvenAfterUndo()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        var initial = history.Project;
        var store = new DelayedStore();

        var loading = session.OpenFileAsync(store, "older.audionest");
        session.Edit("Add track", ProjectEdits.AddTrack);
        session.RestoreHistory(false);
        store.Loaded.SetResult(TestProjects.Create());

        await Assert.ThrowsAsync<InvalidOperationException>(() => loading);
        Assert.Same(initial, history.Project);
        Assert.True(history.CanRedo);
        Assert.Equal(0, backend.DecodeCalls);
    }

    [Fact]
    public async Task SaveCompletingAfterEditCannotMarkNewSnapshotClean()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        var store = new DelayedStore();

        var saving = session.SaveAsync(store, "older.audionest");
        await store.Saving.Task.WaitAsync(TimeSpan.FromSeconds(10));
        session.Edit("Add track", ProjectEdits.AddTrack);
        store.Saved.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => saving);
        Assert.True(history.IsDirty);
        Assert.True(history.CanUndo);
    }

    [Fact]
    public async Task CustomWorkspaceFlowsToEditorAndDraftAndFailedCopyIsRolledBack()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend { FailDecode = true };
        var media = Path.Combine(temp.Path, "CustomMedia");
        var source = Path.Combine(temp.Path, "source.wav");
        File.WriteAllBytes(source, [1, 2, 3]);
        var audio = DesktopAudio.Create(backend, media + Path.DirectorySeparatorChar);
        using var editor = new MainViewModel(new ProjectSession(), audio, new JsonProjectStore());

        Assert.Equal(Path.Combine(temp.Path, "Cache", "Decoded"), audio.Engine.Media.Storage.Cache!.DirectoryPath);
        await editor.ImportAsync(source);
        Assert.StartsWith("Error:", editor.Status);
        Assert.Empty(Directory.GetFiles(media));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
        Assert.False(editor.IsDirty);

        backend.FailDecode = false;
        using var draft = editor.CreatePackageDraft([]);
        await draft.ImportAsync(source);
        var asset = Assert.Single(draft.Project.Assets);
        Assert.Equal(media, Path.GetDirectoryName(asset.Path));
        Assert.Empty(editor.Project.Assets);
        Assert.Same(draft.Plugins, editor.Plugins);
    }

    [Fact]
    public void TrackReorderAndUndoKeepHeaderIdentityAndClipFocus()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var audio = DesktopAudio.Create(backend, Path.Combine(temp.Path, "Media"));
        var history = new ProjectSession();
        using var editor = new MainViewModel(history, audio, new JsonProjectStore());
        audio.Engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer());
        history.Open(ProjectEdits.AddTrack(TestProjects.Create()));
        var original = history.Project.Tracks[0];
        var header = editor.TrackHeaders[0];
        editor.Select(original.Id, original.Clips[0].Id);

        editor.Edit("Reorder", p => p with { Tracks = [p.Tracks[1], original with { Name = "Moved" }] });
        Assert.Same(header, editor.TrackHeaders[1]);
        Assert.Equal("Moved", header.Name);
        Assert.Same(original.Clips[0], editor.SelectedClip);
        Assert.Equal(1, editor.TrackIndex(original.Id));

        editor.Undo();
        Assert.Same(header, editor.TrackHeaders[0]);
        Assert.Equal(original.Name, header.Name);
        Assert.Same(original, editor.SelectedTrack);
    }
}
