using System.Globalization;
using Leyline.Audio;
using Leyline.Services;

namespace Leyline.ViewModels;

/// <summary>The sample rate (kHz) of the devices you listen on.</summary>
public sealed partial class MainViewModel
{
    private int _listeningRate;
    private string _listeningRateId = string.Empty;
    private bool _changingRate;
    private long _reopenNotBefore;
    private long _reopenWaitMs;

    /// <summary>The listening device's rate was changed outside Leyline, in Windows or by the device's own program.</summary>
    public event Action? ListeningRateChanged;

    /// <summary>The rate your listening device runs at, for the mixer's status bar ("48", "44.1").</summary>
    public string ListeningRateKhz => RateKhz(_listeningRate > 0 ? _listeningRate : AudioEngine.SampleRate);

    public static string RateKhz(int rate) => (rate / 1000.0).ToString("0.###", CultureInfo.CurrentCulture);

    private string ListeningDeviceId => _selectedMonitorDevice is { IsNone: false } device ? device.Id : string.Empty;

    /// <summary>
    /// Reads the listening device's rate in the background and checks that Leyline still plays there: when you pick a
    /// device, and every few seconds. A change of the device's format outside Leyline ends the sound, so it is started
    /// again. Call from the UI thread.
    /// </summary>
    public async void RefreshListeningRate()
    {
        if (_changingRate)
            return;
        ReopenStoppedOutputs();
        string id = ListeningDeviceId;
        var (rate, plays) = id.Length == 0
            ? (0, true)
            : await Task.Run(() => (DeviceSampleRate.ReadCurrent(id), Engine.OutputsRun(id, id)));
        if (_changingRate || id != ListeningDeviceId)
            return;
        bool sameDevice = id == _listeningRateId;
        if (rate == 0 && sameDevice)
            return;   // no answer this time
        bool changedOutside = sameDevice && _listeningRate > 0 && rate != _listeningRate;
        _listeningRateId = id;
        _listeningRate = rate;
        if (plays || !sameDevice || changedOutside)
        {
            _reopenWaitMs = 0;
            _reopenNotBefore = 0;
        }
        if ((plays && !changedOutside) || rate == 0 || Environment.TickCount64 < _reopenNotBefore)
            return;

        _changingRate = true;
        try
        {
            bool firstTry = _reopenWaitMs == 0;
            plays = await ReopenOutputsAsync(id, changedOutside ? 8 : 1);
            if (firstTry || plays)
                LeylineDriverService.Log($"playback on the listening device had stopped ({rate} Hz{(changedOutside ? ", changed outside Leyline" : "")}); sound {(plays ? "ok" : "did not start again")}");
            // Another program can hold the device for itself: ask less and less often
            _reopenWaitMs = plays ? 0 : Math.Min(60_000, Math.Max(4_000, _reopenWaitMs * 2));
            _reopenNotBefore = Environment.TickCount64 + _reopenWaitMs;
        }
        finally
        {
            _changingRate = false;
        }
        if (changedOutside)
            ListeningRateChanged?.Invoke();
    }

    private bool _reopeningStopped;

    /// <summary>The other devices you listen on: starts the ones that stopped again, in the background.</summary>
    private async void ReopenStoppedOutputs()
    {
        if (_reopeningStopped)
            return;
        _reopeningStopped = true;
        try
        {
            await Task.Run(Engine.ReopenStoppedOutputs);
        }
        catch (Exception ex)
        {
            LeylineDriverService.Log($"reopening the other outputs: {ex.Message}");
        }
        finally
        {
            _reopeningStopped = false;
        }
    }

    /// <summary>
    /// Changes the rate a playback device runs at, then opens Leyline's playback on it again. Returns what went wrong,
    /// or null, and whether the rate was changed.
    /// </summary>
    public async Task<(bool Changed, string? Error)> SetDeviceRateAsync(string deviceId, int rate)
    {
        if (_changingRate)
            return (false, "Leyline is still busy with the last change.");
        _changingRate = true;
        try
        {
            string error = string.Empty;
            bool changed = await Task.Run(() => DeviceSampleRate.Set(deviceId, rate, out error));
            // Also after a failure: Windows can have ended the streams before it refused
            bool plays = await ReopenOutputsAsync(deviceId, 8);
            LeylineDriverService.Log($"playback device rate to {rate} Hz: {(changed ? "ok" : "failed - " + error)}; sound {(plays ? "ok" : "did not start again")}");
            if (!plays)
                error = (error + " The sound didn't start again. Pick another playback device and then this one.").Trim();
            return (changed, error.Length > 0 ? error : null);
        }
        finally
        {
            _changingRate = false;
            if (deviceId == _listeningRateId)
                _listeningRateId = string.Empty;   // so that this isn't taken for a change from outside
            RefreshListeningRate();
        }
    }

    /// <summary>Windows can take a moment to let streams open again after a change, so this can try a few times.</summary>
    private async Task<bool> ReopenOutputsAsync(string deviceId, int attempts)
    {
        bool plays = await Task.Run(() =>
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    Engine.ReopenOutputs(deviceId, ListeningDeviceId);
                    Thread.Sleep(250);   // an output that can't start says so a moment after it was opened
                    if (Engine.OutputsRun(deviceId, ListeningDeviceId))
                        return true;
                }
                catch (Exception ex)
                {
                    LeylineDriverService.Log($"reopening playback: {ex.Message}");
                    Thread.Sleep(250);
                }
            }
            return false;
        });
        if (plays || attempts > 1)
            Engine.RestartChannelsOn(deviceId);
        return plays;
    }
}
