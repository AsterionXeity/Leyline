using System.Runtime.InteropServices;

namespace Leyline.VirtualAudio;

/// <summary>
/// Keeps Windows' 1 ms timer on for this process. The cable streams run on 1 ms sleeps; without it each sleep lasts up
/// to 16 ms, so the audio moves in lumps that run a cable dry (stutter). Windows counts the request per process, so
/// the app and the Leyline Audio service each need their own.
/// </summary>
internal static class PreciseTimer
{
    public static void Enable()
    {
        timeBeginPeriod(1);
        // Windows 11 takes the 1 ms timer away from a program whose window is minimized or hidden, unless it opts out
        // (Windows 10 doesn't know this setting and refuses the call, which is fine)
        var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = IgnoreTimerResolution, StateMask = 0 };
        SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    }

    const int ProcessPowerThrottling = 4;
    const uint IgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);
}
