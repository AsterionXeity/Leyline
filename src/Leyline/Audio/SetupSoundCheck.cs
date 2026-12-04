using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Leyline.Audio;

/// <summary>
/// Sound check for the first-start setup: live levels of your inputs and of the apps playing, "hear yourself"
/// (an input played straight to where you listen) and a test chime on any listening device.
/// Runs on its own, without the engine, because the channels don't exist yet while you set them up.
/// </summary>
public sealed class SetupSoundCheck : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, Input> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, float> _appPeaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<Chime>> _chimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _processNames = new();
    private readonly System.Threading.Timer _poll;
    private List<MMDevice> _renderDevices = new();
    private DateTime _devicesRefreshed = DateTime.MinValue;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private bool _disposed;

    private sealed class Input
    {
        public required WasapiCapture Capture;
        public float Peak;
        public BufferedWaveProvider? LoopBuffer;
        public VolumeSampleProvider? LoopVolume;
        public WasapiOut? LoopOut;
    }

    public SetupSoundCheck()
    {
        _poll = new System.Threading.Timer(_ => PollApps(), null, 0, 80);
    }

    // ---- Inputs ------------------------------------------------------------------------------------------------

    /// <summary>Listens to exactly these inputs (microphones and instruments) for their levels.</summary>
    public void SetInputs(IEnumerable<string> deviceIds)
    {
        var wanted = new HashSet<string>(deviceIds, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            if (_disposed)
                return;
            foreach (var id in _inputs.Keys.Where(k => !wanted.Contains(k)).ToList())
            {
                StopInput(_inputs[id]);
                _inputs.Remove(id);
            }
            foreach (var id in wanted.Where(w => !_inputs.ContainsKey(w)))
            {
                try
                {
                    var capture = new WasapiCapture(_enumerator.GetDevice(id), true, 20);
                    var input = new Input { Capture = capture };
                    capture.DataAvailable += (_, e) =>
                    {
                        float peak = Peak(e.Buffer, e.BytesRecorded, capture.WaveFormat);
                        input.Peak = Math.Max(peak, input.Peak * 0.8f);
                        input.LoopBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    };
                    capture.StartRecording();
                    _inputs[id] = input;
                }
                catch
                {
                    // Busy or unplugged: it just shows no level
                }
            }
        }
    }

    public float InputPeak(string deviceId)
    {
        lock (_lock)
            return _inputs.TryGetValue(deviceId, out var input) ? input.Peak : 0f;
    }

    public bool IsHearingYourself(string inputId)
    {
        lock (_lock)
            return _inputs.TryGetValue(inputId, out var input) && input.LoopOut != null;
    }

    /// <summary>Plays an input straight to a listening device (null: stops it).</summary>
    public void HearYourself(string inputId, string? listenDeviceId, float volume) =>
        Task.Run(() => HearYourselfNow(inputId, listenDeviceId, volume));

    private void HearYourselfNow(string inputId, string? listenDeviceId, float volume)
    {
        lock (_lock)
        {
            if (!_inputs.TryGetValue(inputId, out var input))
                return;
            StopLoop(input);
            if (listenDeviceId == null)
                return;
            try
            {
                var device = listenDeviceId.Length > 0
                    ? _enumerator.GetDevice(listenDeviceId)
                    : _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                int rate = device.AudioClient.MixFormat.SampleRate;
                var buffer = new BufferedWaveProvider(input.Capture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(250)
                };
                ISampleProvider samples = ToStereo(buffer.ToSampleProvider());
                if (samples.WaveFormat.SampleRate != rate)
                    samples = new WdlResamplingSampleProvider(samples, rate);
                var gain = new VolumeSampleProvider(samples) { Volume = volume };
                var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 30);
                output.Init(gain);
                input.LoopBuffer = buffer;
                input.LoopVolume = gain;
                input.LoopOut = output;
                output.Play();
            }
            catch (Exception ex)
            {
                Log($"Hear yourself on {listenDeviceId} failed: {ex.Message}");
                StopLoop(input);
            }
        }
    }

    public void SetHearYourselfVolume(string inputId, float volume)
    {
        lock (_lock)
            if (_inputs.TryGetValue(inputId, out var input) && input.LoopVolume != null)
                input.LoopVolume.Volume = volume;
    }

    // ---- Devices ----------------------------------------------------------------------------------------------

    private readonly ConcurrentDictionary<string, MMDevice?> _endpoints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a playback device is playing right now (Leyline's System device for Desktop, say).</summary>
    public float EndpointPeak(string endpointId)
    {
        try
        {
            var device = _endpoints.GetOrAdd(endpointId, id =>
            {
                try { return _enumerator.GetDevice(id); } catch { return null; }
            });
            return device?.AudioMeterInformation.MasterPeakValue ?? 0f;
        }
        catch
        {
            return 0f;
        }
    }

    // ---- Apps --------------------------------------------------------------------------------------------------

    /// <summary>The loudest of the apps that match (by process name) right now.</summary>
    public float AppsPeak(Func<string, bool> match)
    {
        float peak = 0f;
        foreach (var (name, value) in _appPeaks)
            if (value > peak && match(name))
                peak = value;
        return peak;
    }

    private int _polling;

    private void PollApps()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1)
            return;   // the last poll is still running
        try
        {
            if (_disposed)
                return;
            bool refresh = DateTime.UtcNow - _devicesRefreshed > TimeSpan.FromSeconds(2);
            if (refresh)
            {
                _renderDevices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
                _devicesRefreshed = DateTime.UtcNow;
            }

            var peaks = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in _renderDevices)
            {
                try
                {
                    var manager = device.AudioSessionManager;
                    if (refresh)
                        manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        uint pid = session.GetProcessID;
                        if (pid == 0 || pid == _ownPid || session.State != AudioSessionState.AudioSessionStateActive)
                            continue;
                        string? name = ProcessName(pid);
                        if (name == null)
                            continue;
                        float peak = session.AudioMeterInformation.MasterPeakValue;
                        if (!peaks.TryGetValue(name, out var old) || peak > old)
                            peaks[name] = peak;
                    }
                }
                catch
                {
                }
            }

            foreach (var key in _appPeaks.Keys)
                if (!peaks.ContainsKey(key))
                    _appPeaks[key] = _appPeaks[key] * 0.7f;
            foreach (var (name, peak) in peaks)
                _appPeaks[name] = Math.Max(peak, _appPeaks.TryGetValue(name, out var old) ? old * 0.8f : 0f);
        }
        catch
        {
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    private string? ProcessName(uint pid)
    {
        if (_processNames.TryGetValue(pid, out var name))
            return name;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            name = process.ProcessName;
        }
        catch
        {
            name = null;
        }
        _processNames[pid] = name!;
        return name;
    }

    // ---- Test chime --------------------------------------------------------------------------------------------

    /// <summary>
    /// Plays a short chime on each device (empty ID: Windows' default); its level shows under the key. When a device
    /// can't play it, it plays on the fallback devices instead. Runs off the UI thread (WASAPI wants a free-threaded one).
    /// </summary>
    public void PlayChime(string key, IReadOnlyList<string> deviceIds, float volume, IReadOnlyList<string>? fallback = null)
    {
        _ = Task.Run(() =>
        {
            bool played = false;
            foreach (var id in deviceIds.DefaultIfEmpty(string.Empty))
                played |= PlayChimeOn(key, id, volume);
            if (!played && fallback != null)
                foreach (var id in fallback.DefaultIfEmpty(string.Empty))
                    PlayChimeOn(key, id, volume);
        });
    }

    private bool PlayChimeOn(string key, string id, float volume)
    {
        {
            try
            {
                var device = id.Length > 0
                    ? _enumerator.GetDevice(id)
                    : _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var chime = new Chime(device.AudioClient.MixFormat.SampleRate, volume);
                var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 40);
                output.Init(chime);
                var list = _chimes.GetOrAdd(key, _ => new List<Chime>());
                lock (list)
                    list.Add(chime);
                output.PlaybackStopped += (_, _) =>
                {
                    lock (list)
                        list.Remove(chime);
                    output.Dispose();
                };
                output.Play();
                return true;
            }
            catch (Exception ex)
            {
                Log($"Test sound on {id} failed: {ex.Message}");
                return false;
            }
        }
    }

    private static void Log(string line)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Leyline", "setup-sound.log");
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    public float ChimePeak(string key)
    {
        if (!_chimes.TryGetValue(key, out var list))
            return 0f;
        lock (list)
            return list.Count == 0 ? 0f : list.Max(c => c.Level);
    }

    /// <summary>Two soft bell tones that fade out (no clicks).</summary>
    private sealed class Chime : ISampleProvider
    {
        private readonly int _rate;
        private readonly int _length;
        private readonly float _volume;
        private int _position;

        public Chime(int rate, float volume)
        {
            _rate = rate;
            _volume = volume;
            _length = (int)(rate * 1.1);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        }

        public WaveFormat WaveFormat { get; }
        public float Level { get; private set; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / 2, _length - _position);
            if (frames <= 0)
            {
                Level = 0;
                return 0;
            }
            for (int i = 0; i < frames; i++, _position++)
            {
                double t = (double)_position / _rate;
                double second = t - 0.18;
                double v = Tone(t, 880) + (second > 0 ? Tone(second, 1318.5) : 0);
                float s = (float)(v * 0.35 * _volume);
                buffer[offset + i * 2] = s;
                buffer[offset + i * 2 + 1] = s;
            }
            double now = (double)_position / _rate;
            // The level before the volume: the tile's fader meter applies the volume itself
            Level = (float)Math.Min(1, Envelope(now) * 0.9 + (now > 0.18 ? Envelope(now - 0.18) * 0.9 : 0));
            return frames * 2;
        }

        private static double Envelope(double t) => t < 0.008 ? t / 0.008 : Math.Exp(-(t - 0.008) * 5);
        private static double Tone(double t, double hz) => Math.Sin(2 * Math.PI * hz * t) * Envelope(t);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    private static ISampleProvider ToStereo(ISampleProvider source)
    {
        if (source.WaveFormat.Channels == 1)
            return new MonoToStereoSampleProvider(source);
        if (source.WaveFormat.Channels == 2)
            return source;
        var stereo = new MultiplexingSampleProvider([source], 2);
        stereo.ConnectInputToOutput(0, 0);
        stereo.ConnectInputToOutput(1, 1);
        return stereo;
    }

    private static float Peak(byte[] buffer, int bytes, WaveFormat format)
    {
        float peak = 0f;
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        if (isFloat)
        {
            for (int i = 0; i + 4 <= bytes; i += 4)
                peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer, i)));
        }
        else if (format.BitsPerSample == 16)
        {
            for (int i = 0; i + 2 <= bytes; i += 2)
                peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buffer, i) / 32768f));
        }
        return Math.Min(peak, 1f);
    }

    private static void StopLoop(Input input)
    {
        try { input.LoopOut?.Stop(); } catch { }
        try { input.LoopOut?.Dispose(); } catch { }
        input.LoopOut = null;
        input.LoopBuffer = null;
        input.LoopVolume = null;
    }

    private static void StopInput(Input input)
    {
        StopLoop(input);
        try { input.Capture.StopRecording(); } catch { }
        try { input.Capture.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var input in _inputs.Values)
                StopInput(input);
            _inputs.Clear();
        }
        _poll.Dispose();
    }
}
