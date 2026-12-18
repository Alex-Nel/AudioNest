using System.Diagnostics;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using Xunit;

namespace AudioNest.Tests;

public sealed class PhysicalDeviceFactAttribute : FactAttribute
{
    public PhysicalDeviceFactAttribute([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (Environment.GetEnvironmentVariable("AUDIONEST_PHYSICAL_DEVICE") is not ("Playback" or "Capture"))
            Skip = "Use scripts/Test-AudioDevice.ps1 to select a physical device run.";
    }
}

/// <summary>Only an explicit device run may open the default speakers or microphone.</summary>
public sealed class DeviceEnduranceTests
{
    [PhysicalDeviceFact]
    public async Task PhysicalDeviceClockAndContinuity()
    {
        var mode = Environment.GetEnvironmentVariable("AUDIONEST_PHYSICAL_DEVICE");
        Assert.True(mode is "Playback" or "Capture");
        var seconds = int.Parse(Environment.GetEnvironmentVariable("AUDIONEST_DEVICE_SECONDS")!);
        Assert.InRange(seconds, 10, 28800);
        using var temp = new TempDirectory();
        using var backend = new SoundFlowBackend();
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, new AudioStorage(temp.Path, 0)));
        engine.Diagnostics.TimingEnabled = true;
        const int rate = 48000;
        var format = ProjectPcm.AtRate(rate);
        var target = seconds * (long)rate;

        if (mode == "Capture")
        {
            // A single continuous take exercises RIFF promotion and finalization.
            AudioDiskSpace.Require(temp.Path, target * ProjectPcm.BytesPerFrame + (16L << 20), "device test capture");
            engine.Recording.Start(temp.Path, Guid.NewGuid(), format, null);
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started).TotalSeconds < seconds && !engine.Recording.ShouldStop)
                await Task.Delay(100);
            var take = await engine.Recording.StopAsync();
            var writer = engine.Diagnostics.Snapshot().Writer;
            Assert.False(writer.Failed);
            Assert.Equal(0, writer.DroppedFrames);
            var frames = (new FileInfo(take.Path).Length - WaveHeader.TakeBytes) / ProjectPcm.BytesPerFrame;
            Assert.InRange(frames, target - rate - target / 1000, target + rate + target / 1000);
            return;
        }

        // Repeat a quiet one-second test tone from a disk source without allocating
        // a multi-hour array. No input device is opened during this run.
        using var spool = engine.Media.Storage.Create(format);
        var samples = new float[rate * 2];
        for (var i = 0; i < rate; i++)
            samples[2 * i] = samples[2 * i + 1] = .01f * MathF.Sin(2 * MathF.PI * 440 * i / rate);
        spool.Append(samples);
        engine.Media.Add(TestProjects.AssetId, spool.Complete());
        var project = TestProjects.Create(rate) with
        {
            Tracks = [new AudioTrack
            {
                Clips = [.. Enumerable.Range(0, seconds).Select(i => new AudioClip
                {
                    AssetId = TestProjects.AssetId, Start = i * (long)rate, Length = rate
                })]
            }]
        };
        engine.Publish(engine.Prepare(project), false);
        var transport = (AudioTransport)engine.Transport;
        var elapsed = Stopwatch.StartNew();
        transport.Play();
        try
        {
            while (transport.IsPlaying)
            {
                await Task.Delay(100);
                Assert.True(elapsed.Elapsed.TotalSeconds < seconds * 1.01 + 10, "Device clock stalled.");
            }
            Assert.Null(transport.State.ReadError);
            Assert.Equal(target, transport.Position);
            Assert.InRange(elapsed.Elapsed.TotalSeconds, seconds * .99 - 1, seconds * 1.01 + 10);
            Assert.Equal(0, engine.Diagnostics.Snapshot().Underruns);
        }
        finally
        {
            transport.Stop();
            await transport.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
