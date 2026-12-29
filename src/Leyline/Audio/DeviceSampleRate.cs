using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Leyline.VirtualAudio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Leyline.Audio;

/// <summary>
/// The sample rate Windows runs a playback device at: "Default Format" in the Sound control panel. It belongs to the
/// device and counts for every app that plays on it; Windows remembers it. Changing it ends every stream that is
/// playing on the device, Leyline's too, so the caller has to open those again. Slow calls: not for the UI thread.
/// </summary>
public static class DeviceSampleRate
{
    static readonly int[] Rates = [44100, 48000, 88200, 96000, 176400, 192000];

    // Sample sizes to try, as (bits stored, bits used): a device can offer its higher rates in only some of them
    static readonly (int Stored, int Used)[] Depths = [(32, 24), (24, 24), (32, 32), (16, 16)];

    static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");
    const int FormatSize = 40;   // WAVEFORMATEXTENSIBLE

    // AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED
    const int ExclusiveNotAllowed = unchecked((int)0x8889000E);

    /// <summary>
    /// The rate a device runs at, and the ones it can run at (always with the current one). <paramref name="Problem"/>:
    /// why Windows couldn't say which others it can.
    /// </summary>
    public sealed record State(int Current, IReadOnlyList<int> Supported, string? Problem);

    /// <summary>Null when the device is gone or Windows doesn't say.</summary>
    public static State? Read(string deviceId)
    {
        try
        {
            if (ReadFormat(deviceId) is not { } format)
                return null;
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            string? problem = null;
            var supported = Rates.Where(rate => rate == format.Rate || Find(device, format, rate, ref problem) != null).ToList();
            if (!supported.Contains(format.Rate))
                supported.Add(format.Rate);
            supported.Sort();
            return new State(format.Rate, supported, problem);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The rate a device runs at now, or 0.</summary>
    public static int ReadCurrent(string deviceId)
    {
        try { return ReadFormat(deviceId)?.Rate ?? 0; }
        catch { return 0; }
    }

    /// <summary>Changes a device's rate. Keeps its channels, and its sample size when the device allows that.</summary>
    public static bool Set(string deviceId, int rate, out string error)
    {
        error = string.Empty;
        try
        {
            if (ReadFormat(deviceId) is not { } format)
            {
                error = "Windows can't find the device.";
                return false;
            }
            if (format.Rate == rate)
                return true;
            Format? wanted;
            string? problem = null;
            using (var enumerator = new MMDeviceEnumerator())
            using (var device = enumerator.GetDevice(deviceId))
                wanted = Find(device, format, rate, ref problem);
            if (wanted is not { } next)
            {
                error = problem ?? "The device doesn't support that rate.";
                return false;
            }

            var policy = EndpointNames.OpenPolicy();
            IntPtr endpoint = Marshal.AllocCoTaskMem(FormatSize), mix = Marshal.AllocCoTaskMem(FormatSize);
            try
            {
                // Windows mixes in 32-bit float at the device's rate
                Marshal.Copy(next.ToBytes(), 0, endpoint, FormatSize);
                Marshal.Copy((next with { Stored = 32, Used = 32, Kind = Float }).ToBytes(), 0, mix, FormatSize);
                int hr = policy.SetDeviceFormat(deviceId, endpoint, mix);
                if (hr < 0)
                {
                    error = $"Windows didn't accept it (0x{hr:X8}).";
                    return false;
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(endpoint);
                Marshal.FreeCoTaskMem(mix);
                Marshal.ReleaseComObject(policy);
            }
            if (ReadFormat(deviceId)?.Rate == rate)
                return true;
            error = "Windows kept the old rate.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    static Format? ReadFormat(string deviceId)
    {
        var policy = EndpointNames.OpenPolicy();
        IntPtr format = IntPtr.Zero;
        try
        {
            if (policy.GetDeviceFormat(deviceId, 0, out format) < 0 || format == IntPtr.Zero)
                return null;
            int size = 18 + (ushort)Marshal.ReadInt16(format, 16);
            var bytes = new byte[size];
            Marshal.Copy(format, bytes, 0, size);
            return Format.FromBytes(bytes);
        }
        finally
        {
            if (format != IntPtr.Zero)
                Marshal.FreeCoTaskMem(format);
            Marshal.ReleaseComObject(policy);
        }
    }

    /// <summary>The format to run the device in at a rate: its own sample size first, then the best other one.</summary>
    static Format? Find(MMDevice device, Format now, int rate, ref string? problem)
    {
        using var client = device.AudioClient;
        foreach (var candidate in Depths.Select(d => now with { Rate = rate, Stored = d.Stored, Used = d.Used, Kind = Pcm })
                     .Prepend(now with { Rate = rate }))
        {
            IntPtr pointer = Marshal.AllocCoTaskMem(FormatSize);
            try
            {
                Marshal.Copy(candidate.ToBytes(), 0, pointer, FormatSize);
                // Exclusive mode asks the hardware itself; shared mode only ever says yes to the current rate
                if (client.IsFormatSupported(AudioClientShareMode.Exclusive, WaveFormat.MarshalFromPtr(pointer)))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Not a format this driver knows
            }
            catch (COMException ex)
            {
                if (ex.HResult == ExclusiveNotAllowed)
                {
                    problem = "Windows doesn't let apps ask this device. Turn on \"Allow applications to take exclusive control\" in its Windows sound properties to change the rate here.";
                    return null;
                }
                problem ??= "Windows couldn't check its other rates just now.";
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
        return null;
    }

    readonly record struct Format(int Channels, int Rate, int Stored, int Used, uint Speakers, Guid Kind)
    {
        public static Format FromBytes(byte[] b)
        {
            int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
            int channels = U16(2), stored = U16(14);
            bool extensible = U16(0) == 0xFFFE && b.Length >= FormatSize;
            return new Format(channels, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4)), stored,
                extensible ? U16(18) : stored,
                extensible ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(20)) : channels == 1 ? 4u : channels == 2 ? 3u : 0u,
                extensible ? new Guid(b.AsSpan(24, 16)) : U16(0) == 3 ? Float : Pcm);
        }

        public byte[] ToBytes()
        {
            var b = new byte[FormatSize];
            void U16(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)value);
            int block = Channels * Stored / 8;
            U16(0, 0xFFFE);
            U16(2, Channels);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), Rate);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), Rate * block);
            U16(12, block);
            U16(14, Stored);
            U16(16, FormatSize - 18);
            U16(18, Used);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), Speakers);
            Kind.TryWriteBytes(b.AsSpan(24));
            return b;
        }
    }
}
