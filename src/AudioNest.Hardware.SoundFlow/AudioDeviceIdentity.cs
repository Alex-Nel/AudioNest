using System.Runtime.InteropServices;
using System.Text;
using SoundFlow.Backends.MiniAudio.Enums;
using SoundFlow.Structs;

namespace AudioNest.Hardware.SoundFlow;

/// <summary>Copy the meaningful ma_device_id union member, never a pointer or padded union bytes.</summary>
internal static class AudioDeviceIdentity
{
    public static string Create(MiniAudioBackend backend, DeviceInfo device)
    {
        // SoundFlow 1.4.2 exposes pointers into MiniAudio's enumeration. Read them
        // before another enumeration invalidates them. Layouts are from ma_device_id.
        string identity = device.Id == IntPtr.Zero ? "" : backend switch
        {
            MiniAudioBackend.Wasapi => ReadUtf16(device.Id, 64),
            MiniAudioBackend.DirectSound => ReadGuid(device.Id),
            MiniAudioBackend.Alsa or MiniAudioBackend.PulseAudio or MiniAudioBackend.CoreAudio or
                MiniAudioBackend.Sndio => ReadUtf8(device.Id, 256),
            MiniAudioBackend.Oss => ReadUtf8(device.Id, 64),
            _ => ""
        };
        // Legacy/index-only backends have no durable identity: use the exact name
        // and reject ambiguous matches rather than choosing an arbitrary microphone.
        var key = identity.Length == 0 ? "name:" + device.Name : "id:" + identity;
        return $"miniaudio:{backend}:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(key));
    }

    private static string ReadUtf16(IntPtr pointer, int limit)
    {
        var length = 0;
        while (length < limit && Marshal.ReadInt16(pointer, length * 2) != 0) length++;
        return Marshal.PtrToStringUni(pointer, length) ?? "";
    }

    private static string ReadUtf8(IntPtr pointer, int limit)
    {
        var length = 0;
        while (length < limit && Marshal.ReadByte(pointer, length) != 0) length++;
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string ReadGuid(IntPtr pointer)
    {
        var bytes = new byte[16];
        Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return Convert.ToHexString(bytes);
    }
}
