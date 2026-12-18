using System.IO.Pipes;
using System.Text;
using Leyline.VirtualAudio;

namespace Leyline.Service;

/// <summary>
/// Leyline's sound card as run by the Leyline Audio service: the app joins the service's shared cable rings (so its
/// channels read and its mixes write the same audio Windows sees) and controls the card over the service's pipe.
/// Closing Leyline only disconnects; the card stays plugged in. Reconnects to the service by itself.
/// </summary>
public sealed class ServiceCableHost : ICableHost
{
    readonly List<VirtualCable> _cables;
    readonly Action<string> _log;
    readonly object _sendLock = new();
    readonly Thread _thread;
    readonly System.Collections.Concurrent.BlockingCollection<PipeMessage> _outbox = new();
    readonly Timer _beat;
    readonly Dictionary<int, (bool Enabled, DateTime Until)> _pendingSwitches = new();
    CableSection? _section;
    StreamWriter? _writer;
    NamedPipeClientStream? _pipe;
    volatile ServiceStatus? _status;
    volatile bool _closed;
    DateTime _disconnectedSince = DateTime.Now;
    string _lastEndpoints = "";
    int _nextId;
    bool _everConnected;
    bool _loggedWaiting;

    public ServiceCableHost(IReadOnlyList<VirtualCable> cables, Action<string> log)
    {
        _cables = cables.ToList();
        _log = log;
        // Tells the service a consumer is reading the playback cables
        _beat = new Timer(_ => { if (_section is { } s) s.AppHeartbeat = Environment.TickCount64; }, null, 0, 1000);
        _thread = new Thread(Run) { IsBackground = true, Name = "leyline-service-client" };
        _thread.Start();
        new Thread(WriteLoop) { IsBackground = true, Name = "leyline-service-client-send" }.Start();
    }

    public IReadOnlyList<VirtualCable> Cables => _cables;

    public string Runner => "the Leyline Audio service";

    public bool IsReady => _status?.Ready == true;

    public string Stage => _status?.Stage ?? (!WaitingLong
        ? "Connecting to the Leyline Audio service"
        : LeylineAudioService.QueryState() switch
        {
            ServiceRunState.Stopped => "The Leyline Audio service isn't running",
            ServiceRunState.Starting => "The Leyline Audio service is starting",
            ServiceRunState.Stopping => "The Leyline Audio service is stopping",
            ServiceRunState.Running => "The Leyline Audio service is running but not answering",
            ServiceRunState.NotInstalled => "The Leyline Audio service isn't installed. Reinstall Leyline to put it back.",
            _ => "The Leyline Audio service isn't running",
        });

    public bool IsBusy => _status?.Busy ?? !WaitingLong;

    public DateTime StageSince => _status?.StageSince ?? _disconnectedSince;

    bool WaitingLong => DateTime.Now - _disconnectedSince > TimeSpan.FromSeconds(15);

    /// <summary>
    /// Not connected for a while: the service is stopped, stuck or missing. The window offers to start or restart
    /// it (<see cref="LeylineAudioService.StartElevated"/>).
    /// </summary>
    public bool IsOutOfReach => _status == null && WaitingLong;

    /// <summary>The service's own version, or null while not connected.</summary>
    public string? ServiceVersion => _status?.Version;

    public bool IsConnected => _status != null;

    public IReadOnlyList<(DateTime At, string Text)> Recent =>
        _status?.Recent.Select(r => (r.At, r.Text)).ToList() ?? [];

    public IReadOnlyList<VirtualCable> MissingCables
    {
        get
        {
            var status = _status;
            if (status == null)
                return _cables.ToList();
            return _cables.Where((_, i) => i < status.Cables.Count && status.Cables[i].EndpointId == null && IsEnabled(i)).ToList();
        }
    }

    public event Action? EndpointsChanged;

    public string? EndpointId(int cableIndex)
    {
        var status = _status;
        return status != null && cableIndex < status.Cables.Count ? status.Cables[cableIndex].EndpointId : null;
    }

    public bool IsEnabled(int cableIndex)
    {
        lock (_pendingSwitches)
            if (_pendingSwitches.TryGetValue(cableIndex, out var p) && p.Until > DateTime.Now)
                return p.Enabled;
        var status = _status;
        return status == null || cableIndex >= status.Cables.Count || status.Cables[cableIndex].Enabled;
    }

    public CableState GetState(int cableIndex)
    {
        if (!IsEnabled(cableIndex)) return CableState.Off;
        var status = _status;
        if (status == null || cableIndex >= status.Cables.Count)
            return IsBusy ? CableState.Waiting : CableState.Missing;
        var state = status.Cables[cableIndex].State;
        // Just turned back on: Windows is bringing it back
        return state == CableState.Off ? CableState.Waiting : state;
    }

    public void SetEnabled(int cableIndex, bool enabled)
    {
        lock (_pendingSwitches)
            _pendingSwitches[cableIndex] = (enabled, DateTime.Now.AddSeconds(3));
        Send(new PipeMessage { Cmd = "setEnabled", Cable = cableIndex, Enabled = enabled });
    }

    public void Start() => Send(new PipeMessage { Cmd = "plug" });

    public void Stop() => Send(new PipeMessage { Cmd = "unplug" });

    public void Reconnect() => Send(new PipeMessage { Cmd = "reconnect" });

    public void Close()
    {
        _closed = true;
        _outbox.CompleteAdding();
        _beat.Dispose();
        if (_section is { } s)
            s.AppHeartbeat = 0;   // the service sees at once that nobody reads the playback cables
        try { _pipe?.Dispose(); } catch { }
    }

    // Commands go out on a thread of their own, in order: the caller (often the UI thread) never waits on the pipe,
    // and the reader thread never waits on a write
    void Send(PipeMessage message)
    {
        message.Id = Interlocked.Increment(ref _nextId);
        try { _outbox.Add(message); }
        catch (InvalidOperationException) { }   // closed
    }

    void WriteLoop()
    {
        foreach (var message in _outbox.GetConsumingEnumerable())
        {
            lock (_sendLock)
            {
                if (_writer == null)
                {
                    _log($"Leyline Audio service: not connected, \"{message.Cmd}\" not sent");
                    continue;
                }
                try { _writer.WriteLine(message.ToLine()); }
                catch (Exception ex) { _log($"Leyline Audio service: \"{message.Cmd}\" not sent ({ex.Message})"); }
            }
        }
    }

    void Run()
    {
        while (!_closed)
        {
            try
            {
                // Overlapped, so a write isn't held up behind the read that is always waiting on this pipe
                using var pipe = new NamedPipeClientStream(".", LeylineAudioService.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(2000);
                _pipe = pipe;
                JoinCables();
                var reader = new StreamReader(pipe, new UTF8Encoding(false));
                lock (_sendLock)
                    _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                _log(_everConnected ? "Leyline Audio service: connected again" : "Leyline Audio service: connected");
                _everConnected = true;
                _loggedWaiting = false;
                Send(new PipeMessage { Cmd = "subscribe" });
                // Leyline asks for its card at startup, usually before this connection: ask again (nothing happens
                // when the card is in or on its way)
                Send(new PipeMessage { Cmd = "plug" });
                while (!_closed && reader.ReadLine() is { } line)
                {
                    var message = PipeMessage.FromLine(line);
                    if (message?.Status is { } status)
                        Apply(status);
                    else if (message is { Ok: false, Error: { } error })
                        _log($"Leyline Audio service refused \"{message.Cmd}\": {error}");
                }
            }
            catch (TimeoutException)
            {
                if (!_loggedWaiting)
                    _log("Leyline Audio service: waiting for it to start");
                _loggedWaiting = true;
            }
            catch (Exception ex) when (!_closed)
            {
                _log($"Leyline Audio service: connection lost ({ex.Message})");
            }
            catch
            {
                // Closing
            }

            bool hadStatus = _status != null;
            lock (_sendLock)
                _writer = null;
            _pipe = null;
            if (_closed)
                return;
            if (hadStatus)
            {
                _status = null;
                _disconnectedSince = DateTime.Now;
                RaiseIfEndpointsChanged();
            }
            Thread.Sleep(1000);
        }
    }

    // Move the cables onto the service's shared memory (once: the app keeps it open, so it outlives service restarts)
    unsafe void JoinCables()
    {
        if (_section != null)
            return;
        var section = CableSection.TryOpen(_cables.Count);
        if (section == null)
        {
            _log("Leyline Audio service: its shared cables can't be opened (versions differ?) - no audio through Leyline's devices");
            return;
        }
        for (int i = 0; i < _cables.Count; i++)
            _cables[i].Bind(section.Cable(i));
        section.AppHeartbeat = Environment.TickCount64;
        _section = section;
        _log($"Leyline Audio service: joined the shared cables ({section.Name})");
    }

    void Apply(ServiceStatus status)
    {
        _status = status;
        lock (_pendingSwitches)
            foreach (var (i, pending) in _pendingSwitches.ToList())
                if (pending.Until <= DateTime.Now || (i < status.Cables.Count && status.Cables[i].Enabled == pending.Enabled))
                    _pendingSwitches.Remove(i);
        RaiseIfEndpointsChanged();
    }

    void RaiseIfEndpointsChanged()
    {
        var status = _status;
        string now = status == null ? "" : string.Join("|", status.Cables.Select(c => $"{c.EndpointId}/{c.Enabled}"));
        if (now == _lastEndpoints)
            return;
        _lastEndpoints = now;
        EndpointsChanged?.Invoke();
    }
}
