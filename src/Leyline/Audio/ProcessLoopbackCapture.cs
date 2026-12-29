using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Leyline.Audio;

/// <summary>
/// Captures audio directly from a specific Windows Process ID (and its child processes)
/// using Windows 10 (2004+) / Windows 11 ActivateAudioInterfaceAsync with VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK.
/// </summary>
public sealed unsafe class ProcessLoopbackCapture : IWaveIn
{
    private const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private uint _targetProcessId;
    private readonly string _targetProcessName;
    private volatile bool _isCapturing;
    private Thread? _captureThread;
    private WaveFormat _waveFormat;

    public WaveFormat WaveFormat
    {
        get => _waveFormat;
        set => _waveFormat = value;
    }

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public ProcessLoopbackCapture(uint processId, string processName = "")
    {
        _targetProcessId = processId;
        _targetProcessName = processName;
        _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    }

    public void StartRecording()
    {
        if (_isCapturing) return;
        _isCapturing = true;
        _captureThread = new Thread(CaptureThreadLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = $"Leyline-ProcLoopback-{_targetProcessId}"
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    public void StopRecording()
    {
        _isCapturing = false;
        try
        {
            _captureThread?.Join(500);
        }
        catch { }
    }

    private uint ResolveCurrentProcessId()
    {
        if (_targetProcessId != 0)
        {
            try
            {
                using var p = Process.GetProcessById((int)_targetProcessId);
                if (!p.HasExited) return _targetProcessId;
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(_targetProcessName))
        {
            try
            {
                var procs = Process.GetProcessesByName(_targetProcessName);
                var active = procs.FirstOrDefault(p => !p.HasExited);
                if (active != null)
                {
                    _targetProcessId = (uint)active.Id;
                    return _targetProcessId;
                }
            }
            catch { }
        }

        return _targetProcessId;
    }

    private void CaptureThreadLoop()
    {
        Exception? error = null;
        IntPtr audioClientPtr = IntPtr.Zero;
        IntPtr captureClientPtr = IntPtr.Zero;
        IntPtr eventHandle = IntPtr.Zero;

        try
        {
            uint pid = ResolveCurrentProcessId();
            if (pid == 0)
                throw new InvalidOperationException("The app to record isn't running.");

            // Prepare WAVEFORMATEX for 48000 Hz, 2-channel 32-bit IEEE Float
            WaveFormatExFloat fmt = new()
            {
                FormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
                Channels = 2,
                SamplesPerSec = 48000,
                BitsPerSample = 32,
                BlockAlign = 8,
                AvgBytesPerSec = 48000 * 8,
                ExtraSize = 0
            };

            // IAudioClient::Initialize (vtable slot 3)
            // AUDCLNT_SHAREMODE_SHARED = 0
            // AUDCLNT_STREAMFLAGS_LOOPBACK (0x00020000) | AUDCLNT_STREAMFLAGS_EVENTCALLBACK (0x00040000) | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM (0x80000000) | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY (0x08000000)
            const uint streamFlags = 0x00020000u | 0x00040000u | 0x80000000u | 0x08000000u;

            // Windows allows one recording of a process at a time, and answers E_UNEXPECTED while there is another: a
            // channel that restarts can be here before its old recording has closed
            void** acVtbl;
            for (int waitedMs = 0; ; waitedMs += 20)
            {
                audioClientPtr = ActivateProcessAudioClient(pid);
                // IAudioClient after IUnknown: 3 Initialize, 4 GetBufferSize, 5 GetStreamLatency, 6 GetCurrentPadding,
                // 7 IsFormatSupported, 8 GetMixFormat, 9 GetDevicePeriod, 10 Start, 11 Stop, 12 Reset,
                // 13 SetEventHandle, 14 GetService
                acVtbl = *(void***)audioClientPtr;
                var initialize = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, long, long, WaveFormatExFloat*, IntPtr, int>)acVtbl[3];
                int hr = initialize(audioClientPtr, 0, streamFlags, 200_000, 0, &fmt, IntPtr.Zero);
                if (!_isCapturing)
                    return;
                if (hr != unchecked((int)0x8000FFFF) || waitedMs >= 3000)
                {
                    Check(hr, "IAudioClient.Initialize");
                    break;
                }
                Marshal.Release(audioClientPtr);
                audioClientPtr = IntPtr.Zero;
                Thread.Sleep(20);
            }

            eventHandle = CreateEventW(IntPtr.Zero, false, false, null);
            var setEventHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)acVtbl[13];
            Check(setEventHandle(audioClientPtr, eventHandle), "IAudioClient.SetEventHandle");

            Guid iidCapture = IID_IAudioCaptureClient;
            var getService = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)acVtbl[14];
            Check(getService(audioClientPtr, &iidCapture, out captureClientPtr), "IAudioClient.GetService");

            var start = (delegate* unmanaged[Stdcall]<IntPtr, int>)acVtbl[10];
            var stop = (delegate* unmanaged[Stdcall]<IntPtr, int>)acVtbl[11];

            Check(start(audioClientPtr), "IAudioClient.Start");

            void** capVtbl = *(void***)captureClientPtr;
            var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, out byte*, out uint, out uint, out ulong, out ulong, int>)capVtbl[3];
            var releaseBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)capVtbl[4];
            var getNextPacketSize = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)capVtbl[5];

            byte[] managedBuf = new byte[48000];

            while (_isCapturing)
            {
                WaitForSingleObject(eventHandle, 50);

                while (_isCapturing)
                {
                    Check(getNextPacketSize(captureClientPtr, out uint packetLength), "IAudioCaptureClient.GetNextPacketSize");
                    if (packetLength == 0)
                        break;

                    Check(getBuffer(captureClientPtr, out byte* dataPtr, out uint framesAvailable, out uint flags, out _, out _), "IAudioCaptureClient.GetBuffer");

                    int bytesToCopy = (int)(framesAvailable * 8);
                    if (bytesToCopy > 0)
                    {
                        if (managedBuf.Length < bytesToCopy)
                            managedBuf = new byte[bytesToCopy * 2];

                        if ((flags & 0x2) != 0 || dataPtr == null) // AUDCLNT_BUFFERFLAGS_SILENT
                        {
                            Array.Clear(managedBuf, 0, bytesToCopy);
                        }
                        else
                        {
                            Marshal.Copy((IntPtr)dataPtr, managedBuf, 0, bytesToCopy);
                        }

                        DataAvailable?.Invoke(this, new WaveInEventArgs(managedBuf, bytesToCopy));
                    }

                    Check(releaseBuffer(captureClientPtr, framesAvailable), "IAudioCaptureClient.ReleaseBuffer");
                }
            }

            stop(audioClientPtr);
        }
        catch (Exception ex)
        {
            error = ex;
            _isCapturing = false;   // so that StartRecording can try again
        }
        finally
        {
            if (captureClientPtr != IntPtr.Zero) Marshal.Release(captureClientPtr);
            if (audioClientPtr != IntPtr.Zero) Marshal.Release(audioClientPtr);
            if (eventHandle != IntPtr.Zero) CloseHandle(eventHandle);
            RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        }
    }

    private static void Check(int hr, string call)
    {
        if (hr < 0)
            throw new COMException($"{call} failed (0x{hr:X8}).", hr);
    }

    private static IntPtr ActivateProcessAudioClient(uint processId)
    {
        // On the heap and counted: Windows still releases it after it has signalled the event, when this method may
        // have returned already (on the stack, that crashed the app inside MMDevApi.dll)
        var state = (ActivationCompletionState*)NativeMemory.Alloc((nuint)sizeof(ActivationCompletionState));
        *state = new ActivationCompletionState
        {
            Vtbl = CompletionHandlerVtbl,
            RefCount = 1,
            CompletionEvent = CreateEventW(IntPtr.Zero, true, false, null)
        };

        try
        {
            AudioClientActivationParams activationParams = new()
            {
                ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                TargetProcessId = processId,
                ProcessLoopbackMode = 0 // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            };

            PropVariant activatePropVar = new()
            {
                Vt = 65, // VT_BLOB
                BlobSize = (uint)sizeof(AudioClientActivationParams),
                BlobData = (IntPtr)(&activationParams)
            };

            Guid iidAudioClient = IID_IAudioClient;
            Check(ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iidAudioClient,
                &activatePropVar,
                (IntPtr)state,
                out IntPtr asyncOpPtr), "ActivateAudioInterfaceAsync");

            try
            {
                if (WaitForSingleObject(state->CompletionEvent, 3000) != 0)
                    throw new TimeoutException("Windows didn't answer the request to record the app.");

                void** opVtbl = *(void***)asyncOpPtr;
                var getActivateResult = (delegate* unmanaged[Stdcall]<IntPtr, out int, out IntPtr, int>)opVtbl[3];
                Check(getActivateResult(asyncOpPtr, out int activateHr, out IntPtr activatedInterface), "GetActivateResult");
                Check(activateHr, "Activating process loopback");
                return activatedInterface;
            }
            finally
            {
                Marshal.Release(asyncOpPtr);
            }
        }
        finally
        {
            ReleaseCompletionState(state);
        }
    }

    private static readonly IntPtr* CompletionHandlerVtbl = CreateCompletionVtbl();

    private static IntPtr* CreateCompletionVtbl()
    {
        IntPtr* vtbl = (IntPtr*)NativeMemory.AllocZeroed(4, (nuint)sizeof(IntPtr));
        vtbl[0] = (IntPtr)(delegate* unmanaged[Stdcall]<ActivationCompletionState*, Guid*, void**, int>)&Completion_QueryInterface;
        vtbl[1] = (IntPtr)(delegate* unmanaged[Stdcall]<ActivationCompletionState*, uint>)&Completion_AddRef;
        vtbl[2] = (IntPtr)(delegate* unmanaged[Stdcall]<ActivationCompletionState*, uint>)&Completion_Release;
        vtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<ActivationCompletionState*, IntPtr, int>)&Completion_ActivateCompleted;
        return vtbl;
    }

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_ICompletionHandler = new("41D949AB-9862-444A-80F6-C261334DA5EB");
    private static readonly Guid IID_IAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Completion_QueryInterface(ActivationCompletionState* thisPtr, Guid* iid, void** ppv)
    {
        if (*iid == IID_IUnknown || *iid == IID_ICompletionHandler || *iid == IID_IAgileObject)
        {
            Interlocked.Increment(ref thisPtr->RefCount);
            *ppv = thisPtr;
            return 0;
        }
        *ppv = null;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Completion_AddRef(ActivationCompletionState* thisPtr) => Interlocked.Increment(ref thisPtr->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Completion_Release(ActivationCompletionState* thisPtr) => ReleaseCompletionState(thisPtr);

    private static uint ReleaseCompletionState(ActivationCompletionState* state)
    {
        uint left = Interlocked.Decrement(ref state->RefCount);
        if (left == 0)
        {
            CloseHandle(state->CompletionEvent);
            NativeMemory.Free(state);
        }
        return left;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Completion_ActivateCompleted(ActivationCompletionState* thisPtr, IntPtr activateOperation)
    {
        if (thisPtr->CompletionEvent != IntPtr.Zero)
            SetEvent(thisPtr->CompletionEvent);
        return 0;
    }

    public void Dispose() => StopRecording();

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        PropVariant* activationParams,
        IntPtr completionHandler,
        out IntPtr activationOperation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationCompletionState
    {
        public IntPtr* Vtbl;
        public uint RefCount;
        public IntPtr CompletionEvent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint BlobSize;
        public uint Padding;
        public IntPtr BlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatExFloat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }
}
