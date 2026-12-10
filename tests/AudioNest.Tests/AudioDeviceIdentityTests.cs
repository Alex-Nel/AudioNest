using System.Runtime.InteropServices;
using System.Text;
using AudioNest.Hardware.SoundFlow;
using SoundFlow.Backends.MiniAudio.Enums;
using SoundFlow.Structs;
using Xunit;

namespace AudioNest.Tests;

public sealed class AudioDeviceIdentityTests
{
    [Theory]
    [InlineData(MiniAudioBackend.Wasapi)]
    [InlineData(MiniAudioBackend.Alsa)]
    [InlineData(MiniAudioBackend.PulseAudio)]
    [InlineData(MiniAudioBackend.CoreAudio)]
    [InlineData(MiniAudioBackend.Oss)]
    [InlineData(MiniAudioBackend.Sndio)]
    public void StableIdentityCopiesMeaningfulDeviceIdNotPointerNameOrPadding(MiniAudioBackend backend)
    {
        var a = Marshal.AllocHGlobal(256);
        var b = Marshal.AllocHGlobal(256);
        try
        {
            Marshal.Copy(Enumerable.Repeat((byte)0xAA, 256).ToArray(), 0, a, 256);
            Marshal.Copy(Enumerable.Repeat((byte)0xBB, 256).ToArray(), 0, b, 256);
            var bytes = (backend == MiniAudioBackend.Wasapi ? Encoding.Unicode : Encoding.UTF8).GetBytes("Device-é\0");
            Marshal.Copy(bytes, 0, a, bytes.Length);
            Marshal.Copy(bytes, 0, b, bytes.Length);
            var id = AudioDeviceIdentity.Create(backend, new DeviceInfo { Id = a, Name = "Original" });
            Assert.Equal(id, AudioDeviceIdentity.Create(backend, new DeviceInfo { Id = b, Name = "Renamed" }));
            Marshal.WriteByte(b, 0, (byte)'X');
            Assert.NotEqual(id, AudioDeviceIdentity.Create(backend, new DeviceInfo { Id = b, Name = "Original" }));
            Assert.Contains(backend.ToString(), id);
        }
        finally { Marshal.FreeHGlobal(a); Marshal.FreeHGlobal(b); }
    }

    [Fact]
    public void DirectSoundUsesGuidAndLegacyBackendsUseNamesNotEphemeralIndices()
    {
        var pointer = Marshal.AllocHGlobal(16);
        try
        {
            var bytes = Guid.NewGuid().ToByteArray();
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            var id = AudioDeviceIdentity.Create(MiniAudioBackend.DirectSound, new DeviceInfo { Id = pointer, Name = "Same" });
            Marshal.WriteByte(pointer, 0, (byte)(bytes[0] ^ 0xFF));
            Assert.NotEqual(id, AudioDeviceIdentity.Create(MiniAudioBackend.DirectSound, new DeviceInfo { Id = pointer, Name = "Same" }));
            var legacy = AudioDeviceIdentity.Create(MiniAudioBackend.WinMm, new DeviceInfo { Id = pointer, Name = "Mic" });
            Assert.Equal(legacy, AudioDeviceIdentity.Create(MiniAudioBackend.WinMm, new DeviceInfo { Id = IntPtr.Zero, Name = "Mic" }));
            Assert.NotEqual(legacy, AudioDeviceIdentity.Create(MiniAudioBackend.WinMm, new DeviceInfo { Id = pointer, Name = "Other" }));
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }
}
