using System.Text.Json.Nodes;
using AudioNest.Domain;
using AudioNest.Persistence;
using Xunit;

namespace AudioNest.Tests;

public sealed class PersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectProjectSaveRejectsSourceBeforeCreatingMediaDirectory(bool unused)
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var original = File.ReadAllBytes(source);
        var project = TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] };
        if (unused) project = project with { Tracks = [] };
        var destination = Path.Combine(directory.Path, ".", Path.GetFileName(source));

        await Assert.ThrowsAsync<IOException>(() => new JsonProjectStore().SaveAsync(project, destination));
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.False(Directory.Exists(source + ".media"));
    }

    [Fact]
    public async Task LegacyUnusedMediaIsSkippedBeforeFileAccessAndRemovedOnNextSave()
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "legacy.audionest");
        await store.SaveAsync(TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] }, path);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        var assets = json["assets"]!.AsArray();
        var stale = assets[0]!.DeepClone();
        stale["id"] = Guid.NewGuid();
        stale["path"] = "missing.wav";
        assets.Add(stale);
        File.WriteAllText(path, json.ToJsonString());

        var loaded = await store.LoadAsync(path);
        Assert.Equal(TestProjects.AssetId, Assert.Single(loaded.Assets).Id);
        Assert.Contains("missing.wav", File.ReadAllText(path));
        await store.SaveAsync(loaded, path);
        Assert.DoesNotContain("missing.wav", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModifiedPortableMediaRequiresAnIntactOriginalForRepair(bool truncate)
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var project = TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] };
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "mix.audionest");
        await store.SaveAsync(project, path);
        var savedJson = File.ReadAllBytes(path);
        var reopened = await store.LoadAsync(path);
        var copy = reopened.Assets[0].Path;
        var original = File.ReadAllBytes(source);
        var changed = truncate ? original[..^4] : original.ToArray();
        changed[^1] ^= 1;
        File.WriteAllBytes(copy, changed);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(path));
        Assert.Contains(Path.GetFileName(copy), error.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(reopened with { Name = "Edited" }, path));
        var other = Path.Combine(directory.Path, "save-as.audionest");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(reopened, other));
        Assert.False(File.Exists(other));
        Assert.Empty(Directory.EnumerateFiles(other + ".media"));
        Assert.Equal(savedJson, File.ReadAllBytes(path));
        Assert.Equal(changed, File.ReadAllBytes(copy));

        // The original session still has the independent source. Saving it can
        // repair the damaged destination, including same-length sample changes.
        await store.SaveAsync(project, path);
        Assert.Equal(original, File.ReadAllBytes(copy));
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(copy, (await store.LoadAsync(path)).Assets[0].Path);
        Assert.Single(Directory.GetFiles(path + ".media"));
    }

    [Fact]
    public async Task LegacyRelativeMediaCanStillBeOpenedAndResaved()
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "legacy.audionest");
        await store.SaveAsync(TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] }, path);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["version"] = 1;
        json["assets"]![0]!["path"] = Path.GetFileName(source);
        File.WriteAllText(path, json.ToJsonString());

        var legacy = await store.LoadAsync(path);
        Assert.Equal(source, legacy.Assets[0].Path);
        await store.SaveAsync(legacy, path);
        var portable = await store.LoadAsync(path);
        Assert.Equal(path + ".media", Path.GetDirectoryName(portable.Assets[0].Path));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(portable.Assets[0].Path));
    }

    [Fact]
    public async Task SaveIsPortableAndRoundTripsEffectsAndOffsets()
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(Path.Combine(directory.Path, "original"));
        var project = TestProjects.Create() with { Assets = [new AudioAsset(TestProjects.AssetId, source, 10)] };
        var store = new JsonProjectStore();
        var oldDir = Path.Combine(directory.Path, "old");
        var path = Path.Combine(oldDir, "session.audionest");
        await store.SaveAsync(project, path);
        var json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(source.Replace("\\", "\\\\"), json);
        File.Delete(source);
        var moved = Path.Combine(directory.Path, "moved");
        Directory.Move(oldDir, moved);
        var loaded = await store.LoadAsync(Path.Combine(moved, "session.audionest"));
        Assert.True(File.Exists(loaded.Assets[0].Path));
        Assert.Equal(project.Tracks[0].Clips[0], loaded.Tracks[0].Clips[0]);
        Assert.Equal(project.SampleRate, loaded.SampleRate);
        await store.SaveAsync(loaded, Path.Combine(moved, "session.audionest"));
        Assert.Single(Directory.GetFiles(Path.Combine(moved, "session.audionest.media")));
    }

    [Fact]
    public async Task FailedSaveLeavesExistingProjectIntact()
    {
        using var directory = new TempDirectory();
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "session.audionest");
        await store.SaveAsync(new AudioProject(), path);
        var before = await File.ReadAllTextAsync(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.SaveAsync(TestProjects.Create(), path));
        Assert.Equal(before, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("../outside.wav")]
    [InlineData("../../outside.wav")]
    public async Task LoadRejectsPathTraversal(string mediaPath)
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "session.audionest");
        await store.SaveAsync(TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] }, path);
        var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        root["assets"]![0]!["path"] = mediaPath;
        await File.WriteAllTextAsync(path, root.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(path));
    }

    [Fact]
    public async Task MissingMediaHasActionableError()
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        var store = new JsonProjectStore();
        var path = Path.Combine(directory.Path, "session.audionest");
        await store.SaveAsync(TestProjects.Create() with { Assets = [new(TestProjects.AssetId, source, 10)] }, path);
        var loaded = await store.LoadAsync(path);
        File.Delete(loaded.Assets[0].Path);
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => store.LoadAsync(path));
        Assert.Contains("Missing project audio", error.Message);
    }
}
