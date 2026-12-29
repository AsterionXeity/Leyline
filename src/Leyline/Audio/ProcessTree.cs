using System.Runtime.InteropServices;

namespace Leyline.Audio;

/// <summary>Which process started which.</summary>
public static class ProcessTree
{
    /// <summary>
    /// The given processes without those that another one of them started (directly or through others). Windows records
    /// a process together with everything it started, so a launcher's recording already holds its game.
    /// </summary>
    public static List<uint> WithoutDescendants(IReadOnlyCollection<uint> pids)
    {
        if (pids.Count < 2)
            return pids.ToList();

        var parents = GetParents();
        return pids.Where(pid =>
        {
            var seen = new HashSet<uint> { pid };
            for (uint p = pid; parents.TryGetValue(p, out uint parent) && seen.Add(parent); p = parent)
                if (pids.Contains(parent))
                    return false;
            return true;
        }).ToList();
    }

    private static Dictionary<uint, uint> GetParents()
    {
        var parents = new Dictionary<uint, uint>();
        IntPtr snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1))
            return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                parents[entry.ProcessId] = entry.ParentProcessId;
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return parents;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
