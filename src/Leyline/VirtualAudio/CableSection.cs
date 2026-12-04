using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Leyline.VirtualAudio;

/// <summary>
/// The cables' audio rings in one shared-memory section, so the Leyline Audio service (which talks to Windows over
/// USB/IP) and the Leyline app (which mixes) read and write the same buffers with no copy through a pipe.
/// Layout: a 256-byte header, then per cable a 256-byte control block and a 1 s ring of 16-bit stereo samples.
/// Every ring has one producer and one consumer, so no lock spans the processes (see <see cref="VirtualCable"/>).
/// </summary>
public sealed unsafe class CableSection
{
    public const string GlobalName = @"Global\Leyline.Cables";
    /// <summary>When the service cannot create a Global object (run as a console app without the privilege).</summary>
    public const string LocalName = @"Local\Leyline.Cables";

    const uint Magic = 0x314C594C;   // "LYL1"
    const int Version = 1;
    public const int HeaderBytes = 256;
    public const int ControlBytes = 256;
    public const int RingSamples = VirtualCable.Rate * VirtualCable.Channels;   // 1 s
    public const int CableBytes = ControlBytes + RingSamples * sizeof(short);

    // Header offsets
    const int OffMagic = 0, OffVersion = 4, OffCount = 8, OffServiceBeat = 64, OffAppBeat = 128;

    // Read and write, everyone the service account allows; the logged-in user (INTERACTIVE) may read and write
    const string Sddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;LS)(A;;GA;;;OW)(A;;GRGW;;;IU)";

    readonly byte* _base;

    public int CableCount { get; }
    public string Name { get; }

    CableSection(byte* view, int cableCount, string name)
    {
        _base = view;
        CableCount = cableCount;
        Name = name;
    }

    static long SizeFor(int cableCount) => HeaderBytes + (long)cableCount * CableBytes;

    /// <summary>The control block and ring of a cable.</summary>
    public byte* Cable(int index) => _base + HeaderBytes + (long)index * CableBytes;

    /// <summary>Environment.TickCount64 of the last beat (the same clock in every process).</summary>
    public long ServiceHeartbeat
    {
        get => Volatile.Read(ref *(long*)(_base + OffServiceBeat));
        set => Volatile.Write(ref *(long*)(_base + OffServiceBeat), value);
    }

    public long AppHeartbeat
    {
        get => Volatile.Read(ref *(long*)(_base + OffAppBeat));
        set => Volatile.Write(ref *(long*)(_base + OffAppBeat), value);
    }

    /// <summary>The app beat within the last 3 s: someone is consuming the playback cables.</summary>
    public bool AppAlive => Environment.TickCount64 - AppHeartbeat < 3000;

    /// <summary>Service side: creates the section (or opens the one an app still holds open) and lays out the header.</summary>
    public static CableSection Create(int cableCount, Action<string> log)
    {
        foreach (string name in new[] { GlobalName, LocalName })
        {
            IntPtr sd = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(Sddl, 1, out sd, IntPtr.Zero))
                    throw new Win32Exception();
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
                long size = SizeFor(cableCount);
                IntPtr handle = CreateFileMappingW(new IntPtr(-1), ref sa, PAGE_READWRITE, (uint)(size >> 32), (uint)size, name);
                if (handle == IntPtr.Zero)
                {
                    log($"shared cables: {name} not created ({new Win32Exception().Message})");
                    continue;
                }
                byte* view = Map(handle, size);
                var section = new CableSection(view, cableCount, name);
                uint magic = *(uint*)(view + OffMagic);
                if (magic == Magic && (*(int*)(view + OffVersion) != Version || *(int*)(view + OffCount) != cableCount))
                    log($"shared cables: {name} is still held open with an older layout; the app must restart");
                *(int*)(view + OffVersion) = Version;
                *(int*)(view + OffCount) = cableCount;
                Volatile.Write(ref *(uint*)(view + OffMagic), Magic);
                log($"shared cables: {name} ({size / 1024} KB)");
                return section;
            }
            finally
            {
                if (sd != IntPtr.Zero) LocalFree(sd);
            }
        }
        throw new InvalidOperationException("The shared cable memory could not be created");
    }

    /// <summary>App side: opens the section the service made, or null when there is none (or its layout differs).</summary>
    public static CableSection? TryOpen(int cableCount)
    {
        foreach (string name in new[] { GlobalName, LocalName })
        {
            IntPtr handle = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, false, name);
            if (handle == IntPtr.Zero)
                continue;
            long size = SizeFor(cableCount);
            byte* view;
            try { view = Map(handle, HeaderBytes); }
            catch { CloseHandle(handle); continue; }
            bool fits = *(uint*)(view + OffMagic) == Magic && *(int*)(view + OffVersion) == Version && *(int*)(view + OffCount) == cableCount;
            UnmapViewOfFile((IntPtr)view);
            if (!fits)
            {
                CloseHandle(handle);
                continue;
            }
            // The handle and view stay open for the life of the process: the section must outlive a service restart
            return new CableSection(Map(handle, size), cableCount, name);
        }
        return null;
    }

    static byte* Map(IntPtr handle, long size)
    {
        IntPtr view = MapViewOfFile(handle, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, (UIntPtr)(ulong)size);
        if (view == IntPtr.Zero)
            throw new Win32Exception();
        return (byte*)view;
    }

    const uint PAGE_READWRITE = 0x04, FILE_MAP_WRITE = 0x02, FILE_MAP_READ = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileMappingW(IntPtr file, ref SECURITY_ATTRIBUTES sa, uint protect, uint sizeHigh, uint sizeLow, string name);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);

    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr bytes);

    [DllImport("kernel32")] static extern bool UnmapViewOfFile(IntPtr view);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr mem);

    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, int revision, out IntPtr sd, IntPtr size);
}
