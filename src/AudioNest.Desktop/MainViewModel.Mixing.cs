using AudioNest.Application;
using AudioNest.Domain;

namespace AudioNest.Desktop;

// Mix previews replace only the playing graph. Release commits metadata through Edit.
public sealed partial class MainViewModel
{
    private AudioProject? _previewBase;
    private Task _previewWork = Task.CompletedTask;

    internal Task CancelPreviewsAsync()
    {
        _preview?.Cancel();
        return _previewWork;
    }

    private void Preview(AudioProject project)
    {
        _preview?.Cancel();
        if (!_audioSession.NeedsWorker(project))
        {
            _engine.Preview(project);
            _previewBase = ReferenceEquals(project, Project) ? null : Project;
            return;
        }
        var work = PreviewAsync();
        _previewWork = _previewWork.IsCompleted ? work : Task.WhenAll(_previewWork, work);

        async Task PreviewAsync()
        {
            using var job = new CancellationTokenSource();
            _preview = job;
            var original = Project;
            try
            {
                await Task.Delay(75, job.Token);
                var plan = await _engine.PrepareAsync(project, cancellationToken: job.Token);
                if (job.IsCancellationRequested || !CanEdit || !ReferenceEquals(original, Project))
                {
                    plan.Dispose();
                    return;
                }
                try { _engine.Publish(plan, true); }
                catch { plan.Dispose(); throw; }
                _previewBase = ReferenceEquals(original, project) ? null : original;
            }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { }
            catch (Exception error) { if (!job.IsCancellationRequested) ReportError(error); }
            finally { if (ReferenceEquals(_preview, job)) _preview = null; }
        }
    }

    /// <summary>Validate and commit a trimmed track display name.</summary>
    public void RenameTrack(Guid id, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 120)
        {
            ReportError(new ArgumentException("Track name must contain 1–120 characters."));
            return;
        }
        Edit("Rename track", p => ProjectEdits.UpdateTrack(p, id, t => t with { Name = name }), keepPlaying: true);
    }

    public void ChangeTrackGain(Guid id, float decibels) => Edit("Track gain",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Volume = Math.Clamp(t.Volume * MathF.Pow(10, decibels / 20), 0, 2) }), keepPlaying: true);
    public void SetTrackVolume(Guid id, float volume) => Edit("Track volume",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Volume = float.IsFinite(volume) ? Math.Clamp(volume, 0, 2) : 1 }), keepPlaying: true);

    /// <summary>Publish a temporary mix graph while the track controls are dragged.</summary>
    public void PreviewTrackMix(Guid id, double? volume, double? pan)
    {
        if (!CanEdit) return;
        var preview = ProjectEdits.UpdateTrack(Project, id, t => t with
        {
            Volume = (float)(volume ?? t.Volume),
            Pan = t.Layout == TrackChannelLayout.Mono ? 0 : (float)(pan ?? t.Pan)
        });
        Preview(preview);
    }

    public void SetClipName(Guid clip, string name) => Edit("Clip name",
        p => ProjectEdits.UpdateClip(p, clip, c => c with { Name = name }), keepPlaying: true);
    public void SetClipStart(Guid clip, long start) => Edit("Clip start", p => ProjectEdits.SetClipStart(p, clip, start));
    public void SetClipMuted(Guid clip, bool muted) => Edit("Clip mute",
        p => ProjectEdits.UpdateClip(p, clip, c => c with { Muted = muted }), keepPlaying: true);
    public void SetClipLocked(Guid clip, bool locked) => Edit("Clip lock",
        p => ProjectEdits.UpdateClip(p, clip, c => c with { Locked = locked }), keepPlaying: true);

    /// <summary>Replace only supplied clip mix fields, leaving all other metadata intact.</summary>
    private static AudioClip ClipMix(AudioClip clip, double? volume, double? pan) => clip with
    {
        Volume = (float)(volume ?? clip.Volume),
        Pan = (float)(pan ?? clip.Pan)
    };

    public void SetClipMix(Guid clip, double? volume, double? pan) => Edit("Clip mix",
        p => ProjectEdits.UpdateClip(p, clip, c => ClipMix(c, volume, pan)), keepPlaying: true);

    /// <summary>Preview clip volume or balance without committing an undo step.</summary>
    public void PreviewClipMix(Guid clip, double? volume, double? pan)
    {
        if (!CanEdit) return;
        var preview = ProjectEdits.UpdateClip(Project, clip, c => ClipMix(c, volume, pan));
        Preview(preview);
    }

    public void SetTrackName(Guid id, string name) => Edit("Track name",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Name = name }), keepPlaying: true);
    public void SetTrackMuted(Guid id, bool muted) => Edit("Track mute",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Muted = muted }), keepPlaying: true);
    public void SetTrackSolo(Guid id, bool solo) => Edit("Track solo",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Solo = solo }), keepPlaying: true);

    /// <summary>Switch mono/stereo rendering after cancelling outstanding mix adjustments.</summary>
    public void SetTrackLayout(Guid id, TrackChannelLayout layout)
    {
        if (!CanEdit || !Enum.IsDefined(layout) || Project.Tracks.FirstOrDefault(t => t.Id == id) is not { } track || track.Layout == layout) return;
        // Layout is a rendering choice: preserve source media, effects and saved
        // pan values so returning to Stereo restores the original channel mix.
        Edit("Track channel layout", p =>
        {
            Inspector.Properties.CancelAdjustment();
            foreach (var header in TrackHeaders) header.CancelAdjustment();
            foreach (var editor in Inspector.AllEditors.ToArray()) editor.CancelAdjustment();
            return ProjectEdits.UpdateTrack(p, id, t => t with { Layout = layout });
        }, keepPlaying: true);
    }

    public void SetTrackMix(Guid id, double? volume, double? pan) => Edit("Track mix",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Volume = (float)(volume ?? t.Volume), Pan = (float)(pan ?? t.Pan) }), keepPlaying: true);

    /// <summary>Rebuild playback from committed metadata after a preview is cancelled.</summary>
    public void RestoreMixPreview()
    {
        if (CanEdit) Preview(Project);
    }

    public void SetTrackPan(Guid id, float pan) => Edit("Track stereo balance",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Pan = t.Layout == TrackChannelLayout.Mono ? 0 : Math.Clamp(pan, -1, 1) }), keepPlaying: true);
    public void ToggleTrackMute(Guid id) => Edit("Toggle track mute",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Muted = !t.Muted }), keepPlaying: true);
    public void ToggleTrackSolo(Guid id) => Edit("Toggle track solo",
        p => ProjectEdits.UpdateTrack(p, id, t => t with { Solo = !t.Solo }), keepPlaying: true);
}
