using System.Diagnostics;
using System.Diagnostics.Tracing;
using AudioNest.Domain;

namespace AudioNest.Tests;

/// <summary>Opt-in evidence collection, never a warm-up or allocation allowance for normal tests.</summary>
internal sealed class AudioAllocationDiagnostics : IDisposable
{
    private readonly string _directory;
    private readonly EffectKind _kind;
    private readonly List<Sample> _samples = new(32);

    private readonly record struct Sample(string Phase, int Iteration, int Thread, long Bytes, long Timestamp);

    private AudioAllocationDiagnostics(string directory, EffectKind kind)
    {
        _directory = directory;
        _kind = kind;
        Directory.CreateDirectory(directory);
        // Initialize the event source before measuring; diagnostic events stay outside byte-count windows.
        _ = AudioAllocationEvents.Log;
    }

    public static AudioAllocationDiagnostics? Create(EffectKind kind) =>
        Environment.GetEnvironmentVariable("AUDIONEST_ALLOCATION_DIAGNOSTICS") is { Length: > 0 } directory
            ? new(directory, kind) : null;

    public void Begin(string phase, int iteration) =>
        AudioAllocationEvents.Log.MeasurementStart(_kind.ToString(), phase, iteration, Environment.CurrentManagedThreadId);

    public void Record(string phase, int iteration, long before, long after)
    {
        var sample = new Sample(phase, iteration, Environment.CurrentManagedThreadId, after - before, Stopwatch.GetTimestamp());
        _samples.Add(sample);
        AudioAllocationEvents.Log.MeasurementStop(_kind.ToString(), phase, iteration, sample.Bytes);
    }

    public void Dispose()
    {
        // Capture data even when a later assertion fails. No formatting or I/O occurs inside a measured callback.
        var path = Path.Combine(_directory, $"{_kind}-{Environment.ProcessId}-{Guid.NewGuid():N}.csv");
        using var writer = File.CreateText(path);
        writer.WriteLine("effect,phase,iteration,pid,managed_thread,allocated_bytes,stopwatch_timestamp");
        foreach (var sample in _samples)
            writer.WriteLine(FormattableString.Invariant(
                $"{_kind},{sample.Phase},{sample.Iteration},{Environment.ProcessId},{sample.Thread},{sample.Bytes},{sample.Timestamp}"));
    }
}

[EventSource(Name = "AudioNest-AudioAllocationDiagnostics")]
internal sealed class AudioAllocationEvents : EventSource
{
    public static readonly AudioAllocationEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void MeasurementStart(string effect, string phase, int iteration, int managedThread) =>
        WriteEvent(1, effect, phase, iteration, managedThread);

    [Event(2, Level = EventLevel.Informational)]
    public void MeasurementStop(string effect, string phase, int iteration, long allocatedBytes) =>
        WriteEvent(2, effect, phase, iteration, allocatedBytes);
}
