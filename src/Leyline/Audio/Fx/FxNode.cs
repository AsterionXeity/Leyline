using Leyline.Models;

namespace Leyline.Audio.Fx;

/// <summary>
/// The real-time half of one effect. <see cref="Process"/> runs on the audio thread: it never locks, allocates or
/// calls Windows. Settings are read from the node's model each slice and glide toward their new value (about 20 ms),
/// and bypass, add and remove crossfade over 10 ms, so moving a control never clicks.
/// </summary>
public abstract class FxNode : IDisposable
{
    public const int SampleRate = 48000;
    public const int MaxSliceFrames = 512;

    private const float SmoothSeconds = 0.020f;
    private const float FadeSeconds = 0.010f;

    private readonly float[] _target;
    private readonly FxParam[] _defs;
    private float _fade;
    private bool _dirty = true;

    /// <summary>Current (smoothed) settings, indexed like the effect's params.</summary>
    protected readonly float[] P;

    public FxNodeModel Model { get; }

    /// <summary>Set when the node was removed from the chain: it fades out, then the chain drops it.</summary>
    public volatile bool Leaving;

    /// <summary>Frames per settings update. Smaller glides smoother; plugins prefer bigger blocks.</summary>
    protected virtual int SliceFrames => 32;

    protected FxNode(FxNodeModel model)
    {
        Model = model;
        _defs = model.Info?.Params ?? [];
        _target = model.Values;                 // made once, never replaced
        P = (float[])_target.Clone();
    }

    /// <summary>True once a bypassed or removed node has fully faded out.</summary>
    public bool IsSilent => _fade <= 0f && (Leaving || Model.Bypassed);

    public void Process(Span<float> buffer, int frames, Span<float> dryScratch)
    {
        int slice = SliceFrames;
        float smoothA = MathF.Exp(-slice / (SmoothSeconds * SampleRate));
        float fadeStep = slice / (FadeSeconds * SampleRate);

        for (int start = 0; start < frames; start += slice)
        {
            int n = Math.Min(slice, frames - start);

            bool changed = _dirty;
            _dirty = false;
            for (int i = 0; i < P.Length; i++)
            {
                float t = _target[i];
                float cur = P[i];
                if (cur == t) continue;
                var def = _defs[i];
                float next = def.Smooth ? t + (cur - t) * smoothA : t;
                if (MathF.Abs(next - t) <= (def.Max - def.Min) * 1e-5f) next = t;
                P[i] = next;
                changed = true;
            }
            if (changed) OnParamsChanged();

            float goal = Leaving || Model.Bypassed ? 0f : 1f;
            float f0 = _fade;
            float f1 = goal > f0 ? MathF.Min(goal, f0 + fadeStep) : MathF.Max(goal, f0 - fadeStep);
            _fade = f1;

            var s = buffer.Slice(start * 2, n * 2);
            if (f0 <= 0f && f1 <= 0f) continue;            // bypassed: leave the sound as it is
            if (f0 <= 0f) Reset();                          // coming back: start from clean state

            if (f0 >= 1f && f1 >= 1f)
            {
                ProcessSlice(s, n);
                continue;
            }

            var dry = dryScratch.Slice(0, n * 2);
            s.CopyTo(dry);
            ProcessSlice(s, n);
            for (int k = 0; k < n; k++)
            {
                float g = f0 + (f1 - f0) * (k + 1) / n;
                int j = k * 2;
                s[j] = dry[j] + (s[j] - dry[j]) * g;
                s[j + 1] = dry[j + 1] + (s[j + 1] - dry[j + 1]) * g;
            }
        }
    }

    /// <summary>Called when a setting moved, before the slice that uses it. Recompute coefficients here.</summary>
    protected virtual void OnParamsChanged() { }

    /// <summary>Clears filter and envelope state when the node comes back from bypass.</summary>
    protected virtual void Reset() { }

    /// <summary>Processes interleaved stereo in place.</summary>
    protected abstract void ProcessSlice(Span<float> s, int frames);

    public virtual void Dispose() { }

    // ---- helpers ----

    protected static float DbToLin(float db) => MathF.Pow(10f, db * 0.05f);

    protected static float LinToDb(float lin) => lin > 1e-6f ? 20f * MathF.Log10(lin) : -120f;

    /// <summary>One-pole coefficient for a time constant in milliseconds.</summary>
    protected static float Coeff(float ms) => MathF.Exp(-1f / (MathF.Max(0.01f, ms) * 0.001f * SampleRate));
}

/// <summary>A biquad (RBJ cookbook), transposed direct form II, in double for stable low-frequency filters.</summary>
public struct Biquad
{
    private double _b0, _b1, _b2, _a1, _a2;
    private double _z1, _z2;

    public float Process(float x)
    {
        double y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return (float)y;
    }

    public void Reset() { _z1 = 0; _z2 = 0; }

    public void SetPassThrough() { _b0 = 1; _b1 = _b2 = _a1 = _a2 = 0; }

    private void Set(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
    }

    private static (double cos, double alpha) Omega(float freq, float q)
    {
        double w0 = 2 * Math.PI * Math.Clamp(freq, 10f, FxNode.SampleRate * 0.49f) / FxNode.SampleRate;
        return (Math.Cos(w0), Math.Sin(w0) / (2 * Math.Max(0.05f, q)));
    }

    public void SetLowPass(float freq, float q)
    {
        var (c, al) = Omega(freq, q);
        Set((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + al, -2 * c, 1 - al);
    }

    public void SetHighPass(float freq, float q)
    {
        var (c, al) = Omega(freq, q);
        Set((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + al, -2 * c, 1 - al);
    }

    /// <summary>Band-pass with 0 dB peak gain.</summary>
    public void SetBandPass(float freq, float q)
    {
        var (c, al) = Omega(freq, q);
        Set(al, 0, -al, 1 + al, -2 * c, 1 - al);
    }

    public void SetPeak(float freq, float q, float gainDb)
    {
        double a = Math.Pow(10, gainDb / 40.0);
        var (c, al) = Omega(freq, q);
        Set(1 + al * a, -2 * c, 1 - al * a, 1 + al / a, -2 * c, 1 - al / a);
    }

    public void SetLowShelf(float freq, float gainDb)
    {
        double a = Math.Pow(10, gainDb / 40.0);
        var (c, al) = Omega(freq, 0.707f);
        double t = 2 * Math.Sqrt(a) * al;
        Set(a * ((a + 1) - (a - 1) * c + t), 2 * a * ((a - 1) - (a + 1) * c), a * ((a + 1) - (a - 1) * c - t),
            (a + 1) + (a - 1) * c + t, -2 * ((a - 1) + (a + 1) * c), (a + 1) + (a - 1) * c - t);
    }

    public void SetHighShelf(float freq, float gainDb)
    {
        double a = Math.Pow(10, gainDb / 40.0);
        var (c, al) = Omega(freq, 0.707f);
        double t = 2 * Math.Sqrt(a) * al;
        Set(a * ((a + 1) + (a - 1) * c + t), -2 * a * ((a - 1) + (a + 1) * c), a * ((a + 1) + (a - 1) * c - t),
            (a + 1) - (a - 1) * c + t, 2 * ((a - 1) - (a + 1) * c), (a + 1) - (a - 1) * c - t);
    }
}
