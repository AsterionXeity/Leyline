using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Leyline.Audio;

/// <summary>
/// WasapiOut that says so when it has ended. NAudio's own keeps reporting Playing after an error stopped it, for
/// example because the device's format was changed in Windows.
/// </summary>
public sealed class WindowsOutput : WasapiOut, IWavePlayer
{
    volatile bool _ended;

    public WindowsOutput(MMDevice device, int latencyMs) : base(device, AudioClientShareMode.Shared, true, latencyMs)
    {
        PlaybackStopped += (_, _) => _ended = true;
    }

    public new PlaybackState PlaybackState => _ended ? PlaybackState.Stopped : base.PlaybackState;
}
