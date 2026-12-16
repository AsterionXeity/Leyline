using System.IO;
using Leyline.Models;
using Leyline.Services;
using Leyline.Vst;

namespace Leyline.Audio.Fx;

// Param indexes below follow the order each effect lists its params in FxCatalog.

public sealed class PassthroughNode(FxNodeModel m) : FxNode(m)
{
    protected override void ProcessSlice(Span<float> s, int frames) { }
}

/// <summary>gain, pan, mono, phase</summary>
public sealed class GainNode(FxNodeModel m) : FxNode(m)
{
    private float _gl = 1f, _gr = 1f;

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float g = DbToLin(P[0]);
        float pan = P[1];
        float mono = P[2];
        float sign = 1f - 2f * P[3];               // glides through zero, so flipping polarity never clicks
        float tl = g * (pan > 0f ? 1f - pan : 1f) * sign;
        float tr = g * (pan < 0f ? 1f + pan : 1f) * sign;
        float gl = _gl, gr = _gr;
        float dl = (tl - gl) / n, dr = (tr - gr) / n;
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            if (mono > 0f)
            {
                float mid = (l + r) * 0.5f;
                l += (mid - l) * mono;
                r += (mid - r) * mono;
            }
            gl += dl; gr += dr;
            s[j] = l * gl;
            s[j + 1] = r * gr;
        }
        _gl = tl; _gr = tr;
    }
}

/// <summary>threshold, release, range, attack, hold</summary>
public sealed class GateNode(FxNodeModel m) : FxNode(m)
{
    private float _det, _gain;
    private bool _open;
    private int _holdLeft;

    protected override void Reset() { _det = 0f; _gain = 0f; _open = false; _holdLeft = 0; }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float openAt = DbToLin(P[0]);
        float closeAt = openAt * 0.708f;            // 3 dB of hysteresis so the gate doesn't chatter
        float floor = P[2] <= -79.5f ? 0f : DbToLin(P[2]);
        float atk = Coeff(P[3]), rel = Coeff(P[1]), detRel = Coeff(10f);
        int hold = (int)(P[4] * 0.001f * SampleRate);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float lvl = MathF.Max(MathF.Abs(s[j]), MathF.Abs(s[j + 1]));
            _det = MathF.Max(lvl, _det * detRel);
            if (_det >= openAt) { _open = true; _holdLeft = hold; }
            else if (_det < closeAt)
            {
                if (_holdLeft > 0) _holdLeft--;
                else _open = false;
            }
            float target = _open ? 1f : floor;
            float c = target > _gain ? atk : rel;
            _gain = target + (_gain - target) * c;
            s[j] *= _gain;
            s[j + 1] *= _gain;
        }
    }
}

/// <summary>threshold, ratio, makeup, attack, release, knee, mix</summary>
public sealed class CompressorNode(FxNodeModel m) : FxNode(m)
{
    private float _envDb = -120f;

    protected override void Reset() => _envDb = -120f;

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float thr = P[0], slope = 1f / MathF.Max(1f, P[1]) - 1f, makeup = P[2], knee = P[5], mix = P[6] * 0.01f;
        float atk = Coeff(P[3]), rel = Coeff(P[4]);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float inDb = LinToDb(MathF.Max(MathF.Abs(s[j]), MathF.Abs(s[j + 1])));
            _envDb = inDb + (_envDb - inDb) * (inDb > _envDb ? atk : rel);
            float over = _envDb - thr;
            float gr;
            if (knee > 0f && 2f * MathF.Abs(over) <= knee)
            {
                float x = over + knee * 0.5f;
                gr = slope * x * x / (2f * knee);
            }
            else gr = over > 0f ? slope * over : 0f;
            float g = DbToLin(gr + makeup);
            float f = 1f - mix + mix * g;
            s[j] *= f;
            s[j + 1] *= f;
        }
    }
}

/// <summary>ceiling, drive, release</summary>
public sealed class LimiterNode(FxNodeModel m) : FxNode(m)
{
    private float _gain = 1f;

    protected override void Reset() => _gain = 1f;

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float ceiling = DbToLin(P[0]);
        float drive = DbToLin(P[1]);
        float rel = Coeff(P[2]);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j] * drive, r = s[j + 1] * drive;
            float peak = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            float want = peak > ceiling ? ceiling / peak : 1f;
            _gain = want < _gain ? want : want + (_gain - want) * rel;
            s[j] = Math.Clamp(l * _gain, -ceiling, ceiling);
            s[j + 1] = Math.Clamp(r * _gain, -ceiling, ceiling);
        }
    }
}

/// <summary>threshold, ratio, range (downward) or max boost (upward), attack, release</summary>
public sealed class ExpanderNode(FxNodeModel m, bool upward) : FxNode(m)
{
    private float _envDb = -120f;

    protected override void Reset() => _envDb = -120f;

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float thr = P[0], k1 = MathF.Max(1f, P[1]) - 1f, limit = P[2];
        float atk = Coeff(P[3]), rel = Coeff(P[4]);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float inDb = LinToDb(MathF.Max(MathF.Abs(s[j]), MathF.Abs(s[j + 1])));
            _envDb = inDb + (_envDb - inDb) * (inDb > _envDb ? atk : rel);
            float over = _envDb - thr;
            float gDb = upward
                ? (over > 0f ? MathF.Min(limit, over * k1) : 0f)
                : (over < 0f ? MathF.Max(-limit, over * k1) : 0f);
            if (gDb == 0f) continue;
            float g = DbToLin(gDb);
            s[j] *= g;
            s[j + 1] *= g;
        }
    }
}

/// <summary>threshold, range, frequency, mode, ratio, attack, release</summary>
public sealed class DeEsserNode(FxNodeModel m) : FxNode(m)
{
    private Biquad _side, _bandL, _bandR;
    private float _envDb = -120f;

    protected override void OnParamsChanged()
    {
        _side.SetBandPass(P[2], 1.4f);
        _bandL.SetBandPass(P[2], 1.0f);
        _bandR.SetBandPass(P[2], 1.0f);
    }

    protected override void Reset() { _side.Reset(); _bandL.Reset(); _bandR.Reset(); _envDb = -120f; }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float thr = P[0], range = P[1], split = P[3], slope = 1f - 1f / MathF.Max(1f, P[4]);
        float atk = Coeff(P[5]), rel = Coeff(P[6]);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            float sc = _side.Process((l + r) * 0.5f);
            float bl = _bandL.Process(l), br = _bandR.Process(r);
            float inDb = LinToDb(MathF.Abs(sc));
            _envDb = inDb + (_envDb - inDb) * (inDb > _envDb ? atk : rel);
            float over = _envDb - thr;
            if (over <= 0f) continue;
            float g = DbToLin(-MathF.Min(range, over * slope));
            float wideL = l * g, wideR = r * g;
            float splitL = l - bl * (1f - g), splitR = r - br * (1f - g);
            s[j] = wideL + (splitL - wideL) * split;
            s[j + 1] = wideR + (splitR - wideR) * split;
        }
    }
}

/// <summary>attack, sustain, mix</summary>
public sealed class TransientNode(FxNodeModel m) : FxNode(m)
{
    private float _fast, _slow, _tail, _gDb;
    private static readonly float FastAtk = Coeff(0.5f), FastRel = Coeff(50f);
    private static readonly float SlowAtk = Coeff(25f), SlowRel = Coeff(50f);
    private static readonly float TailAtk = Coeff(0.5f), TailRel = Coeff(250f);
    private static readonly float GainGlide = Coeff(1f);

    protected override void Reset() { _fast = _slow = _tail = 0f; _gDb = 0f; }

    private static float Follow(float env, float x, float atk, float rel) => x + (env - x) * (x > env ? atk : rel);

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float attack = P[0] * 0.12f, sustain = P[1] * 0.12f, mix = P[2] * 0.01f;   // ±100 % = ±12 dB
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float x = MathF.Max(MathF.Abs(s[j]), MathF.Abs(s[j + 1]));
            _fast = Follow(_fast, x, FastAtk, FastRel);
            _slow = Follow(_slow, x, SlowAtk, SlowRel);
            _tail = Follow(_tail, x, TailAtk, TailRel);
            float fastDb = LinToDb(_fast);
            float onset = Math.Clamp((fastDb - LinToDb(_slow)) / 9f, 0f, 1f);
            float body = Math.Clamp((LinToDb(_tail) - fastDb) / 9f, 0f, 1f);
            float want = attack * onset + sustain * body;
            _gDb = want + (_gDb - want) * GainGlide;
            float f = 1f - mix + mix * DbToLin(_gDb);
            s[j] *= f;
            s[j + 1] *= f;
        }
    }
}

/// <summary>low, mid, high, lowmid, presence, lowfreq, lowmidfreq, midfreq, presencefreq, highfreq, q</summary>
public sealed class EqNode(FxNodeModel m) : FxNode(m)
{
    private readonly Biquad[] _l = new Biquad[5];
    private readonly Biquad[] _r = new Biquad[5];

    protected override void OnParamsChanged()
    {
        float q = P[10];
        for (int c = 0; c < 2; c++)
        {
            var b = c == 0 ? _l : _r;
            b[0].SetLowShelf(P[5], P[0]);
            b[1].SetPeak(P[6], q, P[3]);
            b[2].SetPeak(P[7], q, P[1]);
            b[3].SetPeak(P[8], q, P[4]);
            b[4].SetHighShelf(P[9], P[2]);
        }
    }

    protected override void Reset()
    {
        for (int i = 0; i < 5; i++) { _l[i].Reset(); _r[i].Reset(); }
    }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            for (int i = 0; i < 5; i++)
            {
                l = _l[i].Process(l);
                r = _r[i].Process(r);
            }
            s[j] = l;
            s[j + 1] = r;
        }
    }
}

/// <summary>frequency, slope</summary>
public sealed class FilterNode(FxNodeModel m, bool highPass) : FxNode(m)
{
    private Biquad _l1, _l2, _r1, _r2;

    protected override void OnParamsChanged()
    {
        bool steep = P[1] > 0.5f;
        float q1 = steep ? 0.5412f : 0.7071f;
        if (highPass) { _l1.SetHighPass(P[0], q1); _r1.SetHighPass(P[0], q1); }
        else { _l1.SetLowPass(P[0], q1); _r1.SetLowPass(P[0], q1); }
        if (!steep) { _l2.SetPassThrough(); _r2.SetPassThrough(); }
        else if (highPass) { _l2.SetHighPass(P[0], 1.3066f); _r2.SetHighPass(P[0], 1.3066f); }
        else { _l2.SetLowPass(P[0], 1.3066f); _r2.SetLowPass(P[0], 1.3066f); }
    }

    protected override void Reset() { _l1.Reset(); _l2.Reset(); _r1.Reset(); _r2.Reset(); }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            s[j] = _l2.Process(_l1.Process(s[j]));
            s[j + 1] = _r2.Process(_r1.Process(s[j + 1]));
        }
    }
}

/// <summary>drive, mix, tone, output</summary>
public sealed class SaturatorNode(FxNodeModel m) : FxNode(m)
{
    private float _lpL, _lpR;

    protected override void Reset() { _lpL = _lpR = 0f; }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float d = DbToLin(P[0]);
        float norm = 1f / MathF.Sqrt(d);
        float mix = P[1] * 0.01f;
        float a = MathF.Exp(-2f * MathF.PI * P[2] / SampleRate);
        float outG = DbToLin(P[3]);
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            float wl = MathF.Tanh(l * d) * norm, wr = MathF.Tanh(r * d) * norm;
            _lpL = wl + (_lpL - wl) * a;
            _lpR = wr + (_lpR - wr) * a;
            s[j] = (l + (_lpL - l) * mix) * outG;
            s[j + 1] = (r + (_lpR - r) * mix) * outG;
        }
    }
}

/// <summary>bits, downsample, mix</summary>
public sealed class BitcrushNode(FxNodeModel m) : FxNode(m)
{
    private float _phase, _holdL, _holdR;

    protected override void Reset() { _phase = 0f; _holdL = _holdR = 0f; }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float levels = MathF.Pow(2f, P[0] - 1f);
        float inv = 1f / levels;
        float factor = MathF.Max(1f, P[1]);
        float mix = P[2] * 0.01f;
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            _phase += 1f;
            if (_phase >= factor)
            {
                _phase -= factor;
                _holdL = MathF.Round(l * levels) * inv;
                _holdR = MathF.Round(r * levels) * inv;
            }
            s[j] = l + (_holdL - l) * mix;
            s[j + 1] = r + (_holdR - r) * mix;
        }
    }
}

/// <summary>mode, drive, mix</summary>
public sealed class CommsNode(FxNodeModel m) : FxNode(m)
{
    private Biquad _hp1, _hp2, _lp1, _lp2, _peak;
    private float _extraDriveDb;

    protected override void OnParamsChanged()
    {
        int mode = (int)MathF.Round(P[0]);
        (float hp, float lp, float pf, float pq, float pg, float extra) = mode switch
        {
            1 => (500f, 2800f, 1800f, 1.0f, 6f, 6f),     // radio
            2 => (700f, 4500f, 1600f, 1.2f, 9f, 10f),    // megaphone
            3 => (80f, 600f, 300f, 1.0f, 5f, 0f),        // underwater
            _ => (300f, 3400f, 1500f, 1.0f, 3f, 0f),     // phone
        };
        _hp1.SetHighPass(hp, 0.5412f); _hp2.SetHighPass(hp, 1.3066f);
        _lp1.SetLowPass(lp, 0.5412f); _lp2.SetLowPass(lp, 1.3066f);
        _peak.SetPeak(pf, pq, pg);
        _extraDriveDb = extra;
    }

    protected override void Reset() { _hp1.Reset(); _hp2.Reset(); _lp1.Reset(); _lp2.Reset(); _peak.Reset(); }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        float d = DbToLin(P[1] + _extraDriveDb);
        float norm = DbToLin(4f) / MathF.Sqrt(d);         // band-limiting loses level: make some back
        float mix = P[2] * 0.01f;
        for (int k = 0; k < n; k++)
        {
            int j = k * 2;
            float l = s[j], r = s[j + 1];
            float x = (l + r) * 0.5f;                     // these devices are mono
            x = _peak.Process(_lp2.Process(_lp1.Process(_hp2.Process(_hp1.Process(x)))));
            float wet = MathF.Tanh(x * d) * norm;
            s[j] = l + (wet - l) * mix;
            s[j + 1] = r + (wet - r) * mix;
        }
    }
}

/// <summary>
/// mix. Hosts a VST2/VST3 plugin. The plugin is loaded when the node is built, on the UI thread, never on the audio
/// thread.
/// </summary>
public sealed class VstNode : FxNode
{
    public VstHostInstance? Host { get; }
    public string Error { get; } = string.Empty;

    protected override int SliceFrames => MaxSliceFrames;

    public VstNode(FxNodeModel model) : base(model)
    {
        var slot = model.Vst;
        if (slot == null || string.IsNullOrWhiteSpace(slot.PluginPath))
        {
            Error = "No plugin chosen.";
            return;
        }
        if (!File.Exists(slot.PluginPath) && !Directory.Exists(slot.PluginPath))
        {
            Error = $"Plugin not found: {slot.PluginPath}";
            return;
        }

        try
        {
            var host = new VstHostInstance(slot.PluginPath, SampleRate) { IsBypassed = false, WetMix = 1f };
            if (!host.IsLoaded)
            {
                Error = string.IsNullOrWhiteSpace(host.LastError) ? "The plugin did not load." : host.LastError;
                host.Dispose();
                return;
            }

            if (slot.Parameters.Count > 0)
            {
                var list = host.GetParameters();
                foreach (var kvp in slot.Parameters)
                {
                    var match = list.FirstOrDefault(p => p.Index == kvp.Key);
                    if (match != null)
                        host.SetParameter(match.Id, match.Index, kvp.Value);
                }
            }

            if (string.IsNullOrWhiteSpace(slot.PluginName))
                slot.PluginName = host.PluginName;
            Host = host;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            LeylineDriverService.Log($"VST node: could not load {slot.PluginPath}: {ex.Message}");
        }
    }

    protected override void ProcessSlice(Span<float> s, int n)
    {
        var host = Host;
        if (host == null || !host.IsLoaded) return;
        host.WetMix = P[0] * 0.01f;
        host.ProcessStereo(s, n);
    }

    public override void Dispose() => Host?.Dispose();
}
