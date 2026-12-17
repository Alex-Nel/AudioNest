using System.Diagnostics;
using AudioNest.Audio;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AudioNest.Desktop;

public partial class AudioDiagnosticsWindow : Window
{
    private readonly AudioDiagnostics _diagnostics;
    private readonly AudioCache? _cache;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private AudioMetrics _baseline;
    private long _start;
    private long _scan;
    private bool _scanning;
    private bool _previousTiming;
    private string _usage = "Checking…";

    public AudioDiagnosticsWindow(AudioDiagnostics diagnostics, AudioCache? cache)
    {
        InitializeComponent();
        _diagnostics = diagnostics;
        _cache = cache;
        _timer.Tick += (_, _) => Refresh();
        Opened += (_, _) =>
        {
            _previousTiming = diagnostics.TimingEnabled;
            diagnostics.TimingEnabled = true;
            Reset();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            diagnostics.TimingEnabled = _previousTiming;
        };
    }

    private void Reset()
    {
        _baseline = _diagnostics.Snapshot();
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
            await Clipboard.SetTextAsync(Report.Text);
            Feedback.Text = "Report copied.";
        }
        catch (Exception) { Feedback.Text = "Clipboard unavailable."; }
    }

    private static double MiB(long bytes) => bytes / 1048576d;

    // Cache enumeration can be slow or unavailable. Never queue overlapping scans.
    private async Task InspectAsync()
    {
        if (_cache is null) { _usage = "Disabled"; return; }
        _scanning = true;
        try
        {
            var usage = await Task.Run(_cache.Inspect);
            _usage = $"{MiB(usage.Bytes):N1} / {MiB(usage.LimitBytes):N0} MiB";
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
        var seconds = Math.Max(.001, Stopwatch.GetElapsedTime(_start).TotalSeconds);
        var device = m.DeviceSeconds - b.DeviceSeconds;
        var work = m.CallbackSeconds - b.CallbackSeconds;
        var export = m.ExportSeconds - b.ExportSeconds;
        var callbacks = m.Callbacks - b.Callbacks;
        var speed = export > 0 ? $"{(m.ExportAudioSeconds - b.ExportAudioSeconds) / export:N2}×" : "—";
        var load = device > 0 ? $"{work / device:P1}" : "—";
        using var process = Process.GetCurrentProcess();

        // Explicit allowlist: never serialize the project, transport errors or take.
        Report.Text = $"""
            PLAYBACK   ·   {seconds:N0} s observed
            {m.Rate:N0} Hz   ·   {(m.Channels == 1 ? "Mono" : "Stereo")} output   ·   {load} render load
            {callbacks:N0} callbacks   ·   {(callbacks > 0 ? work * 1000 / callbacks : 0):N3} ms average
            {m.LateCallbacks - b.LateCallbacks} over budget   ·   {m.Underruns - b.Underruns} buffer misses

            STREAMING   ·   {(m.ReadFailed ? "Read or startup error" : "No read error")}
            {m.DiskVoices} disk voices   ·   {m.BufferedFrames / (double)Math.Max(1, m.Rate):N2} s ready
            {m.Pages - b.Pages:N0} pages read   ·   {MiB(m.ReadBytes - b.ReadBytes) / seconds:N2} MiB/s

            MEMORY
            {m.LiveBuffers} stored buffers   ·   {m.Leases} active leases
            PCM {MiB(m.ResidentBytes):N1} / {MiB(m.BudgetBytes):N0} MiB   ·   Pages {MiB(m.PoolBytes):N1} MiB
            Managed {MiB(GC.GetTotalMemory(false)):N1} MiB   ·   Process {MiB(process.WorkingSet64):N1} MiB

            DECODE CACHE   ·   {_usage}
            {m.Hits - b.Hits} hits   ·   {m.Misses - b.Misses} misses   ·   {m.Evictions - b.Evictions} evictions

            CAPTURE   ·   current or last take
            {m.Writer.PendingFrames:N0} frames queued   ·   {m.Writer.DroppedFrames:N0} dropped   ·   Writer {(m.Writer.Failed ? "failed" : "OK")}

            PREPARATION AND EXPORT
            {m.Plans - b.Plans} graphs including effects   ·   {m.PlanSeconds - b.PlanSeconds:N3} s
            {m.Bakes - b.Bakes} plugin bakes in {m.BakeSeconds - b.BakeSeconds:N3} s   ·   {m.Reuses - b.Reuses} reused   ·   {m.BakeFailures - b.BakeFailures} failed
            {m.Exports - b.Exports} exports in {export:N3} s   ·   {speed} real time
            """;
    }
}
