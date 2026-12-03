using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Leyline.VirtualAudio;

/// <summary>
/// Leyline's virtual sound card for the app: the cables, the USB/IP server that presents them to Windows as
/// "Leyline Virtual Audio", and attaching it through usbip-win2 (whose Microsoft-signed driver needs no test signing).
/// The cables work whether or not Windows has attached the device; the endpoints only matter for routing apps.
/// </summary>
public sealed class VirtualAudioHost
{
    readonly UsbAudioDevice _device;
    readonly UsbIpServer _server;
    readonly Action<string> _log;
    readonly object _lifecycleLock = new();
    readonly object _lock = new();
    Dictionary<int, string> _endpointIds = new();
    CancellationTokenSource? _attachCancellation;
    Task? _attachTask;
    int? _port;
    bool _started;
    bool _timerPeriodActive;

    public IReadOnlyList<VirtualCable> Cables => _device.Cables;

    /// <summary>usbip-win2 has attached the device and Windows created an endpoint for every cable.</summary>
    public bool IsReady { get; private set; }

    /// <summary>Raised (on a worker thread) when the cables' Windows endpoints appear or go away.</summary>
    public event Action? EndpointsChanged;

    public VirtualAudioHost(IReadOnlyList<VirtualCable> cables, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
        _device = new UsbAudioDevice(cables);
        _server = new UsbIpServer(_device, _log);
    }

    /// <summary>usbip.exe of the installed usbip-win2, or null when it is not installed.</summary>
    public static string? FindUsbip()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (string name in key?.GetSubKeyNames() ?? [])
            {
                using var app = key!.OpenSubKey(name);
                if (app?.GetValue("DisplayName") is string display && display.StartsWith("USBip", StringComparison.OrdinalIgnoreCase) &&
                    app.GetValue("InstallLocation") is string location)
                {
                    string exe = Path.Combine(location, "usbip.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
        }
        catch { }
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "USBip", "usbip.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    /// <summary>Starts the server and attaches the device in the background.</summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            lock (_lock)
            {
                if (_started) return;
                _started = true;
            }
            timeBeginPeriod(1);   // the cable streams and the USB/IP pacing run on 1 ms sleeps
            _timerPeriodActive = true;
            try
            {
                _server.Start();
            }
            catch (Exception ex)
            {
                lock (_lock) _started = false;
                _server.Stop();
                timeEndPeriod(1);
                _timerPeriodActive = false;
                _log($"USB/IP server failed to start: {ex.Message}");
                return;
            }

            var cancellation = new CancellationTokenSource();
            lock (_lock)
            {
                _attachCancellation = cancellation;
                _attachTask = Task.Run(() => Attach(cancellation.Token));
            }
        }
    }

    /// <summary>Detaches the device (Windows then sees it unplugged) and stops the server.</summary>
    public void Stop()
    {
        lock (_lifecycleLock)
        {
            CancellationTokenSource? cancellation;
            Task? attachTask;
            lock (_lock)
            {
                _started = false;
                cancellation = _attachCancellation;
                attachTask = _attachTask;
            }

            cancellation?.Cancel();
            try
            {
                attachTask?.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _log($"USB/IP attach worker stopped with an error: {ex.Message}");
            }

            int? port;
            lock (_lock)
            {
                port = _port;
                _port = null;
                _attachCancellation = null;
                _attachTask = null;
            }
            string? usbip = FindUsbip();
            if (usbip != null)
            {
                if (port is int attachedPort)
                    RunUsbip(usbip, $"detach -p {attachedPort}", 5000);
                if (attachTask != null)
                    DetachAttachedDevices(usbip);
            }
            _server.Stop();
            cancellation?.Dispose();
            if (_timerPeriodActive)
            {
                timeEndPeriod(1);
                _timerPeriodActive = false;
            }
            SetEndpoints(new());
        }
    }

    /// <summary>Windows endpoint ID of a cable, or null while the device is not attached.</summary>
    public string? EndpointId(int cableIndex)
    {
        lock (_lock) return _endpointIds.TryGetValue(cableIndex, out var id) ? id : null;
    }

    void Attach(CancellationToken cancellationToken)
    {
        bool loggedMissingUsbip = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? usbip = FindUsbip();
            if (usbip == null)
            {
                if (!loggedMissingUsbip)
                {
                    _log("usbip-win2 is not installed: Leyline's audio devices are unavailable");
                    loggedMissingUsbip = true;
                }
                if (cancellationToken.WaitHandle.WaitOne(1000)) return;
                continue;
            }
            loggedMissingUsbip = false;

            // A device left attached by a Leyline that did not exit cleanly points at a dead connection: detach it first
            DetachAttachedDevices(usbip, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;

            string result = RunUsbip(usbip, $"attach -r 127.0.0.1 -b {UsbIpServer.BusId}", 15000, cancellationToken);
            var attached = Regex.Match(result, @"attached to port (\d+)", RegexOptions.IgnoreCase);
            if (!attached.Success)
            {
                if (cancellationToken.IsCancellationRequested) return;
                _log($"usbip attach failed: {result.Trim()}");
                if (cancellationToken.WaitHandle.WaitOne(2000)) return;
                continue;
            }
            int port = int.Parse(attached.Groups[1].Value);
            lock (_lock) _port = port;
            _log($"attached on usbip port {port}");
            if (cancellationToken.IsCancellationRequested) return;

            // Keep watching: endpoints can become unavailable after initial enumeration.
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    EndpointNames.Apply(Cables);
                    var found = EndpointNames.FindEndpoints(Cables).ToDictionary(kv => kv.Key, kv => kv.Value.ID);
                    SetEndpoints(found);
                }
                catch (Exception ex)
                {
                    _log($"endpoint naming: {ex.Message}");
                }
                if (cancellationToken.WaitHandle.WaitOne(1000)) return;
            }
            return;
        }
    }

    void SetEndpoints(Dictionary<int, string> ids)
    {
        lock (_lock)
        {
            bool ready = ids.Count == Cables.Count;
            if (ready == IsReady && ids.Count == _endpointIds.Count && !ids.Except(_endpointIds).Any())
                return;
            _endpointIds = ids;
            IsReady = ready;
        }
        EndpointsChanged?.Invoke();
    }

    static void DetachAttachedDevices(string usbip, CancellationToken cancellationToken = default)
    {
        string ports = RunUsbip(usbip, "port", 5000, cancellationToken);
        foreach (Match m in Regex.Matches(ports, @"Port (\d+):[^\n]*\n[^\n]*\(1209:5401\)", RegexOptions.IgnoreCase))
        {
            RunUsbip(usbip, $"detach -p {int.Parse(m.Groups[1].Value)}", 5000, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
        }
    }

    static string RunUsbip(string usbip, string arguments, int timeoutMs, CancellationToken cancellationToken = default)
    {
        try
        {
            var psi = new ProcessStartInfo(usbip, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!p.WaitForExit(100))
            {
                if (cancellationToken.IsCancellationRequested || timer.ElapsedMilliseconds >= timeoutMs)
                {
                    bool cancelled = cancellationToken.IsCancellationRequested;
                    try { p.Kill(entireProcessTree: true); } catch { }
                    p.WaitForExit();
                    return cancelled ? stdout.Result + stderr.Result : "timed out";
                }
            }
            return stdout.Result + stderr.Result;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
}
