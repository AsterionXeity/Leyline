using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Leyline.VirtualAudio;

/// <summary>
/// Serves a <see cref="UsbAudioDevice"/> over the USB/IP protocol on 127.0.0.1:3240. usbip-win2 (Microsoft-signed,
/// so it loads with Secure Boot on and no test signing) attaches it, and Windows drives it with its own USB audio
/// driver. One virtual sound card, one endpoint per cable.
/// </summary>
public sealed class UsbIpServer(UsbAudioDevice device, Action<string>? log = null)
{
    public const string BusId = "1-1";
    const int Port = 3240;

    TcpListener? _listener;
    volatile bool _running;

    /// <summary>
    /// Also register the session and pacing threads with MMCSS ("Pro Audio"), on top of their Highest priority. The
    /// Leyline Audio service sets this: it has no window, so nothing else marks its threads as audio work.
    /// </summary>
    public static bool ProAudioThreads { get; set; }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref int taskIndex);

    internal static void BoostCurrentThread()
    {
        if (!ProAudioThreads) return;
        try
        {
            int index = 0;
            AvSetMmThreadCharacteristicsW("Pro Audio", ref index);
        }
        catch { }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        Log($"USB/IP server on 127.0.0.1:{Port}, bus {BusId}");
        _ = Task.Run(AcceptLoop);
    }

    public void Stop()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
    }

    void AcceptLoop()
    {
        while (_running)
        {
            TcpClient client;
            try { client = _listener!.AcceptTcpClient(); }
            catch { break; }
            client.NoDelay = true;
            // A thread of its own at the highest priority: it receives the audio Windows plays, so any wait here
            // (a busy thread pool, other work in Leyline) empties the cables and clicks
            new Thread(() =>
            {
                BoostCurrentThread();
                try { new Session(client, device, Log).Run(); }
                catch (Exception ex) { Log($"session ended: {ex.GetType().Name}: {ex.Message}"); }
                finally { client.Dispose(); }
            }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "leyline-usbip" }.Start();
        }
    }

    void Log(string s) => log?.Invoke(s);

    /// <summary>One USB/IP connection: the import handshake, then URBs until the client detaches.</summary>
    sealed class Session(TcpClient client, UsbAudioDevice device, Action<string> log)
    {
        const uint CmdSubmit = 1, CmdUnlink = 2, RetSubmit = 3, RetUnlink = 4;
        const int EPIPE = -32, ECONNRESET = -104;

        readonly NetworkStream _net = client.GetStream();
        readonly object _sendLock = new();
        readonly IsoScheduler _scheduler = new();

        public void Run()
        {
            var op = ReadExact(8);
            ushort code = BinaryPrimitives.ReadUInt16BigEndian(op.AsSpan(2));
            if (code == 0x8005) { SendDevList(); return; }        // OP_REQ_DEVLIST
            if (code != 0x8003) throw new InvalidDataException($"unexpected op 0x{code:X4}");
            var busid = Encoding.ASCII.GetString(ReadExact(32)).TrimEnd('\0');
            var rep = new List<byte>();
            rep.AddRange([0x01, 0x11, 0x00, 0x03, 0, 0, 0, 0]);
            rep.AddRange(UsbDeviceInfo());
            Send(rep.ToArray());
            log($"imported {busid}");

            _scheduler.Start(Complete);
            try
            {
                Serve();
            }
            finally
            {
                _scheduler.Stop();
            }
        }

        void Serve()
        {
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
                    byte epAddr = (byte)(ep | (isIn ? 0x80u : 0u));
                    if (!isIn)
                    {
                        // Push OUT audio into the cable as it arrives, not when its time slot ends.
                        for (int i = 0; i < (int)packets; i++)
                        {
                            int offset = (int)BE32(isoDesc, i * 16), len = (int)BE32(isoDesc, i * 16 + 4);
                            if (offset + len <= data.Length) device.OutData(epAddr, data.AsSpan(offset, len));
                        }
                    }
                    _scheduler.Queue(new Urb(seq, epAddr, isIn, length, (int)packets, data, isoDesc));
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

            if (type == 0x80 && request == 6)                                            // GET_DESCRIPTOR
            {
                int dt = value >> 8, di = value & 0xFF;
                reply = dt switch { 1 => device.DeviceDescriptor, 2 => device.ConfigDescriptor, 3 => device.StringDescriptor(di), _ => null };
            }
            else if (type == 0x80 && request == 0) reply = [0, 0];                        // GET_STATUS
            else if (type == 0x00 && request == 9) ok = true;                             // SET_CONFIGURATION
            else if ((type & 0x7F) <= 0x02 && (request == 1 || request == 3)) ok = true;  // CLEAR/SET_FEATURE
            else if (type == 0x01 && request == 11)                                        // SET_INTERFACE
            {
                ok = true;
                int? cable = device.CableForInterface((byte)index);
                if (cable is int c && value == 1) device.Cables[c].ResetConsumer();
            }
            else if (type == 0x81 && request == 10) reply = [0];                          // GET_INTERFACE
            else if (type == 0xA1) reply = device.ClassGet(request, value, index);       // class GET (clock)
            else if (type == 0x21) ok = true;                                             // class SET

            if (reply != null)
            {
                var bytes = reply.Length > length ? reply[..(int)length] : reply;
                Reply(seq, 0, isIn ? bytes : [], (uint)bytes.Length, packets, []);
            }
            else if (ok) Reply(seq, 0, [], isIn ? 0 : (uint)data.Length, packets, []);
            else Reply(seq, EPIPE, [], 0, packets, []);
        }

        // An isochronous URB is due (the scheduler paces them at one packet per millisecond per endpoint)
        void Complete(Urb u)
        {
            try
            {
                CompleteUrb(u);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // Connection closed (device detached): the session's read loop ends it
            }
        }

        void CompleteUrb(Urb u)
        {
            var desc = new byte[u.Packets * 16];
            int total = 0;
            var inData = u.IsIn ? new List<byte>(u.Packets * UsbAudioDevice.FramesPerMs * UsbAudioDevice.BytesPerFrame) : null;
            for (int i = 0; i < u.Packets; i++)
            {
                int offset = (int)BE32(u.IsoDesc, i * 16), len = (int)BE32(u.IsoDesc, i * 16 + 4);
                int actual;
                if (u.IsIn)
                {
                    actual = Math.Min(len, UsbAudioDevice.FramesPerMs * UsbAudioDevice.BytesPerFrame);
                    var pkt = new byte[actual];
                    device.InData(u.Ep, pkt);
                    inData!.AddRange(pkt);
                }
                else actual = len;   // OUT audio already pushed in Run
                total += actual;
                W32(desc, i * 16, (uint)offset); W32(desc, i * 16 + 4, (uint)len); W32(desc, i * 16 + 8, (uint)actual); W32(desc, i * 16 + 12, 0);
            }
            Reply(u.Seq, 0, inData?.ToArray() ?? [], (uint)total, (uint)u.Packets, desc);
        }

        void Reply(uint seq, int status, byte[] data, uint actual, uint packets, byte[] isoDesc)
        {
            var r = new byte[48 + data.Length + isoDesc.Length];
            W32(r, 0, RetSubmit); W32(r, 4, seq);
            W32(r, 20, unchecked((uint)status)); W32(r, 24, actual); W32(r, 32, packets);
            data.CopyTo(r, 48);
            isoDesc.CopyTo(r, 48 + data.Length);
            Send(r);
        }

        byte[] UsbDeviceInfo()
        {
            var b = new byte[312];
            Encoding.ASCII.GetBytes("/sys/devices/leyline/usb1/1-1").CopyTo(b, 0);
            Encoding.ASCII.GetBytes(BusId).CopyTo(b, 256);
            W32(b, 288, 1); W32(b, 292, 1); W32(b, 296, 2);    // bus 1, device 1, full speed
            b[300] = (byte)(UsbAudioDevice.Vid >> 8); b[301] = UsbAudioDevice.Vid & 0xFF;
            b[302] = (byte)(UsbAudioDevice.Pid >> 8); b[303] = UsbAudioDevice.Pid & 0xFF;
            b[304] = 0x01; b[305] = 0x00;
            b[306] = 0xEF; b[307] = 0x02; b[308] = 0x01;
            b[309] = 1;                                          // bConfigurationValue
            b[310] = 1;                                          // bNumConfigurations
            b[311] = (byte)(1 + device.Cables.Count);            // bNumInterfaces: audio control + one per cable
            return b;
        }

        void SendDevList()
        {
            var r = new List<byte>();
            r.AddRange([0x01, 0x11, 0x00, 0x05, 0, 0, 0, 0, 0, 0, 0, 1]);
            r.AddRange(UsbDeviceInfo());
            r.AddRange([1, 1, 0x20, 0]);                         // audio control interface: class, subclass, protocol, pad
            foreach (var _ in device.Cables)
                r.AddRange([1, 2, 0x20, 0]);                     // one audio streaming interface per cable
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

    sealed record Urb(uint Seq, byte Ep, bool IsIn, uint Length, int Packets, byte[] Data, byte[] IsoDesc);

    /// <summary>
    /// Completes isochronous URBs in real time like hardware: each endpoint plays one packet per millisecond, so an
    /// URB of N packets completes N ms after the previous one on its endpoint (or N ms after it arrives when idle).
    /// </summary>
    sealed class IsoScheduler
    {
        readonly object _lock = new();
        readonly List<(Urb Urb, double DueMs)> _queue = new();
        readonly Dictionary<byte, double> _nextFree = new();
        readonly Stopwatch _clock = Stopwatch.StartNew();
        Action<Urb>? _complete;
        volatile bool _stopped;

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

        public void Start(Action<Urb> complete)
        {
            _complete = complete;
            timeBeginPeriod(1);
            new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "leyline-iso" }.Start();
        }

        public void Stop()
        {
            _stopped = true;
            lock (_lock) _queue.Clear();
        }

        public void Queue(Urb u)
        {
            lock (_lock)
            {
                double now = _clock.Elapsed.TotalMilliseconds;
                double start = _nextFree.TryGetValue(u.Ep, out var free) && free > now ? free : now + 1;
                double due = start + u.Packets;
                _nextFree[u.Ep] = due;
                _queue.Add((u, due));
            }
        }

        public bool Cancel(uint seq)
        {
            lock (_lock)
            {
                int i = _queue.FindIndex(q => q.Urb.Seq == seq);
                if (i < 0) return false;
                byte ep = _queue[i].Urb.Ep;
                _queue.RemoveAt(i);
                if (!_queue.Any(q => q.Urb.Ep == ep)) _nextFree.Remove(ep);
                return true;
            }
        }

        void Loop()
        {
            BoostCurrentThread();
            while (!_stopped)
            {
                Urb? next = null;
                lock (_lock)
                {
                    double now = _clock.Elapsed.TotalMilliseconds;
                    int i = _queue.FindIndex(q => q.DueMs <= now);
                    if (i >= 0) { next = _queue[i].Urb; _queue.RemoveAt(i); }
                }
                if (next is { } n) _complete!(n);
                else Thread.Sleep(1);
            }
        }
    }
}
