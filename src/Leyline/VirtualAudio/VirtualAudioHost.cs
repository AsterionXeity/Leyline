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
public sealed class VirtualAudioHost : ICableHost
{
    readonly UsbAudioDevice _device;
    readonly UsbIpServer _server;
    readonly Action<string> _log;
    readonly DeviceSwitches _switches;
    readonly object _lock = new();
    Dictionary<int, string> _endpointIds = new();   // active endpoints
    Dictionary<int, string> _offIds = new();        // endpoints turned off (present, hidden from apps)
    int? _port;
    bool _started;

    public IReadOnlyList<VirtualCable> Cables => _device.Cables;

    /// <summary>usbip-win2 has attached the device and Windows created an endpoint for every cable that is turned on.</summary>
    public bool IsReady { get; private set; }

    /// <summary>Who runs this host, in words (Leyline itself, or the Leyline Audio service).</summary>
    public string Runner { get; }

    /// <summary>The usbip port the card is attached on, or null.</summary>
    public int? UsbipPort => _port;

    /// <summary>Raised (on a worker thread) when the cables' Windows endpoints appear or go away.</summary>
    public event Action? EndpointsChanged;

    /// <summary>What the host is doing now, in words (for the status popup).</summary>
    public string Stage { get; private set; } = "Not started";

    /// <summary>True while it is still working on something (starting, waiting for Windows).</summary>
    public bool IsBusy { get; private set; }

    /// <summary>When the current stage began.</summary>
    public DateTime StageSince { get; private set; } = DateTime.Now;

    readonly List<(DateTime At, string Text)> _recent = new();

    /// <summary>The latest things the host logged, oldest first.</summary>
    public IReadOnlyList<(DateTime At, string Text)> Recent
    {
        get { lock (_recent) return _recent.ToList(); }
    }

    void SetStage(string stage, bool busy)
    {
        Stage = stage;
        IsBusy = busy;
        StageSince = DateTime.Now;
    }

    public VirtualAudioHost(IReadOnlyList<VirtualCable> cables, DeviceSwitches switches, Action<string>? log = null, string runner = "Leyline")
    {
        _switches = switches;
        Runner = runner;
        var write = log ?? (_ => { });
        _log = message =>
        {
            lock (_recent)
            {
                _recent.Add((DateTime.Now, message));
                if (_recent.Count > 30)
                    _recent.RemoveAt(0);
            }
            write(message);
        };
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
        SetStage("Starting Leyline's sound card", busy: true);
        try
        {
            _server.Start();
        }
        catch (Exception ex)
        {
            _log($"USB/IP server failed to start: {ex.Message}");
            SetStage($"Leyline's sound card couldn't start: {ex.Message}", busy: false);
            lock (_lock) _started = false;
            return;
        }
        Task.Run(Attach);
        _underrunWatch = new Timer(_ => LogUnderruns(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    Timer? _underrunWatch;
    long[]? _underrunsSeen;
    int _driftTicks;

    // A cable that ran out of audio plays a gap (a click or crack): note which, and how often
    void LogUnderruns()
    {
        var now = Cables.Select(c => c.Underruns).ToArray();
        var before = _underrunsSeen;
        _underrunsSeen = now;
        if (before == null)
            return;
        var grew = Cables.Select((c, i) => (c.Name, Delta: now[i] - before[i])).Where(x => x.Delta > 0).ToList();
        if (grew.Count > 0)
            _log("gaps in the last 5 s: " + string.Join(", ", grew.Select(x => $"{x.Name} {x.Delta} (now {Cables.First(c => c.Name == x.Name).LagMs} ms)")));
        // Every minute: how much each cable had to stretch or squeeze to stay in step (clock drift)
        if (++_driftTicks % 12 == 0)
            _log("in step: " + string.Join(", ", Cables.Select(c => $"{c.Name} +{c.Stretched}/-{c.Squeezed}")));
    }

    /// <summary>Detaches the device (Windows then sees it unplugged) and stops the server.</summary>
    public void Stop()
    {
        string? usbip = FindUsbip();
        if (usbip != null && _port is int port)
            RunUsbip(usbip, $"detach -p {port}", 5000);
        _port = null;
        _underrunWatch?.Dispose();
        _underrunWatch = null;
        _server.Stop();
        SetEndpoints(new(), new());
        SetStage("Leyline's sound card is unplugged", busy: false);
        lock (_lock) _started = false;   // so Start plugs it in again (Reconnect)
    }

    /// <summary>Unplugs the sound card and plugs it in again.</summary>
    public void Reconnect()
    {
        Stop();
        Start();
    }

    /// <summary>Leyline hosts the card itself: unplug it, since nothing would feed it after Leyline exits.</summary>
    public void Close() => Stop();

    public bool IsEnabled(int cableIndex) => _switches.IsEnabled(Cables[cableIndex].Name);

    public CableState GetState(int cableIndex)
    {
        if (!IsEnabled(cableIndex)) return CableState.Off;
        lock (_lock)
        {
            if (_endpointIds.ContainsKey(cableIndex)) return CableState.Ready;
            if (_switching.Contains(cableIndex) || _offIds.ContainsKey(cableIndex)) return CableState.Waiting;   // being turned on
        }
        return IsBusy ? CableState.Waiting : CableState.Missing;
    }

    /// <summary>
    /// Turns one device on or off in Windows (the card stays plugged in) and remembers the choice. Returns at once:
    /// Windows takes about 20 s to show or hide an endpoint of this device, so that happens in the background.
    /// </summary>
    public void SetEnabled(int cableIndex, bool enabled)
    {
        _switches.SetEnabled(Cables[cableIndex].Name, enabled);
        lock (_lock) _refused.Remove(cableIndex);   // a new choice: try Windows again
        _log($"{Cables[cableIndex].Name}: turning {(enabled ? "on" : "off")}");
        EndpointsChanged?.Invoke();
        ApplySwitches();
    }

    // Cables whose endpoint is being shown or hidden right now
    readonly HashSet<int> _switching = new();
    // Cables whose last change Windows refused: not retried on every scan, only when switched again
    readonly HashSet<int> _refused = new();
    readonly object _switchLock = new();
    bool _switchRunning, _switchAgain;

    /// <summary>
    /// Makes every endpoint that is there match its switch, one at a time on a worker of its own: each change takes
    /// Windows seconds, and nothing (commands, plugging in, naming) may wait for it.
    /// </summary>
    void ApplySwitches()
    {
        lock (_switchLock)
        {
            if (_switchRunning) { _switchAgain = true; return; }
            _switchRunning = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                for (int i = 0; i < Cables.Count; i++)
                {
                    bool wanted = IsEnabled(i);
                    string? id;
                    bool active;
                    lock (_lock)
                    {
                        active = _endpointIds.TryGetValue(i, out var a);
                        id = a ?? (_offIds.TryGetValue(i, out var o) ? o : null);
                        if (id == null || active == wanted || _refused.Contains(i)) continue;
                        _switching.Add(i);
                    }
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    bool ok = EndpointNames.SetVisible(id, wanted);
                    _log($"{Cables[i].Name}: turned {(wanted ? "on" : "off")} in Windows{(ok ? "" : " - Windows refused")} ({clock.ElapsedMilliseconds / 1000.0:0.0} s)");
                    lock (_lock)
                    {
                        _switching.Remove(i);
                        if (!ok) _refused.Add(i);
                    }
                    if (_port != null) Rescan();
                }
                lock (_switchLock)
                {
                    if (!_switchAgain) { _switchRunning = false; return; }
                    _switchAgain = false;
                }
            }
        });
    }

    // Read the endpoints again (after one was turned on or off)
    void Rescan()
    {
        try
        {
            var (active, off) = Scan();
            SetEndpoints(active, off);
        }
        catch (Exception ex)
        {
            _log($"endpoint scan: {ex.Message}");
        }
    }

    /// <summary>
    /// The card's endpoints, active and turned off, as Windows has them now (<see cref="ApplySwitches"/> makes them
    /// match the switches). A turned-off endpoint whose topology Windows won't read is recognized by the ID it had before.
    /// </summary>
    (Dictionary<int, string> Active, Dictionary<int, string> Off) Scan()
    {
        var active = new Dictionary<int, string>();
        var off = new Dictionary<int, string>();
        var devices = EndpointNames.FindEndpoints(Cables, includeDisabled: true);
        var known = Enumerable.Range(0, Cables.Count)
            .Select(i => (i, Id: _switches.KnownEndpointId(Cables[i].Name)))
            .Where(x => x.Id != null && !devices.ContainsKey(x.i))
            .ToList();
        if (known.Count > 0)
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var (i, id) in known)
            {
                try
                {
                    var device = enumerator.GetDevice(id);
                    if (device.State == NAudio.CoreAudioApi.DeviceState.Disabled)
                        devices[i] = device;
                }
                catch { }
            }
        }
        foreach (var (i, device) in devices)
        {
            string name = Cables[i].Name;
            bool isActive = device.State == NAudio.CoreAudioApi.DeviceState.Active;
            if (isActive)
                _switches.RememberEndpoint(name, device.ID);
            (isActive ? active : off)[i] = device.ID;
        }
        return (active, off);
    }

    /// <summary>Windows endpoint ID of a cable, or null while the device is not attached (or is turned off).</summary>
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
            SetStage("usbip-win2 isn't installed, so Leyline's devices can't start", busy: false);
            return;
        }
        SetStage("Plugging in Leyline's sound card", busy: true);

        // A device left attached by a Leyline that did not exit cleanly points at a dead connection: detach it first
        string ports = RunUsbip(usbip, "port", 5000);
        foreach (Match m in Regex.Matches(ports, @"Port (\d+):[^\n]*\n[^\n]*\(1209:5401\)", RegexOptions.IgnoreCase))
            RunUsbip(usbip, $"detach -p {int.Parse(m.Groups[1].Value)}", 5000);

        string result = RunUsbip(usbip, $"attach -r 127.0.0.1 -b {UsbIpServer.BusId}", 15000);
        var attached = Regex.Match(result, @"attached to port (\d+)", RegexOptions.IgnoreCase);
        if (!attached.Success)
        {
            _log($"usbip attach failed: {result.Trim()}");
            SetStage("Windows didn't take Leyline's sound card. Try Reconnect.", busy: false);
            return;
        }
        _port = int.Parse(attached.Groups[1].Value);
        _log($"attached on usbip port {_port}");

        // Windows installs the device and creates its endpoints over the next seconds: name them and report them
        var found = new Dictionary<int, string>();   // every endpoint there, turned on or off
        int onlySystemMissingSince = -1;
        for (int i = 0; i < 60 && _port != null; i++)
        {
            SetStage($"Windows is setting up the devices ({found.Count} of {Cables.Count} ready)", busy: true);
            Thread.Sleep(1000);
            try
            {
                EndpointNames.Apply(Cables);
                var (active, off) = Scan();
                found = active.Concat(off).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (found.Count == Cables.Count)
                {
                    SetEndpoints(active, off);
                    SetStage("All devices are ready", busy: false);
                    _autoReconnects = 0;
                    return;
                }
                // Use the ones that are there already, as they come: channels and apps on them start right away
                // (one missing device shouldn't hold up the rest)
                if (found.Count > 0)
                    SetEndpoints(active, off);
                // Only System is missing a few seconds after the rest came: it won't come this time, reconnect now
                if (found.Count == Cables.Count - 1 && !found.ContainsKey(0))
                {
                    if (onlySystemMissingSince < 0)
                        onlySystemMissingSince = i;
                    else if (i - onlySystemMissingSince >= 5)
                        break;
                }
                else
                    onlySystemMissingSince = -1;
            }
            catch (Exception ex)
            {
                _log($"endpoint naming: {ex.Message}");
            }
        }
        var missing = Cables.Where((_, index) => !found.ContainsKey(index)).Select(c => c.Name);
        _log($"the device's endpoints did not all appear (missing: {string.Join(", ", missing)})");
        if (found.Count > 0)
            Rescan();
        SetStage(found.Count > 0
            ? $"Windows set up {found.Count} of {Cables.Count} devices. Missing: {string.Join(", ", missing)}"
            : "Windows didn't set up any of Leyline's devices. Try Reconnect.", busy: false);

        // System carries everything without a channel of its own (Desktop): without it most sound bypasses
        // Leyline. Windows usually creates it on a second try, so plug the sound card in again by itself (twice at most).
        if (!found.ContainsKey(0) && _autoReconnects < 2 && _port != null)
        {
            _autoReconnects++;
            _log($"{Cables[0].Name} is missing: reconnecting by itself (try {_autoReconnects} of 2)");
            SetStage($"{Cables[0].Name} didn't appear: reconnecting (try {_autoReconnects} of 2)", busy: true);
            Task.Run(() =>
            {
                Stop();
                Start();
            });
        }
    }

    int _autoReconnects;

    /// <summary>Turned-on cables whose Windows device hasn't appeared (none when all are up, all when not attached).</summary>
    public IReadOnlyList<VirtualCable> MissingCables
    {
        get
        {
            lock (_lock)
                return Cables.Where((_, index) => !_endpointIds.ContainsKey(index) && !_offIds.ContainsKey(index) && IsEnabled(index)).ToList();
        }
    }

    void SetEndpoints(Dictionary<int, string> active, Dictionary<int, string> off)
    {
        bool same;
        lock (_lock)
        {
            same = active.Count == _endpointIds.Count && !active.Except(_endpointIds).Any() &&
                        off.Count == _offIds.Count && !off.Except(_offIds).Any();
            _endpointIds = active;
            _offIds = off;
            IsReady = Enumerable.Range(0, Cables.Count).All(i => active.ContainsKey(i) || !IsEnabled(i));
        }
        // Endpoints that came (or came back) on or off differently from their switches
        ApplySwitches();
        if (!same)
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
