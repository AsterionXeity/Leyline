using System.Runtime.InteropServices;
using Leyline.Models;
using Leyline.Services;

namespace Leyline.Audio.Fx;

/// <summary>
/// RNNoise (Xiph.Org, BSD; native\rnnoise in the repository), loaded from rnnoise.dll next to Leyline.exe. It takes
/// 48 kHz mono frames of <see cref="FrameSize"/> samples on the 16-bit scale and holds one frame back to look ahead.
/// </summary>
internal static unsafe partial class RnNoise
{
    private const string Dll = "rnnoise";

    public const int FrameSize = 480;

    [LibraryImport(Dll, EntryPoint = "rnnoise_create")]
    public static partial IntPtr Create(IntPtr model);

    [LibraryImport(Dll, EntryPoint = "rnnoise_destroy")]
    public static partial void Destroy(IntPtr state);

    /// <summary>Denoises one frame and returns how likely it holds a voice (0..1).</summary>
    [LibraryImport(Dll, EntryPoint = "rnnoise_process_frame")]
    public static partial float ProcessFrame(IntPtr state, float* output, float* input);
}

/// <summary>
/// strength, voice gate, hold. Removes steady background noise with RNNoise, one denoiser per side (one for both
/// when the two sides carry the same signal, as a mic does). Adds <see cref="LatencyFrames"/> of delay: RNNoise's
/// own frame of look-ahead plus one frame to collect the audio into RNNoise's fixed-size frames. The dry signal is
/// delayed the same, so a strength below 100 % blends without combing. The optional voice gate also silences the
/// channel when the model hears no voice.
/// </summary>
public sealed unsafe class NoiseSuppressionNode : FxNode
{
    private const int N = RnNoise.FrameSize;
    private const float Scale = 32768f;

    /// <summary>The delay this effect adds: about 30 ms.</summary>
    public const int LatencyFrames = 3 * N;

    // Native buffers: RNNoise is handed raw pointers, so nothing is pinned or copied per call.
    private readonly float* _inL, _inR, _outL, _outR;
    private readonly float[] _dryL = new float[LatencyFrames], _dryR = new float[LatencyFrames];
    private readonly IntPtr _stateL, _stateR;
    private int _pos, _dryPos;
    private bool _identical = true;
    private float _vad;
    private int _holdLeft;
    private float _gate = 1f;
    private bool _disposed;

    /// <summary>Why the effect does nothing, when rnnoise.dll could not be loaded.</summary>
    public string Error { get; } = string.Empty;

    public bool IsLoaded => _stateL != IntPtr.Zero && _stateR != IntPtr.Zero;

    public NoiseSuppressionNode(FxNodeModel model) : base(model)
    {
        _inL = Alloc(); _inR = Alloc(); _outL = Alloc(); _outR = Alloc();
        try
        {
            _stateL = RnNoise.Create(IntPtr.Zero);
            _stateR = RnNoise.Create(IntPtr.Zero);
            if (!IsLoaded) Error = "RNNoise could not start.";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Error = "rnnoise.dll is missing or damaged. Reinstall Leyline.";
            LeylineDriverService.Log($"Noise Suppression: could not load rnnoise.dll: {ex.Message}");
        }
    }

    private static float* Alloc() => (float*)NativeMemory.AllocZeroed(N, sizeof(float));

    protected override void Reset()
    {
        new Span<float>(_inL, N).Clear();
        new Span<float>(_inR, N).Clear();
        new Span<float>(_outL, N).Clear();
        new Span<float>(_outR, N).Clear();
        Array.Clear(_dryL);
        Array.Clear(_dryR);
        _identical = true;
        _gate = 1f;
        _holdLeft = 0;
    }

    protected override void ProcessSlice(Span<float> s, int frames)
    {
        if (!IsLoaded || _disposed) return;

        float strength = P[0] * 0.01f;
        float gateThreshold = P[1] * 0.01f;
        int holdFrames = (int)(P[2] * 0.001f * SampleRate);
        bool gateOn = gateThreshold > 0.001f;
        const float openA = 0.9583f;        // about 0.5 ms: opens fast so the first syllable isn't lost
        const float closeA = 0.99948f;      // about 40 ms: closes gently

        for (int k = 0; k < frames; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            if (l != r) _identical = false;

            // Out: what RNNoise made of the frame before last, against the dry input from the same moment.
            float wetL = _outL[_pos], wetR = _outR[_pos];
            float dryL = _dryL[_dryPos], dryR = _dryR[_dryPos];
            _dryL[_dryPos] = l;
            _dryR[_dryPos] = r;
            if (++_dryPos == LatencyFrames) _dryPos = 0;

            _inL[_pos] = l * Scale;
            _inR[_pos] = r * Scale;

            if (gateOn)
            {
                bool open = _vad >= gateThreshold || _holdLeft > 0;
                if (_holdLeft > 0) _holdLeft--;
                float goal = open ? 1f : 0f;
                _gate = goal + (_gate - goal) * (goal > _gate ? openA : closeA);
            }
            else
            {
                _gate = 1f;
            }

            float outL = (dryL + (wetL / Scale - dryL) * strength) * _gate;
            float outR = (dryR + (wetR / Scale - dryR) * strength) * _gate;
            s[j] = outL;
            s[j + 1] = outR;

            if (++_pos == N)
            {
                _pos = 0;
                RunFrame(holdFrames);
            }
        }
    }

    private void RunFrame(int holdFrames)
    {
        // The out buffers were read to the end over this frame; RNNoise refills them for the next one.
        float vad = RnNoise.ProcessFrame(_stateL, _outL, _inL);
        if (_identical)
            new Span<float>(_outL, N).CopyTo(new Span<float>(_outR, N));
        else
            vad = MathF.Max(vad, RnNoise.ProcessFrame(_stateR, _outR, _inR));
        _identical = true;

        // The verdict is about audio that plays one frame later (RNNoise's look-ahead), close enough for a gate.
        _vad = vad;
        if (vad >= P[1] * 0.01f) _holdLeft = holdFrames;
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stateL != IntPtr.Zero) RnNoise.Destroy(_stateL);
        if (_stateR != IntPtr.Zero) RnNoise.Destroy(_stateR);
        NativeMemory.Free(_inL); NativeMemory.Free(_inR);
        NativeMemory.Free(_outL); NativeMemory.Free(_outR);
    }
}
