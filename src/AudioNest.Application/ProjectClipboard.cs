using AudioNest.Audio;
using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>A clipboard owns its source references independently of library replacement.
/// Replacing the clipboard releases the previous references; paste aliases never copy PCM.</summary>
public sealed class ProjectClipboard : IDisposable
{
    private readonly IDisposable _lease;
    private readonly ClipClipboardGroup _group;
    private readonly Dictionary<Guid, AudioBuffer> _sources;
    public int Count => _group.Clips.Length;
    public int SampleRate => _group.SampleRate;
    internal IEnumerable<string> SourcePaths => _group.Clips.Select(clip => clip.Item.Asset.Path);

    internal ProjectClipboard(AudioProject project, IReadOnlySet<Guid> selected, IAudioLibrary media)
    {
        _group = ClipClipboardGroup.Capture(project, selected);
        var format = project.MixFormat();
        _sources = _group.Clips.Select(c => c.Item.Asset.Id).Distinct().ToDictionary(id => id, id => media[id, format]);
        _lease = AudioBuffer.Retain(_sources.Values);
    }

    public void Dispose() => _lease.Dispose();

    internal MetadataEdit Build(AudioProject project, IAudioLibrary media,
        int baseIndex, long frame)
    {
        if (SampleRate != project.SampleRate) throw new InvalidOperationException("Clipboard sample rate differs from the project.");
        var assets = new Dictionary<Guid, AudioAsset>();
        var additions = new Dictionary<Guid, AudioBuffer>();
        var inserted = new List<Guid>();
        foreach (var item in _group.Clips)
        {
            var original = item.Item.Asset;
            if (assets.ContainsKey(original.Id)) continue;
            var buffer = _sources[original.Id];
            // Matching metadata alone cannot establish identity across an Open.
            var reuse = project.Assets.Contains(original) && ReferenceEquals(media[original.Id, buffer.Format], buffer);
            var asset = reuse ? original : original with { Id = Guid.NewGuid() };
            assets.Add(original.Id, asset);
            if (!reuse) additions.Add(asset.Id, buffer);
        }

        var p = project;
        while (p.Tracks.Length < baseIndex + _group.Layouts.Length)
            p = ProjectEdits.AddTrack(p, _group.Layouts[p.Tracks.Length - baseIndex]);
        foreach (var item in _group.Clips)
        {
            var asset = assets[item.Item.Asset.Id];
            var clip = item.Item.Clip with
            {
                Id = Guid.NewGuid(),
                AssetId = asset.Id,
                Start = checked(Math.Max(0, frame) + (item.Item.Clip.Start - _group.Origin))
            };
            inserted.Add(clip.Id);
            p = ProjectEdits.InsertClip(p, asset, clip, p.Tracks[baseIndex + item.TrackOffset].Id);
        }
        return new(p, additions.Count == 0 ? null : additions, inserted);
    }

    internal sealed record MetadataEdit(AudioProject Next, IReadOnlyDictionary<Guid, AudioBuffer>? Added, IReadOnlyList<Guid> Inserted);
}
