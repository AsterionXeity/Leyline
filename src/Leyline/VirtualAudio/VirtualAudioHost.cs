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
    readonly object _lock = new();
    Dictionary<int, string> _endpointIds = new();
    int? _port;
    bool _started;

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
        lock (_lock)
        {
            if (_started) return;
            _started = true;
        }
        timeBeginPeriod(1);   // the cable streams and the USB/IP pacing run on 1 ms sleeps
        try
        {
            _server.Start();
        }
        catch (Exception ex)
        {
            _log($"USB/IP server failed to start: {ex.Message}");
            return;
        }
        Task.Run(Attach);
    }

    /// <summary>Detaches the device (Windows then sees it unplugged) and stops the server.</summary>
    public void Stop()
    {
        string? usbip = FindUsbip();
        if (usbip != null && _port is int port)
            RunUsbip(usbip, $"detach -p {port}", 5000);
        _port = null;
        _server.Stop();
        SetEndpoints(new());
    }

    /// <summary>Windows endpoint ID of a cable, or null while the device is not attached.</summary>
    public string? EndpointId(int cableIndex)
    {
        lock (_lock) return _endpointIds.TryGetValue(cableIndex, out var id) ? id : null;
    }

    void Attach()
    {
        string? usbip = FindUsbip();
        if (usbip == null)
        {
            _log("usbip-win2 is not installed: Leyline's audio devices are unavailable");
            return;
        }

        // A device left attached by a Leyline that did not exit cleanly points at a dead connection: detach it first
        string ports = RunUsbip(usbip, "port", 5000);
        foreach (Match m in Regex.Matches(ports, @"Port (\d+):[^\n]*\n[^\n]*\(1209:5401\)", RegexOptions.IgnoreCase))
            RunUsbip(usbip, $"detach -p {int.Parse(m.Groups[1].Value)}", 5000);

        string result = RunUsbip(usbip, $"attach -r 127.0.0.1 -b {UsbIpServer.BusId}", 15000);
        var attached = Regex.Match(result, @"attached to port (\d+)", RegexOptions.IgnoreCase);
        if (!attached.Success)
        {
            _log($"usbip attach failed: {result.Trim()}");
            return;
        }
        _port = int.Parse(attached.Groups[1].Value);
        _log($"attached on usbip port {_port}");

        // Windows installs the device and creates its endpoints over the next seconds: name them and report them
        for (int i = 0; i < 60 && _port != null; i++)
        {
            Thread.Sleep(1000);
            try
            {
                EndpointNames.Apply(Cables);
                var found = EndpointNames.FindEndpoints(Cables).ToDictionary(kv => kv.Key, kv => kv.Value.ID);
                if (found.Count == Cables.Count)
                {
                    SetEndpoints(found);
                    return;
                }
            }
            catch (Exception ex)
            {
                _log($"endpoint naming: {ex.Message}");
            }
        }
        _log("the device's endpoints did not all appear");
    }

    void SetEndpoints(Dictionary<int, string> ids)
    {
        lock (_lock)
        {
            if (ids.Count == _endpointIds.Count && !ids.Except(_endpointIds).Any())
                return;
            _endpointIds = ids;
            IsReady = ids.Count == Cables.Count;
        }
        EndpointsChanged?.Invoke();
    }

    static string RunUsbip(string usbip, string arguments, int timeoutMs)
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
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return "timed out";
            }
            return stdout.Result + stderr.Result;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
}
