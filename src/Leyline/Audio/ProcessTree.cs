using System.Runtime.InteropServices;

namespace Leyline.Audio;

/// <summary>The programs running at one moment, and which one started which.</summary>
public sealed class ProcessTree(IReadOnlyDictionary<uint, (string Name, uint Parent)> processes)
{
    /// <summary>
    /// The running processes of a program (name without .exe). Of a program that starts itself again for its parts, as
    /// browsers do, only the first one: Windows records a process together with everything it started.
    /// </summary>
    public List<uint> Find(string name)
    {
        var all = processes.Where(p => p.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();
        return WithoutDescendants(all);
    }

    /// <summary>
    /// The given processes without those that another one of them started (directly or through others): a launcher's
    /// recording already holds its game.
    /// </summary>
    public List<uint> WithoutDescendants(IReadOnlyCollection<uint> pids) =>
        pids.Where(pid => !pids.Any(other => other != pid && IsPartOf(pid, other))).ToList();

    /// <summary>Whether a process is the given one, or was started by it (directly or through others).</summary>
    public bool IsPartOf(uint pid, uint root)
    {
        var seen = new HashSet<uint>();
        for (uint p = pid; seen.Add(p); p = processes[p].Parent)
        {
            if (p == root)
                return true;
            if (!processes.ContainsKey(p))
                return false;
        }
        return false;
    }

    public static ProcessTree Read()
    {
        var processes = new Dictionary<uint, (string, uint)>();
        IntPtr snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                string name = entry.ExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? entry.ExeFile[..^4] : entry.ExeFile;
                processes[entry.ProcessId] = (name, entry.ParentProcessId);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return new ProcessTree(processes);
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
