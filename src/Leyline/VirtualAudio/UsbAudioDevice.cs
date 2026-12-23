using System.Runtime.InteropServices;
using System.Text;

namespace Leyline.VirtualAudio;

/// <summary>
/// USB Audio Class 2.0 descriptors for the "Leyline Virtual Audio" device: one streaming interface per cable, with a
/// playback (OUT) endpoint for a Render cable and a recording (IN) endpoint for a Capture cable, all on one clock.
/// The server routes each endpoint's audio to and from the matching <see cref="VirtualCable"/>.
/// High speed, so the bus can carry every cable's isochronous stream.
/// </summary>
public sealed class UsbAudioDevice
{
    public const int Rate = VirtualCable.Rate, Channels = VirtualCable.Channels, BytesPerFrame = Channels * 2;
    public const int FramesPerMs = Rate / 1000;
    public const ushort Vid = 0x1209, Pid = 0x5401;   // pid.codes test VID; PID for this app's own use
    const byte ClockId = 0x10;

    public IReadOnlyList<VirtualCable> Cables { get; }

    /// <summary>Endpoint address (0x01.. OUT, 0x81.. IN) -> cable index.</summary>
    readonly Dictionary<byte, int> _endpointToCable = new();
    /// <summary>Streaming interface number -> cable index (for SET_INTERFACE alt handling).</summary>
    readonly Dictionary<byte, int> _interfaceToCable = new();
    readonly string[] _strings;

    public byte[] DeviceDescriptor { get; }
    public byte[] ConfigDescriptor { get; }

    public byte EndpointAddress(int cableIndex) => _endpointToCable.First(kv => kv.Value == cableIndex).Key;
    public int? CableForEndpoint(byte ep) => _endpointToCable.TryGetValue(ep, out int i) ? i : null;
    public int? CableForInterface(byte iface) => _interfaceToCable.TryGetValue(iface, out int i) ? i : null;

    // Windows remembers a device by its serial number, including the name it picked at first install, so keep this
    // fixed once released ("LEYLINE-VA-1" was the test device, installed while the old driver still had this name)
    public UsbAudioDevice(IReadOnlyList<VirtualCable> cables, string serial = "LEYLINE-AUDIO-1")
    {
        Cables = cables;

        var strings = new List<string> { "", "Leyline", "Leyline Virtual Audio", serial };
        int StringIndex(string s) { strings.Add(s); return strings.Count - 1; }

        DeviceDescriptor =
        [
            18, 1, 0x00, 0x02,          // bcdUSB 2.00
            0xEF, 0x02, 0x01,           // composite, IAD
            64,
            Vid & 0xFF, Vid >> 8, Pid & 0xFF, Pid >> 8,
            0x02, 0x01,                 // bcdDevice 1.02 (1.01 added Discord Record, 1.02 Stream Apps: a new revision makes Windows re-read the device)
            1, 2, 3,                    // manufacturer, product, serial
            1
        ];

        // --- AudioControl interface body: clock + the terminals of every cable ---
        var ac = new List<byte>();
        ac.AddRange([8, 0x24, 0x0A, ClockId, 0x01, 0x05, 0, 0]);   // internal fixed clock, freq+valid readable
        for (int i = 0; i < cables.Count; i++)
        {
            byte baseId = (byte)(0x20 + 2 * i);
            int nameIdx = StringIndex(cables[i].Name);
            if (cables[i].Direction == CableDirection.Render)
            {
                // USB-streaming input terminal -> speaker output terminal
                ac.AddRange([17, 0x24, 0x02, baseId, 0x01, 0x01, 0, ClockId, Channels, 0x03, 0, 0, 0, 0, 0, 0, (byte)nameIdx]);
                ac.AddRange([12, 0x24, 0x03, (byte)(baseId + 1), 0x01, 0x03, 0, baseId, ClockId, 0, 0, (byte)nameIdx]);
            }
            else
            {
                // line input terminal -> USB-streaming output terminal
                ac.AddRange([17, 0x24, 0x02, baseId, 0x03, 0x06, 0, ClockId, Channels, 0x03, 0, 0, 0, 0, 0, 0, (byte)nameIdx]);
                ac.AddRange([12, 0x24, 0x03, (byte)(baseId + 1), 0x01, 0x01, 0, baseId, ClockId, 0, 0, (byte)nameIdx]);
            }
        }
        int acTotal = 9 + ac.Count;   // UAC2 AC header: bcdADC, bCategory, wTotalLength (incl. header), bmControls
        byte[] acHeader = [9, 0x24, 0x01, 0x00, 0x02, 0x08, (byte)acTotal, (byte)(acTotal >> 8), 0];

        // --- Config: IAD, AudioControl interface, then one streaming interface per cable ---
        byte ifaceCount = (byte)(1 + cables.Count);
        var cfg = new List<byte>();
        cfg.AddRange([8, 0x0B, 0, ifaceCount, 0x01, 0x00, 0x20, 0]);   // IAD over all interfaces
        cfg.AddRange([9, 4, 0, 0, 0, 1, 1, 0x20, 0]);                  // AudioControl interface 0
        cfg.AddRange(acHeader);
        cfg.AddRange(ac);

        ushort maxPacket = (ushort)((FramesPerMs + 1) * BytesPerFrame);
        byte outEp = 0x01, inEp = 0x81;
        for (int i = 0; i < cables.Count; i++)
        {
            byte iface = (byte)(1 + i);
            byte baseId = (byte)(0x20 + 2 * i);
            _interfaceToCable[iface] = i;
            bool render = cables[i].Direction == CableDirection.Render;
            byte terminal = render ? baseId : (byte)(baseId + 1);   // the USB-streaming terminal of this cable
            byte ep = render ? outEp++ : inEp++;
            byte epAttrs = render ? (byte)0x09 : (byte)0x05;         // isoc; adaptive OUT, async IN
            _endpointToCable[ep] = i;

            cfg.AddRange([9, 4, iface, 0, 0, 1, 2, 0x20, 0]);        // alt 0: zero bandwidth (audio streaming)
            cfg.AddRange([9, 4, iface, 1, 1, 1, 2, 0x20, 0]);        // alt 1: streaming
            cfg.AddRange([16, 0x24, 0x01, terminal, 0, 1, 1, 0, 0, 0, Channels, 0x03, 0, 0, 0, 0]);   // AS general, PCM
            cfg.AddRange([6, 0x24, 0x02, 1, 2, 16]);                 // format type I, 2-byte subslot, 16-bit
            cfg.AddRange([7, 5, ep, epAttrs, (byte)maxPacket, (byte)(maxPacket >> 8), 1]);   // bInterval 1 = every 1 ms (full speed)
            cfg.AddRange([8, 0x25, 0x01, 0, 0, 0, 0, 0]);            // AS isoc endpoint
        }

        int total = 9 + cfg.Count;
        ConfigDescriptor = [9, 2, (byte)total, (byte)(total >> 8), ifaceCount, 1, 0, 0x80, 50, .. cfg];
        _strings = strings.ToArray();
    }

    public byte[]? StringDescriptor(int index)
    {
        if (index == 0) return [4, 3, 0x09, 0x04];
        if (index >= _strings.Length) return null;
        byte[] s = Encoding.Unicode.GetBytes(_strings[index]);
        return [(byte)(2 + s.Length), 3, .. s];
    }

    /// <summary>Host played audio to a Render cable's OUT endpoint.</summary>
    public void OutData(byte ep, ReadOnlySpan<byte> pcm)
    {
        if (_endpointToCable.TryGetValue(ep, out int i))
            Cables[i].Write(MemoryMarshal.Cast<byte, short>(pcm));
    }

    /// <summary>Host is recording a Capture cable's IN endpoint.</summary>
    public void InData(byte ep, Span<byte> pcm)
    {
        if (_endpointToCable.TryGetValue(ep, out int i))
            Cables[i].Read(MemoryMarshal.Cast<byte, short>(pcm));
        else
            pcm.Clear();
    }

    // Clock-source class requests (sampling frequency, validity)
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
