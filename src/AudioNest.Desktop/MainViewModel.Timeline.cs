using System.ComponentModel;
using AudioNest.Application;
using AudioNest.Domain;

namespace AudioNest.Desktop;

// Selection, view geometry and clip gestures use project frames, not screen coordinates.
public sealed partial class MainViewModel
{
    /// <summary>Return a resized track height or the default timeline height.</summary>
    public double TrackHeight(Guid id) => _trackHeights.GetValueOrDefault(id, TimelineMetrics.TrackHeight);
    /// <summary>Sum the heights of all tracks preceding an index.</summary>
    public double TrackTop(int index) => Project.Tracks.Take(index).Sum(t => TrackHeight(t.Id));

    /// <summary>Find a track's current index, or -1 if it has been removed.</summary>
    public int TrackIndex(Guid id)
    {
        for (var i = 0; i < Project.Tracks.Length; i++) if (Project.Tracks[i].Id == id) return i;
        return -1;
    }

    /// <summary>Map a vertical timeline coordinate to its track, accounting for resized rows.</summary>
    public int TrackIndexAt(double y)
    {
        if (y < 0) return -1;
        for (var i = 0; i < Project.Tracks.Length; i++)
        {
            y -= TrackHeight(Project.Tracks[i].Id);
            if (y < 0) return i;
        }
        return -1;
    }

    /// <summary>Clamp and store a track's presentation height without editing project metadata.</summary>
    public void SetTrackHeight(Guid id, double height)
    {
        if (!double.IsFinite(height)) return;
        _trackHeights[id] = Math.Clamp(height, TimelineMetrics.TrackHeight, TimelineMetrics.MaximumTrackHeight);
        Notify();
    }

    /// <summary>Update focused track and clip selection, optionally toggling or preserving a group.</summary>
    public void Select(Guid? track, Guid? clip, bool additive = false, bool preserveGroup = false, bool focusTrack = true)
    {
        if (!CanEdit) return;

        // Shift-click toggles group membership; a drag may instead retain the whole group.
        if (additive && clip is { } toggle)
        {
            if (!_selected.Add(toggle)) _selected.Remove(toggle);
            clip = _selected.Contains(toggle) ? toggle : _selected.Cast<Guid?>().FirstOrDefault();
        }
        else if (!(preserveGroup && clip is { } existing && _selected.Contains(existing)))
        {
            _selected.Clear();
            if (clip is { } id) _selected.Add(id);
        }

        SelectedTrackId = track;
        SelectedClipId = clip;
        if (clip is { } primary) SelectedTrackId = ProjectEdits.FindTrack(Project, primary).Id;
        _trackFocused = clip is null && track is not null && focusTrack;

        Notify();
    }

    /// <summary>Clear clip focus while remembering an import or paste destination.</summary>
    public void ClearSelection(Guid? destination = null) => Select(destination ?? SelectedTrackId, null, focusTrack: false);

    /// <summary>Seek the audio transport to a frame when editing is allowed.</summary>
    public void Seek(long frame)
    {
        if (CanEdit)
        {
            _transport.Seek(frame);
            Notify();
        }
    }

    /// <summary>Seek from the ruler, snapping to clip edges only while left Shift is held.</summary>
    public void SeekFromRuler(long frame) => Seek(IsLeftShiftDown
        ? ClipSnapping.SnapPlayhead(Project, frame, SnapTolerance)
        : frame);

    /// <summary>Update horizontal viewport geometry without redrawing unrelated UI state.</summary>
    public void SetTimelineViewportWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0 || Math.Abs(width - _timelineViewportWidth) < 0.5) return;
        _timelineViewportWidth = width;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimelineWidth)));
    }

    /// <summary>Update vertical viewport geometry for timeline sizing.</summary>
    public void SetTimelineViewportHeight(double height)
    {
        if (!double.IsFinite(height) || height <= 0 || Math.Abs(height - _timelineViewportHeight) < 0.5) return;
        _timelineViewportHeight = height;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimelineHeight)));
    }

    /// <summary>Fit the project and five seconds of trailing space into the viewport.</summary>
    public void FitProject()
    {
        PixelsPerSecond = Math.Clamp(Math.Max(1, _timelineViewportWidth - 1) /
            ((double)Math.Max(Project.Duration, Position) / Project.SampleRate + 5), 0.1, 800);
        Notify();
    }

    /// <summary>Scale the timeline within supported zoom bounds.</summary>
    public void Zoom(double multiplier)
    {
        PixelsPerSecond = Math.Clamp(PixelsPerSecond * multiplier, 0.1, 800);
        Notify();
    }

    public void AddTrack() => AddTrack(TrackChannelLayout.Stereo);
    public void AddMonoTrack() => AddTrack(TrackChannelLayout.Mono);

    /// <summary>Append a track in one edit, then focus it if the edit succeeded.</summary>
    private void AddTrack(TrackChannelLayout layout)
    {
        var count = Project.Tracks.Length;
        Edit(layout == TrackChannelLayout.Mono ? "Add mono track" : "Add stereo track", p => ProjectEdits.AddTrack(p, layout));
        if (Project.Tracks.Length > count) Select(Project.Tracks[^1].Id, null);
    }

    /// <summary>Switch between selection and razor interactions.</summary>
    public void SetTool(TimelineTool tool)
    {
        if (CanEdit)
        {
            _tool = tool;
            Notify();
        }
    }

    public void SplitAt(Guid clip, long frame) => Edit("Split clip", p => ProjectEdits.Split(p, clip, frame));
    public AudioClip PreviewTrim(AudioClip clip, long frame, bool start) => start
        ? ClipTrimming.Start(clip, frame)
        : ClipTrimming.End(clip, Project.Assets.First(a => a.Id == clip.AssetId), frame);

    /// <summary>Resolve a bounded trim preview with optional magnetic snapping.</summary>
    public ClipTrimSnap ResolveClipTrim(AudioClip clip, long frame, bool start, bool bypassSnapping = false)
    {
        if (SnapClips && !bypassSnapping)
            return ClipSnapping.ResolveTrim(Project, clip, frame, start, Position, SnapTolerance);

        var bounded = PreviewTrim(clip, frame, start);
        return new(start ? bounded.Start : bounded.End, null);
    }

    public void Trim(Guid clip, long frame, bool start) => Edit(start ? "Trim clip start" : "Trim clip end",
        p => start ? ProjectEdits.TrimStart(p, clip, frame) : ProjectEdits.TrimEnd(p, clip, frame));

    // Retain shared PCM as well as metadata: clipboard contents survive project replacement.
    public void Copy()
    {
        if (!HasSelectedClip) return;
        _clipboard = ClipClipboardGroup.Capture(Project, _selected);
        _clipboardBuffers.Clear();

        // Preserve decoded audio even if the source project is later replaced.
        foreach (var item in _clipboard.Clips) _clipboardBuffers[item.Item.Asset.Id] = _library[item.Item.Asset.Id, Format];
        _status = $"{_clipboard.Clips.Length} clip(s) copied.";
        Notify();
    }

    public void Cut()
    {
        if (HasSelectedClip)
        {
            Copy();
            Delete();
        }
    }

    public void Paste() => PasteAt(SelectedTrackId, Position);

    /// <summary>Paste a group with its relative track layout, timing, and cached media.</summary>
    public void PasteAt(Guid? destination, long frame)
    {
        if (!CanPaste) return;

        var group = _clipboard!;
        var baseIndex = destination is { } dest ? TrackIndex(dest) : 0;

        if (baseIndex < 0) baseIndex = Project.Tracks.Length;

        var inserted = new List<Guid>();
        var assets = new Dictionary<Guid, AudioAsset>();
        
        // Reuse identical project assets; otherwise assign new IDs to copied media.
        foreach (var item in group.Clips)
        {
            var source = item.Item.Asset;
            if (assets.ContainsKey(source.Id)) continue;
            var asset = Project.Assets.FirstOrDefault(a => a == source) ?? source with { Id = Guid.NewGuid() };
            assets[source.Id] = asset;
            _library.Add(asset.Id, _clipboardBuffers[source.Id]);
        }

        Edit("Paste clips", p =>
        {
            // Create missing destination tracks before placing any clips.
            while (p.Tracks.Length < baseIndex + group.Layouts.Length)
                p = ProjectEdits.AddTrack(p, group.Layouts[Math.Clamp(p.Tracks.Length - baseIndex, 0, group.Layouts.Length - 1)]);
            foreach (var item in group.Clips)
            {
                var asset = assets[item.Item.Asset.Id];
                var clip = item.Item.Clip with { Id = Guid.NewGuid(), AssetId = asset.Id, Start = checked(Math.Max(0, frame) + item.Item.Clip.Start - group.Origin) };
                inserted.Add(clip.Id);
                p = ProjectEdits.InsertClip(p, asset, clip, p.Tracks[baseIndex + item.TrackOffset].Id);
            }
            return p;
        });

        // Select only clips actually published by the edit; failed edits add none.
        _selected.Clear();
        _selected.UnionWith(inserted.Where(id => Project.Tracks.Any(t => t.Clips.Any(c => c.Id == id))));
        SelectedClipId = _selected.Cast<Guid?>().FirstOrDefault();
        if (SelectedClipId is { } first) SelectedTrackId = ProjectEdits.FindTrack(Project, first).Id;
        Notify();
    }

    public void DeleteTrack(Guid id) => Edit("Delete track", p => ProjectEdits.DeleteTrack(p, id), keepPlaying: true);

    public void DeleteSelectedTrack()
    {
        if (SelectedTrackId is { } id) DeleteTrack(id);
    }

    public void Split()
    {
        if (SelectedClipId is { } id) Edit("Split clip", p => ProjectEdits.Split(p, id, Position));
    }

    public void Delete()
    {
        if (_selected.Count > 0)
        {
            var ids = _selected.ToHashSet();
            Edit("Delete clips", p => ProjectEdits.DeleteClips(p, ids));
        }
    }

    // Preview and commit share the same pure transformation to keep snapping/group bounds identical.
    public AudioProject PreviewMove(Guid clip, Guid track, long frame)
    {
        var anchor = ProjectEdits.FindTrack(Project, clip);
        var original = anchor.Clips.First(c => c.Id == clip);
        var ids = _selected.Contains(clip) ? _selected : new HashSet<Guid> { clip };
        return ProjectEdits.MoveClips(Project, ids, frame - original.Start,
            TrackIndex(track) - TrackIndex(anchor.Id));
    }

    public void Move(Guid clip, Guid track, long frame) => Edit("Move clips", _ => PreviewMove(clip, track, frame));

    /// <summary>Snap a group anchor while keeping all selected clips inside timeline bounds.</summary>
    public ClipSnap ResolveClipMove(AudioClip clip, long start, bool bypassSnapping = false)
    {
        var members = Project.Tracks.SelectMany(t => t.Clips).Where(c => _selected.Contains(clip.Id) ? _selected.Contains(c.Id) : c.Id == clip.Id).ToArray();
        var minimum = clip.Start - members.Min(c => c.Start);
        var maximum = long.MaxValue - (members.Max(c => c.End) - clip.Start);
        start = Math.Clamp(start, minimum, maximum);

        var snap = SnapClips && !bypassSnapping
            ? ClipSnapping.Resolve(Project, clip, start, Position, SnapTolerance, _selected)
            : new ClipSnap(start, null);
        var bounded = Math.Clamp(snap.Start, minimum, maximum);
        return bounded == snap.Start ? snap : new ClipSnap(bounded, null);
    }

    /// <summary>Move the selected clip by a time increment on its current track.</summary>
    public void Nudge(double seconds)
    {
        if (SelectedClip is { } c && SelectedTrackId is { } track)
            Move(c.Id, track, Math.Max(0, c.Start + (long)(seconds * Project.SampleRate)));
    }
}
