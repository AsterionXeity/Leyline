using System.Collections.Specialized;
using Leyline.Audio.Fx;
using Leyline.Models;

namespace Leyline.Audio;

/// <summary>
/// Runs a channel's (or master bus's) effect chain in the audio path.
///
/// The UI edits an <see cref="FxChainModel"/>; on every add, remove or reorder this class builds a new array of nodes
/// on the UI thread and publishes it with one reference write. The audio thread reads that reference once per block:
/// it never takes a lock, never allocates and never loads a plugin. Nodes that were removed fade out first, then are
/// dropped and disposed off the audio thread.
/// </summary>
public sealed class FxChainProcessor : IDisposable
{
    private const int MaxChunk = FxNode.MaxSliceFrames;

    private readonly object _editLock = new();           // UI and timer threads only, never the audio thread
    private FxNode[] _nodes = [];
    private FxChainModel? _chain;
    private bool _disposed;

    private readonly float[] _nodeScratch = new float[MaxChunk * 2];
    private readonly float[] _chainDry = new float[MaxChunk * 2];
    private float _chainFade = 1f;
    private float _inGain = 1f;
    private float _panL = 1f, _panR = 1f, _sign = 1f;

    /// <summary>Peak of the last block after the chain, for meters. Written by the audio thread.</summary>
    public float PeakLeft { get; private set; }
    public float PeakRight { get; private set; }

    public FxChainModel? Chain => _chain;

    /// <summary>A processor that only runs a -1 dB limiter (what Leyline's fixed chain did on extra buses).</summary>
    public static FxChainProcessor WithSafetyLimiter()
    {
        var p = new FxChainProcessor();
        var chain = new FxChainModel();
        chain.Nodes.Add(FxNodeModel.Create(FxCatalog.Limiter, ("ceiling", -1f)));
        p.Attach(chain);
        return p;
    }

    /// <summary>Follows this chain from now on. Call on the UI thread.</summary>
    public void Attach(FxChainModel chain)
    {
        lock (_editLock)
        {
            if (!ReferenceEquals(_chain, chain))
            {
                if (_chain != null) _chain.Nodes.CollectionChanged -= OnNodesChanged;
                _chain = chain;
                chain.Nodes.CollectionChanged += OnNodesChanged;
            }
        }
        Rebuild();
    }

    /// <summary>The live node for a model, e.g. to open a plugin's window.</summary>
    public FxNode? FindNode(FxNodeModel model)
    {
        foreach (var n in Volatile.Read(ref _nodes))
            if (ReferenceEquals(n.Model, model) && !n.Leaving) return n;
        return null;
    }

    private void OnNodesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        bool scheduleSweep = false;
        lock (_editLock)
        {
            if (_disposed || _chain == null) return;

            FxNodeModel[] models;
            try { models = _chain.Nodes.ToArray(); }
            catch (InvalidOperationException) { models = []; }

            var current = _nodes;
            var next = new List<FxNode>(models.Length + 2);
            foreach (var model in models)
            {
                FxNode? node = null;
                foreach (var n in current)
                    if (ReferenceEquals(n.Model, model)) { node = n; break; }
                if (node != null)
                    node.Leaving = false;                 // removed and put back (a drag reorder)
                else
                {
                    var factory = model.Info?.Factory;
                    if (factory == null) continue;        // not built yet: the chain keeps it but nothing runs
                    try { node = factory(model); }
                    catch { continue; }
                }
                if (!next.Contains(node)) next.Add(node);
            }

            // Removed nodes stay where they were, fading out, until the sweep drops them.
            for (int i = 0; i < current.Length; i++)
            {
                var n = current[i];
                if (next.Contains(n)) continue;
                n.Leaving = true;
                next.Insert(Math.Min(i, next.Count), n);
                scheduleSweep = true;
            }

            Volatile.Write(ref _nodes, next.ToArray());
        }
        if (scheduleSweep) ScheduleSweep(0);
    }

    private void ScheduleSweep(int attempt)
    {
        _ = Task.Delay(60).ContinueWith(_ =>
        {
            FxNode[] gone;
            bool again = false;
            lock (_editLock)
            {
                var cur = _nodes;
                // If audio isn't running a node never finishes fading: give up waiting after ~0.5 s.
                gone = cur.Where(n => n.Leaving && (n.IsSilent || attempt >= 8)).ToArray();
                again = cur.Any(n => n.Leaving && !gone.Contains(n));
                if (gone.Length > 0)
                    Volatile.Write(ref _nodes, cur.Where(n => !gone.Contains(n)).ToArray());
            }
            if (again) ScheduleSweep(attempt + 1);
            if (gone.Length > 0)
            {
                // The audio thread may still be in a block that read the old array.
                _ = Task.Delay(250).ContinueWith(__ =>
                {
                    foreach (var n in gone)
                    {
                        try { n.Dispose(); } catch { }
                    }
                });
            }
        });
    }

    /// <summary>Audio thread. Applies input gain, the chain and the output pan/polarity, then meters.</summary>
    public void ProcessStereoInterleaved(Span<float> buffer, int sampleFrames, float inputGainDb,
        out float peakLeft, out float peakRight)
    {
        peakLeft = 0f;
        peakRight = 0f;
        if (sampleFrames <= 0) return;

        var nodes = Volatile.Read(ref _nodes);
        var chain = _chain;
        const float glide = 0.0021f;                          // ~10 ms at 48 kHz

        float inTarget = MathF.Abs(inputGainDb) < 0.01f ? 1f : MathF.Pow(10f, inputGainDb * 0.05f);
        float pan = chain?.OutputPan ?? 0f;
        float panLTarget = pan > 0f ? 1f - pan : 1f;
        float panRTarget = pan < 0f ? 1f + pan : 1f;
        float signTarget = chain?.OutputInvert == true ? -1f : 1f;
        float chainGoal = chain?.Bypassed == true ? 0f : 1f;
        float chainStep = MaxChunk / (0.010f * FxNode.SampleRate);

        for (int start = 0; start < sampleFrames; start += MaxChunk)
        {
            int n = Math.Min(MaxChunk, sampleFrames - start);
            var s = buffer.Slice(start * 2, n * 2);

            if (inTarget != 1f || _inGain != 1f)
            {
                for (int i = 0; i < s.Length; i += 2)
                {
                    _inGain += (inTarget - _inGain) * glide;
                    s[i] *= _inGain;
                    s[i + 1] *= _inGain;
                }
            }

            float f0 = _chainFade;
            float f1 = chainGoal > f0 ? MathF.Min(chainGoal, f0 + chainStep) : MathF.Max(chainGoal, f0 - chainStep);
            _chainFade = f1;

            if ((f0 > 0f || f1 > 0f) && nodes.Length > 0)
            {
                bool fading = f0 < 1f || f1 < 1f;
                var dry = _chainDry.AsSpan(0, n * 2);
                if (fading) s.CopyTo(dry);

                foreach (var node in nodes)
                    node.Process(s, n, _nodeScratch);

                if (fading)
                {
                    for (int k = 0; k < n; k++)
                    {
                        float g = f0 + (f1 - f0) * (k + 1) / n;
                        int j = k * 2;
                        s[j] = dry[j] + (s[j] - dry[j]) * g;
                        s[j + 1] = dry[j + 1] + (s[j + 1] - dry[j + 1]) * g;
                    }
                }
            }

            for (int j = 0; j < s.Length; j += 2)
            {
                _panL += (panLTarget - _panL) * glide;
                _panR += (panRTarget - _panR) * glide;
                _sign += (signTarget - _sign) * glide;
                float l = s[j] * _panL * _sign;
                float r = s[j + 1] * _panR * _sign;
                if (!float.IsFinite(l)) l = 0f;
                if (!float.IsFinite(r)) r = 0f;
                s[j] = l;
                s[j + 1] = r;
                float al = MathF.Abs(l), ar = MathF.Abs(r);
                if (al > peakLeft) peakLeft = al;
                if (ar > peakRight) peakRight = ar;
            }
        }

        PeakLeft = peakLeft;
        PeakRight = peakRight;
    }

    public void Dispose()
    {
        FxNode[] nodes;
        lock (_editLock)
        {
            _disposed = true;
            if (_chain != null) _chain.Nodes.CollectionChanged -= OnNodesChanged;
            nodes = _nodes;
            _nodes = [];
        }
        foreach (var n in nodes)
        {
            try { n.Dispose(); } catch { }
        }
    }
}
