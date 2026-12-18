using System.Diagnostics;
using AudioNest.Audio;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AudioNest.Desktop;

public partial class AudioDiagnosticsWindow : Window
{
    private readonly AudioDiagnostics _diagnostics;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private AudioMetrics _baseline;
    private AudioMetrics? _lastMetrics;
    private string? _lastUsage;
    private long _start;
    private long _scan;
    private bool _scanning;
    private IDisposable? _timing;
    private string _usage = "Checking…";

    public AudioDiagnosticsWindow(AudioDiagnostics diagnostics)
    {
        InitializeComponent();
        _diagnostics = diagnostics;
        _timer.Tick += (_, _) => Refresh();
        Opened += (_, _) =>
        {
            _timing = diagnostics.ObserveTiming();
            Reset();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _timing?.Dispose();
            _timing = null;
        };
    }

    private void Reset()
    {
        _baseline = _diagnostics.Snapshot();
        _lastMetrics = null;
        _start = Stopwatch.GetTimestamp();
        Refresh();
    }

    private void ResetClick(object? sender, RoutedEventArgs args)
    {
        Reset();
        Feedback.Text = "Counters reset. Current levels and last take retained.";
    }

    private async void CopyClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            if (Clipboard is null) throw new InvalidOperationException();
            Refresh();
            await Clipboard.SetTextAsync(ReportText);
            Feedback.Text = "Report copied.";
        }
        catch (Exception) { Feedback.Text = "Clipboard unavailable."; }
    }

    private static double MiB(long bytes) => bytes / 1048576d;

    // Assemble plain text only when requested. Keep this allowlist independent
    // of project names, paths, device identifiers and raw error messages.
    public string ReportText => $"""
        PLAYBACK   ·   {Elapsed.Text}
        {Playback.Text}
        {LoadValue.Text} render load   ·   {LateValue.Text} over budget   ·   {MissValue.Text} buffer misses
        {Callbacks.Text}

        STREAMING
        {Streaming.Text}

        MEMORY
        {Memory.Text}

        DECODE CACHE
        {CacheUsage.Text}

        RECORDING
        {Capture.Text}

        PREPARATION AND EXPORT
        {Preparation.Text}
        """;

    // Cache enumeration can be slow or unavailable. Never queue overlapping scans.
    private async Task InspectAsync()
    {
        _scanning = true;
        try
        {
            _usage = await _diagnostics.InspectCacheAsync() is { } usage
                ? $"{usage.Entries:N0} entries   ·   {MiB(usage.Bytes):N1} / {MiB(usage.LimitBytes):N0} MiB"
                : "Disabled";
        }
        catch (Exception) { _usage = "Unavailable"; }
        finally { _scanning = false; }
    }

    private void Refresh()
    {
        if (!_scanning && (_scan == 0 || Stopwatch.GetElapsedTime(_scan).TotalSeconds >= 15))
        {
            _scan = Stopwatch.GetTimestamp();
            _ = InspectAsync();
        }

        var m = _diagnostics.Snapshot();
        var b = _baseline;
        var elapsed = Stopwatch.GetElapsedTime(_start);
        Elapsed.Text = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00} observed";
        Memory.Text = $"{m.LiveBuffers:N0} stored buffers   ·   {m.Leases:N0} active leases\n" +
            $"PCM {MiB(m.ResidentBytes):N1} / {MiB(m.BudgetBytes):N0} MiB   ·   Page pool {MiB(m.PoolBytes):N1} MiB\n" +
            $"Managed heap {MiB(GC.GetTotalMemory(false)):N1} MiB   ·   Working set {MiB(Environment.WorkingSet):N1} MiB";

        // Wall time and process memory can change even when the engine is idle.
        if (_lastMetrics == m && _lastUsage == _usage) return;
        _lastMetrics = m;
        _lastUsage = _usage;

        var device = m.DeviceSeconds - b.DeviceSeconds;
        var work = m.CallbackSeconds - b.CallbackSeconds;
        var export = m.ExportSeconds - b.ExportSeconds;
        var callbacks = m.Callbacks - b.Callbacks;
        var render = m.ExportRenderSeconds - b.ExportRenderSeconds;
        var read = m.ReadSeconds - b.ReadSeconds;
        var state = m.ReadFailed ? "Playback error" : m.WaitingForAudio ? "Buffering" : m.Playing ? "Playing" : "Idle";
        Playback.Text = $"{state}   ·   {m.Rate:N0} Hz   ·   {(m.Channels == 1 ? "Mono" : "Stereo")} output";
        LoadValue.Text = device > 0 ? $"{work / device:P1}" : "—";
        LateValue.Text = $"{m.LateCallbacks - b.LateCallbacks:N0}";
        MissValue.Text = $"{m.Underruns - b.Underruns:N0}";
        Callbacks.Text = callbacks > 0
            ? $"{callbacks:N0} callbacks   ·   {work * 1000 / callbacks:N3} ms average / {device * 1000 / callbacks:N3} ms budget"
            : "No playback callbacks measured.";

        var throughput = read > 0 ? $"{MiB(m.ReadBytes - b.ReadBytes) / read:N2} MiB/s during reads" : "No page reads";
        Streaming.Text = $"{m.DiskVoices:N0} disk voices   ·   {m.BufferedFrames / (double)Math.Max(1, m.Rate):N2} s ready\n" +
            $"{m.Pages - b.Pages:N0} pages   ·   {MiB(m.ReadBytes - b.ReadBytes):N2} MiB   ·   {throughput}";
        CacheUsage.Text = $"{_usage}\n{m.Hits - b.Hits:N0} hits   ·   {m.Misses - b.Misses:N0} misses   ·   {m.Evictions - b.Evictions:N0} evictions";

        var take = m.Capture switch
        {
            RecordingStatus.Recording => "Recording",
            RecordingStatus.Finalizing => "Finalizing",
            _ => "Last take"
        };
        Capture.Text = m.Capture == RecordingStatus.Idle && !m.HasLastTake ? "No recording this session." :
            $"{take}   ·   {m.Writer.PendingFrames:N0} frames queued   ·   {m.Writer.DroppedFrames:N0} dropped   ·   Writer {(m.Writer.Failed ? "failed" : "OK")}";

        var exports = export > 0
            ? $"{m.Exports - b.Exports:N0} exports in {export:N3} s   ·   {(m.ExportAudioSeconds - b.ExportAudioSeconds) / export:N2}× real time\n" +
              $"{export - render:N3} s preparation and scheduling   ·   {render:N3} s rendering and encoding"
            : "No completed exports.";
        var points = m.Checkpoints;
        var baseline = b.Checkpoints;
        Preparation.Text = $"{m.Plans - b.Plans:N0} graphs prepared in {m.PlanSeconds - b.PlanSeconds:N3} s\n" +
            $"{points.Count:N0} effect checkpoints   ·   {MiB(points.RamBytes):N1} MiB RAM   ·   {MiB(points.DiskBytes):N1} MiB disk\n" +
            $"{points.Hits - baseline.Hits:N0} prefix hits   ·   {points.Misses - baseline.Misses:N0} misses   ·   " +
            $"{points.Evictions - baseline.Evictions:N0} evictions   ·   ~{points.SkippedSeconds - baseline.SkippedSeconds:N2} s DSP skipped\n" +
            $"{m.Bakes - b.Bakes:N0} plugin bakes in {m.BakeSeconds - b.BakeSeconds:N3} s   ·   {m.Reuses - b.Reuses:N0} reused   ·   {m.BakeFailures - b.BakeFailures:N0} failed\n{exports}";
    }
}
