using System.Diagnostics;

namespace Leyline.Audio;

/// <summary>
/// Loudness in LUFS the way streaming platforms and broadcasters measure it (ITU-R BS.1770 / EBU R128): the sound is
/// K-weighted (a high shelf plus a low cut, roughly how loud we hear it) and its power averaged over 100 ms steps.
/// Momentary is the last 0.4 s, short-term the last 3 s, and "last 10 min" and "session" are gated integrated
/// loudness (quiet parts below -70 LUFS, and parts 10 LU under the average, don't pull the number down).
/// <para>
/// The audio thread calls <see cref="Process"/>; the UI calls <see cref="Snapshot"/> and <see cref="Reset"/>. One
/// lock covers both: the audio side holds it for one block of samples at a time, which is cheap.
/// </para>
/// </summary>
public sealed class LoudnessMeter
{
    public const double Silence = double.NegativeInfinity;
    const int Rate = AudioEngine.SampleRate;
    const int StepFrames = Rate / 10;                 // 100 ms
    const int MomentarySteps = 4, ShortTermSteps = 30;
    const int TenMinuteBlocks = 10 * 60 * 10;          // one 400 ms block every 100 ms
    public const int HistorySeconds = 300;

    // Integrated loudness over the whole session: block loudness histogram in 0.1 LU bins from -70 to +10 LUFS
    const double HistMin = -70, HistStep = 0.1;
    const int HistBins = 800;

    readonly object _lock = new();

    // K-weighting filter states (left, right), 48 kHz coefficients from BS.1770
    double _l1x1, _l1x2, _l1y1, _l1y2, _l2x1, _l2x2, _l2y1, _l2y2;
    double _r1x1, _r1x2, _r1y1, _r1y2, _r2x1, _r2x2, _r2y1, _r2y2;
    const double S1b0 = 1.53512485958697, S1b1 = -2.69169618940638, S1b2 = 1.19839281085285;
    const double S1a1 = -1.69065929318241, S1a2 = 0.73248077421585;
    const double S2a1 = -1.99004745483398, S2a2 = 0.99007225036621;

    double _stepSum;          // sum of K-weighted power in the current 100 ms step
    int _stepFrames;
    readonly double[] _steps = new double[ShortTermSteps];   // mean power of the last 30 steps
    int _stepIndex, _stepCount;

    readonly double[] _tenMin = new double[TenMinuteBlocks]; // 400 ms block powers, newest last
    int _tenMinIndex, _tenMinCount;

    readonly long[] _histCount = new long[HistBins];
    readonly double[] _histPower = new double[HistBins];

    readonly float[] _history = new float[HistorySeconds];   // short-term LUFS once a second
    int _historyIndex, _historyCount, _stepsSinceHistory;

    float _peak, _peakHeld;   // sample peak now / since reset
    long _lastFedTicks;

    /// <summary>Feeds interleaved stereo samples (scaled by <paramref name="gain"/>).</summary>
    public void Process(ReadOnlySpan<float> stereo, int frames, float gain = 1f)
    {
        lock (_lock)
        {
            _lastFedTicks = Stopwatch.GetTimestamp();
            for (int f = 0; f < frames; f++)
            {
                double l = stereo[f * 2] * gain, r = stereo[f * 2 + 1] * gain;
                float a = (float)Math.Max(Math.Abs(l), Math.Abs(r));
                if (a > _peak) _peak = a;

                double y1 = S1b0 * l + S1b1 * _l1x1 + S1b2 * _l1x2 - S1a1 * _l1y1 - S1a2 * _l1y2;
                _l1x2 = _l1x1; _l1x1 = l; _l1y2 = _l1y1; _l1y1 = y1;
                double kl = y1 - 2 * _l2x1 + _l2x2 - S2a1 * _l2y1 - S2a2 * _l2y2;
                _l2x2 = _l2x1; _l2x1 = y1; _l2y2 = _l2y1; _l2y1 = kl;

                double y2 = S1b0 * r + S1b1 * _r1x1 + S1b2 * _r1x2 - S1a1 * _r1y1 - S1a2 * _r1y2;
                _r1x2 = _r1x1; _r1x1 = r; _r1y2 = _r1y1; _r1y1 = y2;
                double kr = y2 - 2 * _r2x1 + _r2x2 - S2a1 * _r2y1 - S2a2 * _r2y2;
                _r2x2 = _r2x1; _r2x1 = y2; _r2y2 = _r2y1; _r2y1 = kr;

                _stepSum += kl * kl + kr * kr;
                if (++_stepFrames == StepFrames)
                    EndStep();
            }
            // Denormals in the filters after long silence cost a lot of CPU: flush them
            if (Math.Abs(_l2y1) < 1e-20) { _l1x1 = _l1x2 = _l1y1 = _l1y2 = _l2x1 = _l2x2 = _l2y1 = _l2y2 = 0; }
            if (Math.Abs(_r2y1) < 1e-20) { _r1x1 = _r1x2 = _r1y1 = _r1y2 = _r2x1 = _r2x2 = _r2y1 = _r2y2 = 0; }
        }
    }

    void EndStep()
    {
        _steps[_stepIndex] = _stepSum / StepFrames;
        _stepIndex = (_stepIndex + 1) % ShortTermSteps;
        if (_stepCount < ShortTermSteps) _stepCount++;
        _stepSum = 0;
        _stepFrames = 0;

        if (_stepCount >= MomentarySteps)
        {
            double block = MeanOfLast(MomentarySteps);
            _tenMin[_tenMinIndex] = block;
            _tenMinIndex = (_tenMinIndex + 1) % TenMinuteBlocks;
            if (_tenMinCount < TenMinuteBlocks) _tenMinCount++;

            double lufs = ToLufs(block);
            if (lufs >= HistMin)
            {
                int bin = Math.Min(HistBins - 1, (int)((lufs - HistMin) / HistStep));
                _histCount[bin]++;
                _histPower[bin] += block;
            }
        }

        if (++_stepsSinceHistory >= 10)
        {
            _stepsSinceHistory = 0;
            _history[_historyIndex] = (float)ToLufs(MeanOfLast(Math.Min(_stepCount, ShortTermSteps)));
            _historyIndex = (_historyIndex + 1) % HistorySeconds;
            if (_historyCount < HistorySeconds) _historyCount++;
        }
        _peakHeld = Math.Max(_peakHeld, _peak);
    }

    double MeanOfLast(int n)
    {
        if (n <= 0) return 0;
        double sum = 0;
        for (int i = 1; i <= n; i++)
            sum += _steps[(_stepIndex - i + ShortTermSteps) % ShortTermSteps];
        return sum / n;
    }

    static double ToLufs(double power) => power <= 1e-12 ? Silence : -0.691 + 10 * Math.Log10(power);

    // Nothing arrives while an app is silent (Windows sends no audio then): count that time as silence, so the
    // numbers fall instead of freezing on the last sound
    void CatchUpSilence()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastFedTicks == 0) { _lastFedTicks = now; return; }
        double idleMs = (now - _lastFedTicks) * 1000.0 / Stopwatch.Frequency;
        if (idleMs < 150)
            return;
        int frames = (int)Math.Min(idleMs * Rate / 1000, Rate * 4.0);   // 4 s of silence empties every window
        _lastFedTicks = now;
        _peak = 0;
        while (frames > 0)
        {
            int n = Math.Min(frames, StepFrames - _stepFrames);
            _stepFrames += n;
            frames -= n;
            if (_stepFrames == StepFrames)
                EndStep();
        }
    }

    public readonly record struct Reading(
        double Momentary, double ShortTerm, double LastTenMinutes, double Session, double PeakDb, float[] History);

    /// <summary>The numbers now, plus the short-term loudness of the last five minutes (oldest first).</summary>
    public Reading Snapshot()
    {
        lock (_lock)
        {
            CatchUpSilence();
            double momentary = _stepCount >= MomentarySteps ? ToLufs(MeanOfLast(MomentarySteps)) : Silence;
            double shortTerm = _stepCount > 0 ? ToLufs(MeanOfLast(Math.Min(_stepCount, ShortTermSteps))) : Silence;

            // Last 10 minutes: gated integration over the stored blocks
            double tenMin = Gated(Enumerable.Range(0, _tenMinCount).Select(i => _tenMin[i]));

            // Session: the same gating over the histogram
            double sum = 0; long count = 0;
            for (int i = 0; i < HistBins; i++) { sum += _histPower[i]; count += _histCount[i]; }
            double session = Silence;
            if (count > 0)
            {
                double relGate = ToLufs(sum / count) - 10;
                double gs = 0; long gc = 0;
                for (int i = 0; i < HistBins; i++)
                    if (HistMin + (i + 0.5) * HistStep >= relGate) { gs += _histPower[i]; gc += _histCount[i]; }
                session = gc > 0 ? ToLufs(gs / gc) : Silence;
            }

            var history = new float[_historyCount];
            for (int i = 0; i < _historyCount; i++)
                history[i] = _history[(_historyIndex - _historyCount + i + HistorySeconds) % HistorySeconds];

            float peak = Math.Max(_peakHeld, _peak);
            double peakDb = peak <= 1e-6f ? Silence : 20 * Math.Log10(peak);
            return new Reading(momentary, shortTerm, tenMin, session, peakDb, history);
        }
    }

    static double Gated(IEnumerable<double> blocks)
    {
        var loud = blocks.Where(b => ToLufs(b) >= HistMin).ToList();
        if (loud.Count == 0) return Silence;
        double relGate = ToLufs(loud.Average()) - 10;
        var kept = loud.Where(b => ToLufs(b) >= relGate).ToList();
        return kept.Count == 0 ? Silence : ToLufs(kept.Average());
    }

    /// <summary>Starts the peak, the last 10 minutes, the session and the history again.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_tenMin); _tenMinIndex = _tenMinCount = 0;
            Array.Clear(_histCount); Array.Clear(_histPower);
            Array.Clear(_history); _historyIndex = _historyCount = _stepsSinceHistory = 0;
            _peak = _peakHeld = 0;
        }
    }
}
