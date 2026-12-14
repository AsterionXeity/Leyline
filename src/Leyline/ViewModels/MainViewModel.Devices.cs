using Leyline.Services;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace Leyline.ViewModels;

/// <summary>
/// Watches Windows' sound devices being plugged in and out, and tells you when a device Leyline has saved (where
/// you listen, a microphone channel's device, another listening device's mix) is gone: a popup in the window and a
/// Windows notification.
/// </summary>
public partial class MainViewModel
{
    private DeviceWatcher? _renderWatcher;
    private DeviceWatcher? _captureWatcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _deviceChangeTimer;
    private HashSet<string> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on the UI thread with the saved devices that just went missing (names, for the popup).</summary>
    public event Action<IReadOnlyList<string>>? SavedDevicesMissing;

    /// <summary>The saved devices Windows doesn't have right now, as "device (where it's used)".</summary>
    public List<string> MissingSavedDevices()
    {
        var missing = new List<string>();
        if (AllDevices.Count == 0)
            return missing;   // the lookup failed: nothing is known to be missing
        var ids = new HashSet<string>(AllDevices.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(Config.MonitorOutputDeviceId) && !ids.Contains(Config.MonitorOutputDeviceId))
            missing.Add("Your listening device");
        foreach (var ch in Channels.Where(c => c.IsHardwareInput && !string.IsNullOrWhiteSpace(c.DeviceId) && !ids.Contains(c.DeviceId)))
            missing.Add($"{ShortDeviceName(ch.DeviceName)} ({ch.Name})");
        foreach (var mix in MixBuses.Where(m => m.IsDeviceMix && !string.IsNullOrWhiteSpace(m.OutputDeviceId) && !ids.Contains(m.OutputDeviceId)))
            missing.Add($"{mix.Name} (output)");
        return missing;
    }

    /// <summary>Starts watching for sound devices being plugged in and out. Call once the window is up.</summary>
    public void StartDeviceWatch()
    {
        if (_dispatcherQueue == null || _renderWatcher != null)
            return;
        _deviceChangeTimer = _dispatcherQueue.CreateTimer();
        _deviceChangeTimer.Interval = TimeSpan.FromSeconds(1.5);
        _deviceChangeTimer.IsRepeating = false;
        _deviceChangeTimer.Tick += (_, _) => OnCableEndpointsChanged();

        try
        {
            _renderWatcher = Watch(MediaDevice.GetAudioRenderSelector());
            _captureWatcher = Watch(MediaDevice.GetAudioCaptureSelector());
        }
        catch (Exception ex)
        {
            LeylineDriverService.Log($"device watch failed: {ex.Message}");
        }

        // What's missing from the start (a device saved last time and unplugged since)
        CheckSavedDevices();
    }

    public void StopDeviceWatch()
    {
        foreach (var w in new[] { _renderWatcher, _captureWatcher })
        {
            try { if (w is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted }) w.Stop(); }
            catch { }
        }
        _renderWatcher = _captureWatcher = null;
    }

    private DeviceWatcher Watch(string selector)
    {
        var watcher = DeviceInformation.CreateWatcher(selector, ["System.Devices.InterfaceEnabled"]);
        bool ready = false;
        watcher.EnumerationCompleted += (_, _) => ready = true;
        watcher.Added += (_, _) => { if (ready) DeviceChangedSoon(); };
        watcher.Removed += (_, _) => { if (ready) DeviceChangedSoon(); };
        // An unplugged endpoint usually stays known to Windows, just turned off
        watcher.Updated += (_, e) => { if (ready && e.Properties.ContainsKey("System.Devices.InterfaceEnabled")) DeviceChangedSoon(); };
        watcher.Start();
        return watcher;
    }

    // Plugging a device in fires several events: look the devices up once they settle
    private void DeviceChangedSoon() => _dispatcherQueue?.TryEnqueue(() =>
    {
        _deviceChangeTimer?.Stop();
        _deviceChangeTimer?.Start();
    });

    /// <summary>Tells you about saved devices that went missing since the last check (each one once until it's back).</summary>
    private void CheckSavedDevices()
    {
        var missing = MissingSavedDevices();
        if (AllDevices.Count == 0)
            return;
        var now = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
        var fresh = missing.Where(m => !_reportedMissing.Contains(m)).ToList();
        _reportedMissing = now;
        if (fresh.Count == 0)
            return;

        LeylineDriverService.Log($"saved devices missing: {string.Join(", ", missing)}");
        SavedDevicesMissing?.Invoke(missing);
        NotificationService.ShowDevicesMissing(missing);
    }
}
