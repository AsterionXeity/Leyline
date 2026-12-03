// Harness for Leyline's USB/IP virtual audio device (src/Leyline/VirtualAudio, linked in by the .csproj).
// Creates the given cables, serves them over USB/IP, and (with --loop) copies the first Render cable into the first
// Capture cable each millisecond, standing in for Leyline's engine so a round trip can be measured.
//
// Usage: UsbipAudio System:render Game:render StreamMix:capture [--loop] [--lag 15]
//   attach:  "C:\Program Files\USBip\usbip.exe" attach -r 127.0.0.1 -b 1-1

using Leyline.VirtualAudio;

int lag = 15;
bool loop = false;
var specs = new List<(string Name, CableDirection Dir)>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--loop") loop = true;
    else if (args[i] == "--dumpdesc") { }
    else if (args[i] == "--lag" && i + 1 < args.Length) lag = int.Parse(args[++i]);
    else
    {
        var parts = args[i].Split(':');
        var dir = parts.Length > 1 && parts[1].StartsWith("cap", StringComparison.OrdinalIgnoreCase)
            ? CableDirection.Capture : CableDirection.Render;
        specs.Add((parts[0], dir));
    }
}
if (specs.Count == 0)
    specs = [("System", CableDirection.Render), ("StreamMix", CableDirection.Capture)];

var cables = specs.Select(s => new VirtualCable(s.Name, s.Dir) { LagMs = lag }).ToList();
var device = new UsbAudioDevice(cables);

if (args.Contains("--dumpdesc"))
{
    void Dump(string n, byte[] d) { Console.WriteLine($"{n} ({d.Length} bytes):"); for (int i = 0; i < d.Length; i += 16) Console.WriteLine("  " + string.Join(" ", d.Skip(i).Take(16).Select(b => b.ToString("X2")))); }
    Dump("device", device.DeviceDescriptor);
    Dump("config", device.ConfigDescriptor);
    return;
}
var server = new UsbIpServer(device, s => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"));
server.Start();

Console.WriteLine($"cables: {string.Join(", ", cables.Select(c => $"{c.Name} ({c.Direction}, ep 0x{device.EndpointAddress(cables.IndexOf(c)):X2})"))}");

if (loop)
{
    var src = cables.First(c => c.Direction == CableDirection.Render);
    var dst = cables.First(c => c.Direction == CableDirection.Capture);
    new Thread(() =>
    {
        // Copy at the real audio rate (one 1 ms block per elapsed millisecond), like Leyline's engine would;
        // counting Sleep(1) calls would fall behind, since a Sleep(1) often lasts nearer 2 ms
        var buf = new short[UsbAudioDevice.FramesPerMs * UsbAudioDevice.Channels];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long copiedMs = 0;
        while (true)
        {
            long dueMs = clock.ElapsedMilliseconds;
            for (; copiedMs < dueMs; copiedMs++) { src.Read(buf); dst.Write(buf); }
            Thread.Sleep(1);
        }
    }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
    Console.WriteLine($"looping {src.Name} -> {dst.Name}");
}

// Name the endpoints after their cables once Windows has created them (and again after each re-attach)
new Thread(() =>
{
    while (true)
    {
        try
        {
            int renamed = EndpointNames.Apply(cables);
            if (renamed > 0) Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} renamed {renamed} endpoint(s)");
        }
        catch (Exception ex) { Console.WriteLine($"rename failed: {ex.Message}"); }
        Thread.Sleep(2000);
    }
}) { IsBackground = true }.Start();

Thread.Sleep(Timeout.Infinite);
