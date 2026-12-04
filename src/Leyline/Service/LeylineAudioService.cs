using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Leyline.Services;
using Leyline.VirtualAudio;
using Microsoft.Win32;

namespace Leyline.Service;

/// <summary>
/// The Leyline Audio service: <c>Leyline.exe --service</c>, run by Windows as LocalService. It keeps Leyline's
/// virtual sound card plugged in whether or not the Leyline window runs: it serves the USB/IP device, attaches it
/// with usbip-win2, names and turns the endpoints on and off, and shares the cables' audio rings with the app
/// (<see cref="CableSection"/>). The app controls it over the pipe <see cref="PipeName"/> (<see cref="PipeMessage"/>).
/// <c>Leyline.exe --service-console</c> runs the same thing in a console window, for debugging.
/// </summary>
public sealed class LeylineAudioService
{
    public const string ServiceName = "LeylineAudio";
    public const string PipeName = "Leyline.Audio";

    /// <summary>The service is registered with Windows (the installer creates it).</summary>
    public static bool IsInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>%ProgramData%\Leyline: the service's log and device switches (LocalService has no user profile to share).</summary>
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Leyline");

    public static string LogPath => Path.Combine(DataFolder, "service.log");

    readonly bool _console;
    readonly object _logLock = new();
    readonly object _opsLock = new();
    readonly CancellationTokenSource _stop = new();
    CableSection? _section;
    VirtualAudioHost? _host;
    Timer? _beat;
    bool? _usbipInstalled;
    DateTime _usbipCheckedAt;

    LeylineAudioService(bool console) => _console = console;

    // ---- Entry points ----------------------------------------------------------------------------------------------

    /// <summary>Started by Windows' service control manager.</summary>
    public static int RunAsService()
    {
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY { Name = ServiceName, Proc = Marshal.GetFunctionPointerForDelegate(_serviceMain) },
            default,
        };
        if (!StartServiceCtrlDispatcherW(table))
        {
            // Not started by the service control manager (someone ran --service by hand)
            Console.Error.WriteLine("Leyline Audio runs as a Windows service. Use --service-console to run it here.");
            return 1;
        }
        return 0;
    }

    /// <summary>In a console window until Enter or Ctrl+C, for debugging.</summary>
    public static int RunInConsole()
    {
        AllocConsole();
        var service = new LeylineAudioService(console: true);
        service.Start();
        Console.WriteLine("Leyline Audio is running. Press Enter to unplug and stop.");
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; service._stop.Cancel(); };
        Task.Run(() => { Console.ReadLine(); service._stop.Cancel(); });
        service._stop.Token.WaitHandle.WaitOne();
        service.Stop(unplug: true);
        return 0;
    }

    // ---- Install and remove (the installer runs these elevated) --------------------------------------------------

    /// <summary>
    /// <c>Leyline.exe --install-service</c>: registers the service for this Leyline.exe (or updates it), as
    /// LocalService, started with Windows, restarted after a crash, and starts it. Needs administrator rights.
    /// </summary>
    public static int Install()
    {
        string exe = Environment.ProcessPath!;
        var log = new LeylineAudioService(console: false);
        PrepareDataFolder(log.Log);
        bool exists = IsInstalled();
        if (exists)
            Sc(log.Log, "net.exe", $"stop {ServiceName}");
        string binPath = $"binPath= \"\\\"{exe}\\\" --service\"";
        const string account = @"obj= ""NT AUTHORITY\LocalService""";
        int code = exists
            ? Sc(log.Log, "sc.exe", $"config {ServiceName} {binPath} start= auto {account} password= \"\" depend= AudioSrv DisplayName= \"Leyline Audio\"")
            : Sc(log.Log, "sc.exe", $"create {ServiceName} {binPath} start= auto {account} depend= AudioSrv DisplayName= \"Leyline Audio\"");
        if (code != 0)
            return code;
        Sc(log.Log, "sc.exe", $"description {ServiceName} \"Keeps Leyline's virtual sound card and its audio devices plugged in, also while Leyline is closed.\"");
        Sc(log.Log, "sc.exe", $"failure {ServiceName} reset= 86400 actions= restart/2000/restart/2000/restart/60000");
        Sc(log.Log, "sc.exe", $"sidtype {ServiceName} unrestricted");
        return Sc(log.Log, "sc.exe", $"start {ServiceName}") is 0 or 1056 ? 0 : 1;   // 1056: already running
    }

    /// <summary><c>Leyline.exe --uninstall-service</c>: stops the service (unplugging the card) and removes it.</summary>
    public static int Uninstall()
    {
        var log = new LeylineAudioService(console: false);
        if (!IsInstalled())
            return 0;
        Sc(log.Log, "net.exe", $"stop {ServiceName}");
        return Sc(log.Log, "sc.exe", $"delete {ServiceName}");
    }

    // %ProgramData%\Leyline: the service (LocalService, one of Users) writes its log and switches there
    static void PrepareDataFolder(Action<string> log)
    {
        try
        {
            var dir = Directory.CreateDirectory(DataFolder);
            var acl = dir.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(acl);
        }
        catch (Exception ex)
        {
            log($"data folder: {ex.Message}");
        }
    }

    static int Sc(Action<string> log, string tool, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            int code = p.HasExited ? p.ExitCode : -1;
            log($"{tool} {arguments}: {code} {output.Trim().Replace(Environment.NewLine, " ")}");
            return code;
        }
        catch (Exception ex)
        {
            log($"{tool} {arguments}: {ex.Message}");
            return -1;
        }
    }

    // ---- Service control manager shim ------------------------------------------------------------------------------

    static readonly ServiceMainProc _serviceMain = ServiceMain;
    static readonly HandlerProc _handler = Handler;
    static IntPtr _statusHandle;
    static LeylineAudioService? _instance;
    static volatile bool _shuttingDown;

    static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, _handler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;
        Report(SERVICE_START_PENDING, waitHintMs: 10000);
        var service = _instance = new LeylineAudioService(console: false);
        try
        {
            service.Start();
        }
        catch (Exception ex)
        {
            service.Log($"service failed to start: {ex}");
            Report(SERVICE_STOPPED, exitCode: 1064);   // ERROR_EXCEPTION_IN_SERVICE
            return;
        }
        Report(SERVICE_RUNNING);
        service._stop.Token.WaitHandle.WaitOne();
        Report(SERVICE_STOP_PENDING, waitHintMs: 20000);
        // On shutdown Windows goes away anyway: don't spend seconds unplugging
        service.Stop(unplug: !_shuttingDown);
        Report(SERVICE_STOPPED);
    }

    static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                _shuttingDown = control == SERVICE_CONTROL_SHUTDOWN;
                Report(SERVICE_STOP_PENDING, waitHintMs: 20000);
                _instance?._stop.Cancel();
                return 0;
            case SERVICE_CONTROL_INTERROGATE:
                return 0;
            default:
                return 120;   // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    static int _checkPoint;

    static void Report(int state, int waitHintMs = 0, int exitCode = 0)
    {
        var status = new SERVICE_STATUS
        {
            ServiceType = SERVICE_WIN32_OWN_PROCESS,
            CurrentState = state,
            ControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0,
            Win32ExitCode = exitCode,
            CheckPoint = state is SERVICE_RUNNING or SERVICE_STOPPED ? 0 : ++_checkPoint,
            WaitHint = waitHintMs,
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    // ---- The work --------------------------------------------------------------------------------------------------

    void Start()
    {
        Log($"Leyline Audio service {Version} starting ({(_console ? "console" : "service")}, {WindowsIdentity.GetCurrent().Name})");
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; }
        catch (Exception ex) { Log($"high priority refused: {ex.Message}"); }
        UsbIpServer.ProAudioThreads = true;

        var cables = LeylineCableService.Cables
            .Select(c => new VirtualCable(c.DisplayName, c.IsMixOutput ? CableDirection.Capture : CableDirection.Render))
            .ToList();
        _section = CableSection.Create(cables.Count, Log);
        unsafe
        {
            for (int i = 0; i < cables.Count; i++)
                cables[i].Bind(_section.Cable(i));
        }
        _beat = new Timer(_ => _section.ServiceHeartbeat = Environment.TickCount64, null, 0, 1000);

        _host = new VirtualAudioHost(cables, new DeviceSwitches(Path.Combine(DataFolder, "devices.json")), Log, "the Leyline Audio service");
        _ = Task.Run(AcceptLoop);
        _host.Start();
    }

    void Stop(bool unplug)
    {
        _stop.Cancel();
        lock (_opsLock)
        {
            if (unplug)
                _host?.Stop();
        }
        _beat?.Dispose();
        Log(unplug ? "Leyline Audio service stopped (sound card unplugged)" : "Leyline Audio service stopped (Windows is shutting down)");
    }

    static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

    ServiceStatus Snapshot()
    {
        var host = _host!;
        if (_usbipInstalled == null || DateTime.Now - _usbipCheckedAt > TimeSpan.FromSeconds(10))
        {
            _usbipInstalled = VirtualAudioHost.FindUsbip() != null;
            _usbipCheckedAt = DateTime.Now;
        }
        return new ServiceStatus
        {
            Stage = host.Stage,
            Busy = host.IsBusy,
            StageSince = host.StageSince,
            Ready = host.IsReady,
            Attached = host.UsbipPort != null,
            UsbipPort = host.UsbipPort,
            UsbipInstalled = _usbipInstalled == true,
            AppConnected = _section?.AppAlive == true,
            Version = Version,
            Cables = host.Cables.Select((c, i) => new CableStatus
            {
                Name = c.Name,
                Direction = c.Direction,
                Enabled = host.IsEnabled(i),
                EndpointId = host.EndpointId(i),
                State = host.GetState(i),
                Underruns = c.Underruns,
                LagMs = c.LagMs,
            }).ToList(),
            Recent = host.Recent.Select(r => new LogLine { At = r.At, Text = r.Text }).ToList(),
        };
    }

    // Commands that change the sound card run one at a time, off the pipe's thread (usbip takes seconds)
    void Run(Action action) => Task.Run(() =>
    {
        lock (_opsLock)
        {
            if (_stop.IsCancellationRequested) return;
            try { action(); }
            catch (Exception ex) { Log($"command failed: {ex.Message}"); }
        }
    });

    // ---- Control pipe ----------------------------------------------------------------------------------------------

    static PipeSecurity PipeAccess()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        // The logged-in user, who runs Leyline (network logons are not INTERACTIVE, and .NET refuses remote clients)
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    // Room for several status lines each way, so neither side waits on the other to read
    const int PipeBufferBytes = 64 * 1024;

    async Task AcceptLoop()
    {
        var security = PipeAccess();
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, PipeBufferBytes, PipeBufferBytes, security);
            }
            catch (Exception ex)
            {
                Log($"control pipe: {ex.Message}");
                try { await Task.Delay(2000, _stop.Token); } catch { return; }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
            }
            catch (Exception ex)
            {
                pipe.Dispose();
                if (_stop.IsCancellationRequested)
                    return;
                // A client that left before it was accepted: keep serving the others
                Log($"control pipe: {ex.Message}");
                continue;
            }
            _ = Task.Run(() => Serve(pipe));
        }
    }

    async Task Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            var reader = new StreamReader(pipe, new UTF8Encoding(false));
            var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            var sendLock = new SemaphoreSlim(1, 1);
            using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);

            async Task Send(PipeMessage message)
            {
                await sendLock.WaitAsync();
                try { await writer.WriteLineAsync(message.ToLine()); }
                finally { sendLock.Release(); }
            }

            try
            {
                while (!done.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(done.Token);
                    if (line == null)
                        break;
                    PipeMessage? request;
                    try { request = PipeMessage.FromLine(line); }
                    catch { request = null; }
                    if (request?.Cmd == null)
                    {
                        await Send(new PipeMessage { Error = "not a command" });
                        continue;
                    }
                    var reply = new PipeMessage { Id = request.Id, Cmd = request.Cmd, Ok = true };
                    var host = _host!;
                    switch (request.Cmd)
                    {
                        case "status":
                            reply.Status = Snapshot();
                            break;
                        case "subscribe":
                            reply.Status = Snapshot();
                            _ = Task.Run(() => Push(Send, done.Token));
                            break;
                        case "plug":
                            Run(() =>
                            {
                                if (host.UsbipPort == null && !host.IsBusy)
                                    host.Reconnect();
                            });
                            break;
                        case "unplug":
                            Log("unplug (asked by the app)");
                            Run(host.Stop);
                            break;
                        case "reconnect":
                            Log("reconnect (asked by the app)");
                            Run(host.Reconnect);
                            break;
                        case "setEnabled" when request.Cable >= 0 && request.Cable < host.Cables.Count:
                            int cable = request.Cable;
                            bool enabled = request.Enabled;
                            Run(() => host.SetEnabled(cable, enabled));
                            break;
                        default:
                            reply.Ok = false;
                            reply.Error = $"unknown command {request.Cmd}";
                            break;
                    }
                    // Not awaited: keep reading the client's next command even while it isn't reading our reply yet
                    _ = Send(reply);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The app went away
            }
            finally
            {
                done.Cancel();
            }
        }
    }

    // A subscriber gets the status whenever it changes
    async Task Push(Func<PipeMessage, Task> send, CancellationToken token)
    {
        string? last = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token);
                var status = Snapshot();
                string json = System.Text.Json.JsonSerializer.Serialize(status, PipeMessage.Json);
                if (json == last)
                    continue;
                last = json;
                await send(new PipeMessage { Cmd = "status", Ok = true, Status = status });
            }
        }
        catch
        {
            // The pipe closed
        }
    }

    // ---- Log -------------------------------------------------------------------------------------------------------

    void Log(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}";
        if (_console)
            Console.WriteLine(line);
        lock (_logLock)
        {
            try
            {
                Directory.CreateDirectory(DataFolder);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Move(LogPath, LogPath + ".old", overwrite: true);
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch { }
        }
    }

    // ---- Win32 -----------------------------------------------------------------------------------------------------

    const int SERVICE_WIN32_OWN_PROCESS = 0x10;
    const int SERVICE_STOPPED = 1, SERVICE_START_PENDING = 2, SERVICE_STOP_PENDING = 3, SERVICE_RUNNING = 4;
    const int SERVICE_ACCEPT_STOP = 1, SERVICE_ACCEPT_SHUTDOWN = 4;
    const int SERVICE_CONTROL_STOP = 1, SERVICE_CONTROL_INTERROGATE = 4, SERVICE_CONTROL_SHUTDOWN = 5;

    delegate void ServiceMainProc(int argc, IntPtr argv);
    delegate int HandlerProc(int control, int eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_TABLE_ENTRY
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        public IntPtr Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRY[] table);

    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerProc handler, IntPtr context);

    [DllImport("advapi32", SetLastError = true)]
    static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

    [DllImport("kernel32")] static extern bool AllocConsole();
}
