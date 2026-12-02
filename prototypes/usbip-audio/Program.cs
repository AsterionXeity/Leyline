// Leyline USB/IP audio prototype: a virtual USB Audio Class 2.0 sound card served over USB/IP on 127.0.0.1:3240.
// Windows attaches it with usbip-win2 ("usbip attach -r 127.0.0.1 -b 1-1") and plays it with its own USB audio driver.
// One cable: what Windows plays to the playback device comes back out of the recording device (a cable hop),
// so the latency/dropout probe can measure it like the kernel driver's cables.
//
// Usage: UsbipAudio [playback-name] [recording-name] [lag-ms]

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

string playName = args.Length > 0 ? args[0] : "ProtoCable";
string recName = args.Length > 1 ? args[1] : "ProtoCable";
int lagMs = args.Length > 2 ? int.Parse(args[2]) : 10;
int trimSafetyMs = args.Length > 3 ? int.Parse(args[3]) : -1;   // < 0: no trimming

var device = new AudioDevice(playName, recName, lagMs, trimSafetyMs);
var listener = new TcpListener(IPAddress.Loopback, 3240);
listener.Start();
Log($"USB/IP server on 127.0.0.1:3240 - attach with: usbip attach -r 127.0.0.1 -b {AudioDevice.BusId}");

while (true)
{
    var client = listener.AcceptTcpClient();
    client.NoDelay = true;
    Log("client connected");
    _ = Task.Run(() =>
    {
        try { new Session(client, device).Run(); }
        catch (Exception ex) { Log($"session ended: {ex.GetType().Name}: {ex.Message}"); }
        finally { client.Dispose(); }
    });
}

static void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

/// <summary>Descriptors and audio state of the virtual sound card (USB Audio Class 2.0, full speed).</summary>
sealed class AudioDevice
{
    public const string BusId = "1-1";
    public const int Rate = 48000, Channels = 2, BytesPerFrame = 4, FramesPerMs = Rate / 1000;
    public const ushort Vid = 0x1209, Pid = 0x0001;   // pid.codes test IDs, for this prototype only
    const byte ClockId = 0x10;

    readonly string[] _strings;
    public byte[] DeviceDescriptor { get; }
    public byte[] ConfigDescriptor { get; }

    // The cable: frames played into the OUT endpoint, read back by the IN endpoint after a lag
    readonly short[] _ring = new short[Rate * Channels];   // 1 s
    long _write, _read;
    readonly object _ringLock = new();
    readonly int _lagFrames;
    bool _primed;

    public AudioDevice(string playName, string recName, int lagMs, int trimSafetyMs)
    {
        _lagFrames = lagMs * FramesPerMs;
        _trimSafetyMs = trimSafetyMs;
        _strings = ["", "Leyline", "Leyline Virtual Audio", "LEYLINE-PROTO-1", playName, recName];

        DeviceDescriptor =
        [
            18, 1, 0x00, 0x02,          // USB 2.0
            0xEF, 0x02, 0x01,           // IAD composite
            64,                         // ep0 max packet
            Vid & 0xFF, Vid >> 8, Pid & 0xFF, Pid >> 8,
            0x00, 0x01,                 // bcdDevice 1.00
            1, 2, 3,                    // manufacturer, product, serial strings
            1
        ];

        var ac = new List<byte>();
        // Clock source: internal fixed 48 kHz, frequency and validity readable
        ac.AddRange([8, 0x24, 0x0A, ClockId, 0x01, 0x05, 0, 0]);
        // Playback: USB streaming input terminal 1 -> speaker output terminal 2, named by string 4
        ac.AddRange([17, 0x24, 0x02, 0x01, 0x01, 0x01, 0, ClockId, Channels, 0x03, 0, 0, 0, 0, 0x00, 0x00, 4]);
        ac.AddRange([12, 0x24, 0x03, 0x02, 0x01, 0x03, 0, 0x01, ClockId, 0x00, 0x00, 4]);
        // Recording: line-in input terminal 3 -> USB streaming output terminal 4, named by string 5
        ac.AddRange([17, 0x24, 0x02, 0x03, 0x03, 0x06, 0, ClockId, Channels, 0x03, 0, 0, 0, 0, 0x00, 0x00, 5]);
        ac.AddRange([12, 0x24, 0x03, 0x04, 0x01, 0x01, 0, 0x03, ClockId, 0x00, 0x00, 5]);
        int acTotal = 9 + ac.Count;
        var acHeader = new byte[] { 9, 0x24, 0x01, 0x00, 0x02, 0x08, (byte)acTotal, (byte)(acTotal >> 8), 0 };

        ushort maxPacket = (FramesPerMs + 1) * BytesPerFrame;
        byte[] Streaming(byte iface, byte terminal, byte ep, byte attrs) =>
        [
            9, 4, iface, 0, 0, 1, 2, 0x20, 0,                    // alt 0: no bandwidth
            9, 4, iface, 1, 1, 1, 2, 0x20, 0,                    // alt 1: streaming
            16, 0x24, 0x01, terminal, 0, 1, 1, 0, 0, 0, Channels, 0x03, 0, 0, 0, 0,   // AS general, PCM
            6, 0x24, 0x02, 1, 2, 16,                             // type I, 2-byte subslot, 16-bit
            7, 5, ep, attrs, (byte)maxPacket, (byte)(maxPacket >> 8), 1,
            8, 0x25, 0x01, 0, 0, 0, 0, 0
        ];

        var cfg = new List<byte>();
        cfg.AddRange([8, 0x0B, 0, 3, 1, 0, 0x20, 2]);            // IAD: interfaces 0-2, audio function
        cfg.AddRange([9, 4, 0, 0, 0, 1, 1, 0x20, 2]);            // audio control interface
        cfg.AddRange(acHeader);
        cfg.AddRange(ac);
        cfg.AddRange(Streaming(1, 0x01, 0x01, 0x09));            // OUT ep 1, isochronous adaptive
        cfg.AddRange(Streaming(2, 0x04, 0x82, 0x05));            // IN ep 2, isochronous asynchronous
        int total = 9 + cfg.Count;
        ConfigDescriptor = [9, 2, (byte)total, (byte)(total >> 8), 3, 1, 0, 0x80, 50, .. cfg];
    }

    public byte[]? StringDescriptor(int index)
    {
        if (index == 0) return [4, 3, 0x09, 0x04];
        if (index >= _strings.Length) return null;
        var s = Encoding.Unicode.GetBytes(_strings[index]);
        return [(byte)(2 + s.Length), 3, .. s];
    }

    public void PlayFrames(ReadOnlySpan<byte> pcm)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        lock (_ringLock)
        {
            foreach (var s in samples) _ring[_write++ % _ring.Length] = s;
            if (_write - _read > _ring.Length / 2) _read = _write - _lagFrames * Channels;   // reader stalled: catch up
        }
    }

    public int Underruns, TrimmedFrames;
    long _minSurplus = long.MaxValue;
    int _samplesSinceTrim;
    readonly int _trimSafetyMs;
    const int WindowMs = 500;

    public void RecordFrames(Span<byte> pcm)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        lock (_ringLock)
        {
            long available = _write - _read;
            if (!_primed)
            {
                // Start (or restart after running out) once the lag is buffered, reading from lag behind the newest
                // audio: the host sends playback ahead of time, and older queued audio would only add delay
                if (available < _lagFrames * Channels) { samples.Clear(); return; }
                _read = _write - _lagFrames * Channels;
                _primed = true;
                available = _write - _read;
            }
            if (available < samples.Length)
            {
                Underruns++;
                _primed = false;
                samples.Clear();
                return;
            }
            for (int i = 0; i < samples.Length; i++) samples[i] = _ring[_read++ % _ring.Length];

            // Every half second, drop the audio no read in that time needed (minus a small margin)
            _minSurplus = Math.Min(_minSurplus, _write - _read);
            _samplesSinceTrim += samples.Length;
            if (_trimSafetyMs >= 0 && _samplesSinceTrim >= WindowMs * FramesPerMs * Channels)
            {
                long excess = (_minSurplus - _trimSafetyMs * FramesPerMs * Channels) / Channels * Channels;
                if (excess > 0) { _read += excess; TrimmedFrames += (int)(excess / Channels); }
                _minSurplus = long.MaxValue;
                _samplesSinceTrim = 0;
            }
        }
    }

    public void ResetRecording()
    {
        lock (_ringLock) { _read = Math.Max(0, _write - _lagFrames * Channels); _primed = false; }
    }

    // Class requests to the clock source (sampling frequency, validity)
    public byte[]? ClassGet(byte request, ushort value, ushort index)
    {
        byte entity = (byte)(index >> 8), selector = (byte)(value >> 8);
        if (entity != ClockId) return null;
        if (selector == 0x01 && request == 0x01) return BitConverter.GetBytes(Rate);
        if (selector == 0x01 && request == 0x02) return [1, 0, .. BitConverter.GetBytes(Rate), .. BitConverter.GetBytes(Rate), 0, 0, 0, 0];
        if (selector == 0x02 && request == 0x01) return [1];
        return null;
    }
}

/// <summary>One USB/IP connection: the import handshake, then URBs until the client detaches.</summary>
sealed class Session(TcpClient client, AudioDevice device)
{
    const uint CmdSubmit = 1, CmdUnlink = 2, RetSubmit = 3, RetUnlink = 4;
    const int EPIPE = -32, ECONNRESET = -104;

    readonly NetworkStream _net = client.GetStream();
    readonly object _sendLock = new();
    readonly IsoScheduler _scheduler = new();

    public void Run()
    {
        // Operation phase: OP_REQ_DEVLIST or OP_REQ_IMPORT
        var op = ReadExact(8);
        ushort code = BinaryPrimitives.ReadUInt16BigEndian(op.AsSpan(2));
        if (code == 0x8005) { SendDevList(); return; }
        if (code != 0x8003) throw new InvalidDataException($"unexpected op 0x{code:X4}");
        var busid = Encoding.ASCII.GetString(ReadExact(32)).TrimEnd('\0');
        var rep = new List<byte>();
        rep.AddRange([0x01, 0x11, 0x00, 0x03, 0, 0, 0, 0]);
        rep.AddRange(UsbDeviceInfo());
        Send(rep.ToArray());
        Console.WriteLine($"  imported {busid}");

        _scheduler.Start(Complete);
        while (true)
        {
            var hdr = ReadExact(48);
            uint cmd = BE32(hdr, 0), seq = BE32(hdr, 4), dir = BE32(hdr, 12), ep = BE32(hdr, 16);
            if (cmd == CmdUnlink)
            {
                uint target = BE32(hdr, 20);
                bool removed = _scheduler.Cancel(target);
                var r = new byte[48];
                W32(r, 0, RetUnlink); W32(r, 4, seq); W32(r, 20, unchecked((uint)(removed ? ECONNRESET : 0)));
                Send(r);
                continue;
            }
            if (cmd != CmdSubmit) throw new InvalidDataException($"unexpected command {cmd}");

            uint length = BE32(hdr, 24), startFrame = BE32(hdr, 28), packets = BE32(hdr, 32);
            var setup = hdr.AsSpan(40, 8).ToArray();
            bool isIn = dir == 1;
            byte[] data = !isIn && length > 0 ? ReadExact((int)length) : [];
            bool iso = ep != 0 && packets != 0 && packets != 0xFFFFFFFF;
            var isoDesc = iso ? ReadExact((int)packets * 16) : [];

            if (ep == 0) HandleControl(seq, isIn, setup, data, length, packets);
            else if (iso)
            {
                if (!isIn)
                {
                    for (int i = 0; i < (int)packets; i++)
                    {
                        int offset = (int)BE32(isoDesc, i * 16), len = (int)BE32(isoDesc, i * 16 + 4);
                        if (offset + len <= data.Length) device.PlayFrames(data.AsSpan(offset, len));
                    }
                }
                LogUrb(ep, isIn, (int)packets);
                _scheduler.Queue(new Urb(seq, ep, isIn, length, startFrame, (int)packets, data, isoDesc));
            }
            else Reply(seq, EPIPE, [], 0, packets, []);
        }
    }

    void HandleControl(uint seq, bool isIn, byte[] setup, byte[] data, uint length, uint packets)
    {
        byte type = setup[0], request = setup[1];
        ushort value = (ushort)(setup[2] | setup[3] << 8), index = (ushort)(setup[4] | setup[5] << 8);
        byte[]? reply = null;
        bool ok = false;

        if (type == 0x80 && request == 6)   // GET_DESCRIPTOR
        {
            int dt = value >> 8, di = value & 0xFF;
            reply = dt switch { 1 => device.DeviceDescriptor, 2 => device.ConfigDescriptor, 3 => device.StringDescriptor(di), _ => null };
        }
        else if (type == 0x80 && request == 0) reply = [0, 0];                       // GET_STATUS
        else if (type == 0x00 && request == 9) ok = true;                             // SET_CONFIGURATION
        else if ((type & 0x7F) <= 0x02 && (request == 1 || request == 3)) ok = true;  // CLEAR/SET_FEATURE
        else if (type == 0x01 && request == 11)                                        // SET_INTERFACE
        {
            ok = true;
            Console.WriteLine($"  interface {index} alt {value}");
            if (index == 2 && value == 1) device.ResetRecording();
        }
        else if (type == 0x81 && request == 10) reply = [0];                          // GET_INTERFACE
        else if (type == 0xA1) reply = device.ClassGet(request, value, index);       // class GET (clock)
        else if (type == 0x21) ok = true;                                             // class SET (accept)

        if (reply != null)
        {
            var bytes = reply.Length > length ? reply[..(int)length] : reply;
            Reply(seq, 0, isIn ? bytes : [], (uint)bytes.Length, packets, []);
        }
        else if (ok) Reply(seq, 0, [], isIn ? 0 : (uint)data.Length, packets, []);
        else
        {
            Console.WriteLine($"  stall: type {type:X2} req {request:X2} value {value:X4} index {index:X4} len {length}");
            Reply(seq, EPIPE, [], 0, packets, []);
        }
    }

    // An isochronous URB is due (the scheduler paces them at one packet per millisecond)
    void Complete(Urb u, uint frame)
    {
        var desc = new byte[u.Packets * 16];
        int total = 0;
        var inData = new List<byte>();
        for (int i = 0; i < u.Packets; i++)
        {
            int offset = (int)BE32(u.IsoDesc, i * 16), len = (int)BE32(u.IsoDesc, i * 16 + 4);
            int actual;
            if (u.IsIn)
            {
                actual = Math.Min(len, AudioDevice.FramesPerMs * AudioDevice.BytesPerFrame);
                var pkt = new byte[actual];
                device.RecordFrames(pkt);
                inData.AddRange(pkt);
            }
            else
            {
                actual = len;   // already in the cable (see Run)
            }
            total += actual;
            W32(desc, i * 16, (uint)offset); W32(desc, i * 16 + 4, (uint)len); W32(desc, i * 16 + 8, (uint)actual); W32(desc, i * 16 + 12, 0);
        }
        Reply(u.Seq, 0, inData.ToArray(), (uint)total, (uint)u.Packets, desc, frame);
    }

    readonly Dictionary<uint, int> _urbLogged = new();
    DateTime _lastStats = DateTime.Now;

    void LogUrb(uint ep, bool isIn, int packets)
    {
        _urbLogged.TryGetValue(ep, out int n);
        if (n < 4) Console.WriteLine($"  ep {ep} {(isIn ? "IN" : "OUT")} urb of {packets} packets, {_scheduler.AheadMs(ep):F0} ms queued");
        _urbLogged[ep] = n + 1;
        if ((DateTime.Now - _lastStats).TotalSeconds >= 5)
        {
            _lastStats = DateTime.Now;
            Console.WriteLine($"  stats: OUT queued {_scheduler.AheadMs(1):F0} ms, IN queued {_scheduler.AheadMs(2):F0} ms, underruns {device.Underruns}, trimmed {device.TrimmedFrames} frames");
        }
    }

    void Reply(uint seq, int status, byte[] data, uint actual, uint packets, byte[] isoDesc, uint startFrame = 0)
    {
        var r = new byte[48 + data.Length + isoDesc.Length];
        W32(r, 0, RetSubmit); W32(r, 4, seq);
        W32(r, 20, unchecked((uint)status)); W32(r, 24, actual); W32(r, 28, startFrame); W32(r, 32, packets); W32(r, 36, 0);
        data.CopyTo(r, 48);
        isoDesc.CopyTo(r, 48 + data.Length);
        Send(r);
    }

    byte[] UsbDeviceInfo()
    {
        var b = new byte[312];
        Encoding.ASCII.GetBytes("/sys/devices/leyline/usb1/1-1").CopyTo(b, 0);
        Encoding.ASCII.GetBytes(AudioDevice.BusId).CopyTo(b, 256);
        W32(b, 288, 1); W32(b, 292, 1); W32(b, 296, 2);    // bus 1, device 1, full speed
        b[300] = (byte)(AudioDevice.Vid >> 8); b[301] = AudioDevice.Vid & 0xFF;
        b[302] = (byte)(AudioDevice.Pid >> 8); b[303] = AudioDevice.Pid & 0xFF;
        b[304] = 0x01; b[305] = 0x00;                       // bcdDevice
        b[306] = 0xEF; b[307] = 0x02; b[308] = 0x01; b[309] = 1; b[310] = 1; b[311] = 3;
        return b;
    }

    void SendDevList()
    {
        var r = new List<byte>();
        r.AddRange([0x01, 0x11, 0x00, 0x05, 0, 0, 0, 0, 0, 0, 0, 1]);
        r.AddRange(UsbDeviceInfo());
        r.AddRange([1, 1, 0x20, 0, 1, 2, 0x20, 0, 1, 2, 0x20, 0]);
        Send(r.ToArray());
    }

    byte[] ReadExact(int n)
    {
        var b = new byte[n];
        int got = 0;
        while (got < n)
        {
            int r = _net.Read(b, got, n - got);
            if (r == 0) throw new EndOfStreamException("client disconnected");
            got += r;
        }
        return b;
    }

    void Send(byte[] b) { lock (_sendLock) _net.Write(b); }

    static uint BE32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
    static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);
}

sealed record Urb(uint Seq, uint Ep, bool IsIn, uint Length, uint StartFrame, int Packets, byte[] Data, byte[] IsoDesc);

/// <summary>
/// Completes isochronous URBs in real time like hardware: each endpoint plays one packet per millisecond, so an URB
/// of N packets completes N ms after the previous one on its endpoint (or N ms after it arrives when idle).
/// </summary>
sealed class IsoScheduler
{
    readonly object _lock = new();
    readonly List<(Urb Urb, double DueMs, uint Frame)> _queue = new();
    readonly Dictionary<uint, double> _nextFree = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    Action<Urb, uint>? _complete;

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    public void Start(Action<Urb, uint> complete)
    {
        _complete = complete;
        timeBeginPeriod(1);
        var t = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "iso" };
        t.Start();
    }

    public void Queue(Urb u)
    {
        lock (_lock)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            double start = _nextFree.TryGetValue(u.Ep, out var free) && free > now ? free : now + 1;
            double due = start + u.Packets;
            _nextFree[u.Ep] = due;
            _queue.Add((u, due, (uint)start & 0x7FF));
        }
    }

    public double AheadMs(uint ep)
    {
        lock (_lock) return _nextFree.TryGetValue(ep, out var free) ? free - _clock.Elapsed.TotalMilliseconds : 0;
    }

    public bool Cancel(uint seq)
    {
        lock (_lock)
        {
            int i = _queue.FindIndex(q => q.Urb.Seq == seq);
            if (i < 0) return false;
            var ep = _queue[i].Urb.Ep;
            _queue.RemoveAt(i);
            if (!_queue.Any(q => q.Urb.Ep == ep)) _nextFree.Remove(ep);
            return true;
        }
    }

    void Loop()
    {
        while (true)
        {
            (Urb Urb, double DueMs, uint Frame)? next = null;
            lock (_lock)
            {
                double now = _clock.Elapsed.TotalMilliseconds;
                int i = _queue.FindIndex(q => q.DueMs <= now);
                if (i >= 0) { next = _queue[i]; _queue.RemoveAt(i); }
            }
            if (next is { } n) _complete!(n.Urb, n.Frame);
            else Thread.Sleep(1);
        }
    }
}
