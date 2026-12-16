using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Leyline.Audio.Fx;
using Leyline.ViewModels;

namespace Leyline.Models;

/// <summary>
/// One effect in a channel's chain: its type (a key in <see cref="FxCatalog"/>), whether it is bypassed, and its
/// settings. The audio thread reads <see cref="Values"/> and <see cref="Bypassed"/> directly: the array is made once
/// and never replaced, and a float or bool write is atomic, so no lock is needed.
/// </summary>
public sealed class FxNodeModel : ObservableObject
{
    private bool _bypassed;
    private float[]? _values;
    private Dictionary<string, float>? _pendingParams;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Type { get; set; } = FxCatalog.Passthrough;

    public bool Bypassed
    {
        get => _bypassed;
        set
        {
            if (SetProperty(ref _bypassed, value))
                OnPropertyChanged(nameof(IsOn));
        }
    }

    /// <summary>The opposite of <see cref="Bypassed"/>, for an on/off checkbox.</summary>
    [JsonIgnore]
    public bool IsOn
    {
        get => !_bypassed;
        set => Bypassed = !value;
    }

    /// <summary>Saved settings by key. Unknown keys are ignored; missing ones take the effect's default.</summary>
    public Dictionary<string, float> Params
    {
        get
        {
            if (_values == null)
                return _pendingParams ?? new Dictionary<string, float>();
            var defs = Info?.Params ?? [];
            var dict = new Dictionary<string, float>(defs.Length);
            for (int i = 0; i < defs.Length; i++)
                dict[defs[i].Key] = _values[i];
            return dict;
        }
        set
        {
            _pendingParams = value;
            if (_values != null && value != null)
            {
                var defs = Info?.Params ?? [];
                for (int i = 0; i < defs.Length; i++)
                    if (value.TryGetValue(defs[i].Key, out float v))
                        _values[i] = defs[i].Clamp(v);
            }
        }
    }

    /// <summary>The plugin this node hosts, for a VST node.</summary>
    public VstSlotModel? Vst { get; set; }

    [JsonIgnore]
    public FxEffectInfo? Info => FxCatalog.Find(Type);

    /// <summary>Current settings, indexed like <see cref="FxEffectInfo.Params"/>.</summary>
    [JsonIgnore]
    public float[] Values => _values ??= ResolveValues();

    [JsonIgnore]
    public string DisplayName => Type == FxCatalog.Vst && Vst != null && !string.IsNullOrWhiteSpace(Vst.PluginName)
        ? Vst.PluginName
        : Info?.Name ?? Type;

    public float Get(string key)
    {
        int i = IndexOf(key);
        return i < 0 ? 0f : Values[i];
    }

    public void Set(string key, float value)
    {
        int i = IndexOf(key);
        if (i < 0) return;
        float v = Info!.Params[i].Clamp(value);
        if (Values[i] == v) return;
        Values[i] = v;
        OnPropertyChanged(nameof(Values));
    }

    public int IndexOf(string key)
    {
        var defs = Info?.Params;
        if (defs == null) return -1;
        for (int i = 0; i < defs.Length; i++)
            if (defs[i].Key == key) return i;
        return -1;
    }

    private float[] ResolveValues()
    {
        var defs = Info?.Params ?? [];
        var values = new float[defs.Length];
        for (int i = 0; i < defs.Length; i++)
        {
            values[i] = defs[i].Default;
            if (_pendingParams != null && _pendingParams.TryGetValue(defs[i].Key, out float v))
                values[i] = defs[i].Clamp(v);
        }
        return values;
    }

    public static FxNodeModel Create(string type, params (string Key, float Value)[] settings)
    {
        var node = new FxNodeModel { Type = type };
        foreach (var (key, value) in settings)
            node.Set(key, value);
        return node;
    }
}

/// <summary>A channel's (or a master bus's) ordered effect chain.</summary>
public sealed class FxChainModel : ObservableObject
{
    private bool _bypassed;
    private float _outputPan;
    private bool _outputInvert;
    private ObservableCollection<FxNodeModel> _nodes = new();

    public ObservableCollection<FxNodeModel> Nodes
    {
        get => _nodes;
        set => SetProperty(ref _nodes, value ?? new());
    }

    /// <summary>Bypasses the whole chain.</summary>
    public bool Bypassed
    {
        get => _bypassed;
        set => SetProperty(ref _bypassed, value);
    }

    /// <summary>Balance after the chain, -1 (left) to +1 (right).</summary>
    public float OutputPan
    {
        get => _outputPan;
        set => SetProperty(ref _outputPan, Math.Clamp(value, -1f, 1f));
    }

    /// <summary>Flips the polarity of the chain's output.</summary>
    public bool OutputInvert
    {
        get => _outputInvert;
        set => SetProperty(ref _outputInvert, value);
    }

    [JsonIgnore]
    public int ActiveCount => Bypassed ? 0 : Nodes.Count(n => !n.Bypassed && n.Type != FxCatalog.Passthrough);

    /// <summary>
    /// Builds a chain from the settings Leyline used before the effects rack: gate, EQ, compressor and limiter (each
    /// only if it was on, with its values), then the VST slots.
    /// </summary>
    public static FxChainModel FromLegacy(DspChainModel? dsp, IEnumerable<VstSlotModel>? vstSlots)
    {
        var chain = new FxChainModel();
        foreach (var node in LegacyNodes(dsp, vstSlots))
            chain.Nodes.Add(node);
        return chain;
    }

    /// <summary>Replaces this chain's nodes with one of the old built-in presets ("broadcast", "reset", ...).</summary>
    public void ApplyPreset(string presetKey)
    {
        var dsp = new DspChainModel();
        dsp.ApplyPreset(presetKey);
        var vsts = Nodes.Where(n => n.Type == FxCatalog.Vst).ToList();
        Nodes.Clear();
        foreach (var node in LegacyNodes(dsp, null))
            Nodes.Add(node);
        foreach (var vst in vsts)
            Nodes.Add(vst);
        Bypassed = false;
    }

    private static IEnumerable<FxNodeModel> LegacyNodes(DspChainModel? dsp, IEnumerable<VstSlotModel>? vstSlots)
    {
        if (dsp != null)
        {
            if (dsp.GateEnabled)
                yield return FxNodeModel.Create(FxCatalog.Gate,
                    ("threshold", dsp.GateThresholdDb), ("attack", dsp.GateAttackMs), ("release", dsp.GateReleaseMs));
            if (dsp.EqEnabled)
                yield return FxNodeModel.Create(FxCatalog.Eq,
                    ("low", dsp.EqLowGainDb), ("mid", dsp.EqMidGainDb), ("high", dsp.EqHighGainDb));
            if (dsp.CompEnabled)
                yield return FxNodeModel.Create(FxCatalog.Compressor,
                    ("threshold", dsp.CompThresholdDb), ("ratio", dsp.CompRatio), ("attack", dsp.CompAttackMs),
                    ("release", dsp.CompReleaseMs), ("makeup", dsp.CompMakeupGainDb), ("knee", 0f));
        }

        if (vstSlots != null)
        {
            foreach (var slot in vstSlots)
            {
                var node = FxNodeModel.Create(FxCatalog.Vst, ("mix", slot.WetMix * 100f));
                node.Vst = slot;
                node.Bypassed = !slot.IsEnabled;
                yield return node;
            }
        }

        // The old limiter always ran last, after the plugins.
        if (dsp != null && dsp.LimiterEnabled)
            yield return FxNodeModel.Create(FxCatalog.Limiter, ("ceiling", dsp.LimiterCeilingDb));
    }
}
