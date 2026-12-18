using System.ComponentModel;
using AudioNest.Application;
using AudioNest.Domain;

namespace AudioNest.Desktop;

// Selection, view geometry and clip gestures use project frames, not screen coordinates.
public sealed partial class MainViewModel
{
    private static readonly PropertyChangedEventArgs HeightChanged = new(nameof(TimelineHeight));
    private static readonly PropertyChangedEventArgs ScaleChanged = new(nameof(PixelsPerSecond));
    private static readonly PropertyChangedEventArgs ContentHeightChanged = new(nameof(TrackContentHeight));

    /// <summary>Return a resized track height or the default timeline height.</summary>
    public double TrackHeight(Guid id) => _trackHeights.GetValueOrDefault(id, TimelineMetrics.TrackHeight);

    /// <summary>Sum the heights of all tracks preceding an index.</summary>
    public double TrackTop(int index) => DisplayProject.Tracks.Take(index).Sum(t => TrackHeight(t.Id));

    /// <summary>Find a track's current index, or -1 if it has been removed.</summary>
    public int TrackIndex(Guid id) => _timeline.Row(id);

    /// <summary>Map a vertical timeline coordinate to its track, accounting for resized rows.</summary>
    public int TrackIndexAt(double y)
    {
        if (y < 0) return -1;
        for (var i = 0; i < DisplayProject.Tracks.Length; i++)
        {
            y -= TrackHeight(DisplayProject.Tracks[i].Id);
            if (y < 0) return i;
        }
        return -1;
    }

    /// <summary>Clamp and store a track's presentation height without editing project metadata.</summary>
    public void SetTrackHeight(Guid id, double height)
    {
        if (!double.IsFinite(height)) return;
        height = Math.Clamp(height, TimelineMetrics.TrackHeight, TimelineMetrics.MaximumTrackHeight);
        if (TrackHeight(id) == height) return;
        _trackHeights[id] = height;
        var index = TrackIndex(id);
        if (index >= 0) TrackHeaders[index].RefreshHeight();
        PropertyChanged?.Invoke(this, ContentHeightChanged);
        PropertyChanged?.Invoke(this, HeightChanged);
        TimelineChanged?.Invoke();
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
        if (clip is { } primary) SelectedTrackId = _timeline.Parent(primary).Id;
        _trackFocused = clip is null && track is not null && focusTrack;

        Notify();
    }

    // Clip storage order determines painting order, not timeline order.
    internal void SelectForward(AudioTrack track, AudioClip anchor)
    {
        if (!CanEdit) return;
        _selected.Clear();
        foreach (var clip in track.Clips)
            if (clip.Start >= anchor.Start) _selected.Add(clip.Id);
        Select(track.Id, anchor.Id, preserveGroup: true);
    }

    /// <summary>Clear clip focus while remembering an import or paste destination.</summary>
    public void ClearSelection(Guid? destination = null) => Select(destination ?? SelectedTrackId, null, focusTrack: false);

    /// <summary>Seek the audio transport to a frame when editing is allowed.</summary>
    public void Seek(long frame)
    {
        if (CanEdit)
        {
            _engine.Transport.Seek(frame);
            RefreshTransport(_engine.Transport.State, resize: true);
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
        PropertyChanged?.Invoke(this, WidthChanged);
    }

    // Keep the large scroll position in double precision. Only viewport-local
    // coordinates reach the renderer, even many hours into a sample-level zoom.
    internal double TimelineOffset { get; private set; }

    internal void SetTimelineOffset(double offset)
    {
        if (TimelineOffset == offset) return;
        TimelineOffset = offset;
        TimelineChanged?.Invoke();
        ClockChanged?.Invoke();
    }

    internal double TimelineX(long frame) => frame * (PixelsPerSecond / DisplayProject.SampleRate) - TimelineOffset;
    internal long TimelineFrame(double x) => Math.Max(0, (long)Math.Round((TimelineOffset + x) * (DisplayProject.SampleRate / PixelsPerSecond)));

    /// <summary>Update vertical viewport geometry for timeline sizing.</summary>
    public void SetTimelineViewportHeight(double height)
    {
        if (!double.IsFinite(height) || height <= 0 || Math.Abs(height - _timelineViewportHeight) < 0.5) return;
        _timelineViewportHeight = height;
        PropertyChanged?.Invoke(this, HeightChanged);
    }

    /// <summary>Fit the project and five seconds of trailing space into the viewport.</summary>
    public void FitProject() => SetScale(Math.Max(1, _timelineViewportWidth - 1) /
        ((double)Math.Max(Project.Duration, Position) / Project.SampleRate + 5));

    /// <summary>Scale the timeline within supported zoom bounds.</summary>
    public void Zoom(double multiplier) => SetScale(PixelsPerSecond * multiplier);

    private void SetScale(double scale)
    {
        scale = Math.Clamp(scale, 0.1, TimelineMetrics.MaximumZoom);
        if (PixelsPerSecond == scale) return;
        PixelsPerSecond = scale;
        PropertyChanged?.Invoke(this, ScaleChanged);
        PropertyChanged?.Invoke(this, WidthChanged);
        TimelineChanged?.Invoke();
        ClockChanged?.Invoke();
    }

    public void AddTrack() => AddTrack(TrackChannelLayout.Stereo);
    public void AddMonoTrack() => AddTrack(TrackChannelLayout.Mono);

    /// <summary>Append a track in one edit, then focus it if the edit succeeded.</summary>
    private void AddTrack(TrackChannelLayout layout, Action? afterSelect = null)
    {
        var count = Project.Tracks.Length;
        Edit(layout == TrackChannelLayout.Mono ? "Add mono track" : "Add stereo track", p => ProjectEdits.AddTrack(p, layout),
            afterCommit: () =>
            {
                if (Project.Tracks.Length <= count) return;
                Select(Project.Tracks[^1].Id, null);
                afterSelect?.Invoke();
            });
    }

    /// <summary>Change the active timeline tool without editing the project.</summary>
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
        var captured = _audioSession.Copy(_selected);
        _clipboard?.Dispose();
        _clipboard = captured;
        _status = $"{_clipboard.Count} clip(s) copied.";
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

        var baseIndex = destination is { } dest ? TrackIndex(dest) : 0;

        if (baseIndex < 0) baseIndex = Project.Tracks.Length;

        _ = RunAsync("Preparing pasted clips", async token =>
        {
            var inserted = await _audioSession.PasteAsync(_clipboard!, baseIndex, frame, token);
            _selected.Clear();
            _selected.UnionWith(inserted);
            SelectedClipId = inserted[0];
            SelectedTrackId = _timeline.Parent(inserted[0]).Id;
            _status = "Paste clips";
            Notify();
        });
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
        // The drag anchor is always a member. Only visit the other selected
        // clips, not every clip in the project on every pointer movement.
        var first = clip.Start;
        var last = clip.End;
        if (_selected.Count > 1 && _selected.Contains(clip.Id))
        {
            foreach (var id in _selected)
            {
                if (_timeline.Clip(id) is not { } member) continue;
                first = Math.Min(first, member.Start);
                last = Math.Max(last, member.End);
            }
        }
        var minimum = clip.Start - first;
        var maximum = long.MaxValue - (last - clip.Start);
        start = Math.Clamp(start, minimum, maximum);

        var snap = SnapClips && !bypassSnapping
            ? ClipSnapping.Resolve(Project, clip, start, Position, SnapTolerance, _selected)
            : new ClipSnap(start, null);
        var bounded = Math.Clamp(snap.Start, minimum, maximum);
        return bounded == snap.Start ? snap : new ClipSnap(bounded, null);
    }
}
