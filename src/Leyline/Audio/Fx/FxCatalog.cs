using System.Globalization;
using Leyline.Models;

namespace Leyline.Audio.Fx;

public enum FxLevel { Beginner, Intermediate, Advanced }

public enum FxUnit { Db, Ms, Hz, Percent, BipolarPercent, Ratio, Pan, Toggle, Choice, Factor, Bits }

/// <summary>One control of an effect: its range, default, level and how its value reads.</summary>
public sealed record FxParam(
    string Key,
    string Name,
    float Min,
    float Max,
    float Default,
    FxUnit Unit,
    FxLevel Level,
    string Tip,
    bool LogScale = false,
    string[]? Choices = null)
{
    /// <summary>Glides toward a new value instead of jumping. Choices switch at once (they pick a mode).</summary>
    public bool Smooth => Unit != FxUnit.Choice;

    public bool IsToggle => Unit == FxUnit.Toggle;

    public float Clamp(float v)
    {
        if (!float.IsFinite(v)) return Default;
        v = Math.Clamp(v, Min, Max);
        return Unit is FxUnit.Toggle or FxUnit.Choice ? MathF.Round(v) : v;
    }

    public string Format(float v)
    {
        var c = CultureInfo.InvariantCulture;
        switch (Unit)
        {
            case FxUnit.Db:
                return (MathF.Abs(v) < 0.05f ? 0f : v).ToString("0.0", c) + " dB";
            case FxUnit.Ms:
                return v < 10f ? v.ToString("0.0", c) + " ms" : v.ToString("0", c) + " ms";
            case FxUnit.Hz:
                return v >= 1000f ? (v / 1000f).ToString(v >= 10000f ? "0.0" : "0.00", c) + " kHz" : v.ToString("0", c) + " Hz";
            case FxUnit.Percent:
                return v.ToString("0", c) + " %";
            case FxUnit.BipolarPercent:
                return (v > 0.5f ? "+" : "") + v.ToString("0", c) + " %";
            case FxUnit.Ratio:
                return v.ToString(v >= 10f ? "0" : "0.0", c) + ":1";
            case FxUnit.Pan:
                int p = (int)MathF.Round(v * 100f);
                return p == 0 ? "Center" : p < 0 ? $"L {-p}" : $"R {p}";
            case FxUnit.Factor:
                return v.ToString(v >= 10f ? "0" : "0.0", c) + "×";
            case FxUnit.Bits:
                return v.ToString("0.0", c) + " bit";
            case FxUnit.Toggle:
            case FxUnit.Choice:
                int i = Math.Clamp((int)MathF.Round(v), 0, (Choices?.Length ?? 1) - 1);
                return Choices?[i] ?? (v > 0.5f ? "On" : "Off");
            default:
                return v.ToString("0.00", c);
        }
    }
}

/// <summary>An effect the rack offers: its gallery card, its controls and how to build its processor.</summary>
public sealed record FxEffectInfo(
    string Type,
    string Name,
    string Category,
    string Description,
    string Keywords,
    FxParam[] Params,
    Func<FxNodeModel, FxNode>? Factory)
{
    /// <summary>False for effects listed in the gallery but not built yet.</summary>
    public bool Available => Factory != null;

    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = Name.Contains(word, StringComparison.OrdinalIgnoreCase)
                       || Category.Contains(word, StringComparison.OrdinalIgnoreCase)
                       || Description.Contains(word, StringComparison.OrdinalIgnoreCase)
                       || Keywords.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }
}

public static class FxCatalog
{
    public const string Passthrough = "passthrough";
    public const string NoiseSuppression = "noise-suppression";
    public const string Gain = "gain";
    public const string Gate = "gate";
    public const string Compressor = "compressor";
    public const string Limiter = "limiter";
    public const string Expander = "expander";
    public const string UpwardExpander = "upward-expander";
    public const string DeEsser = "de-esser";
    public const string Transient = "transient";
    public const string Eq = "eq";
    public const string HighPass = "high-pass";
    public const string LowPass = "low-pass";
    public const string Saturator = "saturator";
    public const string Bitcrush = "bitcrush";
    public const string Comms = "comms";
    public const string Vst = "vst";

    public static readonly string[] Categories =
    [
        "Utility", "Dynamics", "EQ & Filter", "Pitch", "Modulation", "Space & Reverb",
        "Character & Distortion", "Lo-fi & Comms", "Vocal", "Synthesis", "Plugins"
    ];

    private static readonly string[] PolarityChoices = ["Normal", "Inverted"];

    public static readonly IReadOnlyList<FxEffectInfo> All =
    [
        // ---- Utility ----
        new(Passthrough, "Passthrough", "Utility",
            "Does nothing to the sound. Handy as a reference when you compare an effect on and off.",
            "empty blank compare reference", [], m => new PassthroughNode(m)),
        new(NoiseSuppression, "Noise Suppression", "Utility",
            "Takes out background noise such as fans, keyboards and street hum, leaving your voice. Adds about 30 ms of delay.",
            "denoise rnnoise background fan hiss hum clean ai voice",
            [
                new("amount", "Strength", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Beginner, "How much of the noise to take out. Lower it if your voice starts to sound watery or robotic."),
                new("voicegate", "Voice gate", 0f, 95f, 0f, FxUnit.Percent, FxLevel.Intermediate, "Also silences the channel whenever no voice is heard, which cuts clicks and breaths between words. 0 turns it off; higher needs clearer speech to open."),
                new("hold", "Gate hold", 0f, 1000f, 250f, FxUnit.Ms, FxLevel.Intermediate, "How long the voice gate stays open after you stop talking, so the ends of words are not clipped."),
            ], m => new NoiseSuppressionNode(m)),
        new(Gain, "Gain", "Utility",
            "Makes the sound louder or quieter, places it left or right, or folds it to mono.",
            "volume level loud quiet pan balance mono phase polarity trim",
            [
                new("gain", "Gain", -24f, 24f, 0f, FxUnit.Db, FxLevel.Beginner, "How much louder or quieter the sound gets."),
                new("pan", "Pan", -1f, 1f, 0f, FxUnit.Pan, FxLevel.Beginner, "Moves the sound toward the left or right speaker."),
                new("mono", "Mono", 0f, 1f, 0f, FxUnit.Toggle, FxLevel.Intermediate, "Mixes left and right together so both sides play the same thing.", Choices: ["Stereo", "Mono"]),
                new("phase", "Phase invert", 0f, 1f, 0f, FxUnit.Toggle, FxLevel.Intermediate, "Flips the wave upside down. Fixes a thin sound when two mics cancel each other.", Choices: PolarityChoices),
            ], m => new GainNode(m)),

        // ---- Dynamics ----
        new("sidechain-compressor", "Sidechain Compressor", "Dynamics",
            "Ducks this channel while someone talks on another channel you choose, then lets it back up.",
            "duck ducking sidechain music under voice", [], null),
        new(Gate, "Gate", "Dynamics",
            "Shuts the mic off when you stop talking, so the room noise between sentences disappears.",
            "noise gate silence background mute between words",
            [
                new("threshold", "Threshold", -80f, 0f, -42f, FxUnit.Db, FxLevel.Beginner, "The gate opens when your voice is louder than this. Raise it if noise still gets through."),
                new("release", "Release", 10f, 1000f, 120f, FxUnit.Ms, FxLevel.Intermediate, "How slowly the gate closes after you stop. Longer keeps word endings natural.", LogScale: true),
                new("range", "Range", -80f, 0f, -80f, FxUnit.Db, FxLevel.Intermediate, "How far the sound drops while the gate is closed. -80 dB is silence; -15 dB only softens it."),
                new("attack", "Attack", 0.5f, 50f, 5f, FxUnit.Ms, FxLevel.Advanced, "How fast the gate opens. Very short can click on loud starts.", LogScale: true),
                new("hold", "Hold", 0f, 500f, 30f, FxUnit.Ms, FxLevel.Advanced, "How long the gate stays open before it starts closing."),
            ], m => new GateNode(m)),
        new(Compressor, "Compressor", "Dynamics",
            "Evens out your level: loud moments come down so quiet ones can sit higher in the mix.",
            "compress level even out volume leveler broadcast",
            [
                new("threshold", "Threshold", -60f, 0f, -18f, FxUnit.Db, FxLevel.Beginner, "Sound above this level gets turned down."),
                new("ratio", "Ratio", 1f, 20f, 4f, FxUnit.Ratio, FxLevel.Beginner, "How hard loud sound is turned down. 4:1 means 4 dB over becomes 1 dB over.", LogScale: true),
                new("makeup", "Makeup", 0f, 24f, 3f, FxUnit.Db, FxLevel.Beginner, "Turns everything back up after compressing."),
                new("attack", "Attack", 0.5f, 100f, 10f, FxUnit.Ms, FxLevel.Intermediate, "How fast it reacts to a loud sound. Slower lets the start of words through.", LogScale: true),
                new("release", "Release", 10f, 1000f, 100f, FxUnit.Ms, FxLevel.Intermediate, "How fast it lets go once the sound gets quieter.", LogScale: true),
                new("knee", "Knee", 0f, 12f, 6f, FxUnit.Db, FxLevel.Advanced, "Eases into compression around the threshold instead of switching on hard."),
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Advanced, "Blends the compressed sound with the original (parallel compression)."),
            ], m => new CompressorNode(m)),
        new(Limiter, "Limiter", "Dynamics",
            "Puts a hard ceiling on the level, so sudden shouts and bangs never clip or distort.",
            "limit ceiling clip peak brickwall protect",
            [
                new("ceiling", "Ceiling", -12f, 0f, -1f, FxUnit.Db, FxLevel.Beginner, "The loudest the sound can get."),
                new("drive", "Drive", 0f, 18f, 0f, FxUnit.Db, FxLevel.Intermediate, "Pushes the sound into the ceiling, making it louder and denser."),
                new("release", "Release", 10f, 500f, 50f, FxUnit.Ms, FxLevel.Intermediate, "How fast the level recovers after a peak.", LogScale: true),
            ], m => new LimiterNode(m)),
        new(Expander, "Downward Expander", "Dynamics",
            "Gently lowers quiet sound between words. A softer, more natural cousin of the gate.",
            "expander downward noise soft gate",
            [
                new("threshold", "Threshold", -80f, 0f, -45f, FxUnit.Db, FxLevel.Beginner, "Sound quieter than this gets turned further down."),
                new("ratio", "Ratio", 1f, 8f, 2f, FxUnit.Ratio, FxLevel.Beginner, "How strongly quiet sound is pushed down."),
                new("range", "Range", 0f, 60f, 20f, FxUnit.Db, FxLevel.Intermediate, "The most it will turn anything down."),
                new("attack", "Attack", 0.5f, 50f, 3f, FxUnit.Ms, FxLevel.Advanced, "How fast it opens when you start talking.", LogScale: true),
                new("release", "Release", 10f, 1000f, 150f, FxUnit.Ms, FxLevel.Advanced, "How slowly it settles after you stop.", LogScale: true),
            ], m => new ExpanderNode(m, upward: false)),
        new(UpwardExpander, "Upward Expander", "Dynamics",
            "Lifts loud moments a little higher, adding punch and life to a flat sound.",
            "expander upward punch dynamic lively",
            [
                new("threshold", "Threshold", -60f, 0f, -24f, FxUnit.Db, FxLevel.Beginner, "Sound louder than this gets lifted."),
                new("ratio", "Ratio", 1f, 3f, 1.5f, FxUnit.Ratio, FxLevel.Beginner, "How much it lifts for each dB over the threshold."),
                new("boost", "Max boost", 0f, 18f, 6f, FxUnit.Db, FxLevel.Intermediate, "The most it will turn anything up."),
                new("attack", "Attack", 0.5f, 50f, 5f, FxUnit.Ms, FxLevel.Advanced, "How fast it reacts to a loud moment.", LogScale: true),
                new("release", "Release", 10f, 1000f, 120f, FxUnit.Ms, FxLevel.Advanced, "How fast it lets go.", LogScale: true),
            ], m => new ExpanderNode(m, upward: true)),
        new(DeEsser, "De-esser", "Dynamics",
            "Tames sharp \"s\", \"sh\" and \"t\" sounds that hiss or whistle.",
            "sibilance ess hiss sharp harsh",
            [
                new("threshold", "Threshold", -60f, 0f, -28f, FxUnit.Db, FxLevel.Beginner, "Hiss louder than this gets turned down."),
                new("range", "Range", 0f, 24f, 8f, FxUnit.Db, FxLevel.Beginner, "The most it will take off."),
                new("frequency", "Frequency", 2000f, 12000f, 6500f, FxUnit.Hz, FxLevel.Beginner, "Where the hiss sits. Most voices are 5 to 8 kHz.", LogScale: true),
                new("mode", "Mode", 0f, 1f, 1f, FxUnit.Toggle, FxLevel.Intermediate, "Split-band only turns down the hiss; wideband turns down the whole voice.", Choices: ["Wideband", "Split-band"]),
                new("ratio", "Ratio", 1f, 10f, 4f, FxUnit.Ratio, FxLevel.Intermediate, "How hard hiss over the threshold is pushed down."),
                new("attack", "Attack", 0.1f, 20f, 1f, FxUnit.Ms, FxLevel.Advanced, "How fast it catches a hiss.", LogScale: true),
                new("release", "Release", 10f, 300f, 60f, FxUnit.Ms, FxLevel.Advanced, "How fast it lets go after the hiss.", LogScale: true),
            ], m => new DeEsserNode(m)),
        new(Transient, "Transient", "Dynamics",
            "Sharpens or softens the start of each word, and makes the tail after it fuller or drier.",
            "transient shaper attack sustain punch snap",
            [
                new("attack", "Attack", -100f, 100f, 0f, FxUnit.BipolarPercent, FxLevel.Beginner, "Up makes the start of each word snappier; down softens it."),
                new("sustain", "Sustain", -100f, 100f, 0f, FxUnit.BipolarPercent, FxLevel.Beginner, "Up makes the body after the start fuller; down makes it drier and tighter."),
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Beginner, "Blends the shaped sound with the original."),
            ], m => new TransientNode(m)),

        // ---- EQ & Filter ----
        new("sidechain-eq", "Sidechain EQ", "EQ & Filter",
            "Clears a space for your voice: while you talk, this channel dips only where it clashes with you.",
            "sidechain duck eq clash music voice", [], null),
        new(Eq, "EQ", "EQ & Filter",
            "Shapes the tone: more or less bass, body, presence or sparkle.",
            "equalizer tone bass treble mid boost cut",
            [
                new("low", "Low", -15f, 15f, 0f, FxUnit.Db, FxLevel.Beginner, "Bass and rumble (a shelf below the low frequency)."),
                new("mid", "Mid", -15f, 15f, 0f, FxUnit.Db, FxLevel.Beginner, "The body of the voice."),
                new("high", "High", -15f, 15f, 0f, FxUnit.Db, FxLevel.Beginner, "Air and sparkle (a shelf above the high frequency)."),
                new("lowmid", "Low-mid", -15f, 15f, 0f, FxUnit.Db, FxLevel.Intermediate, "Warmth or mud. Cut a little if the voice sounds boxy."),
                new("presence", "Presence", -15f, 15f, 0f, FxUnit.Db, FxLevel.Intermediate, "Clarity. A small boost helps a voice cut through."),
                new("lowfreq", "Low frequency", 40f, 400f, 100f, FxUnit.Hz, FxLevel.Advanced, "Where the low shelf starts.", LogScale: true),
                new("lowmidfreq", "Low-mid frequency", 150f, 800f, 300f, FxUnit.Hz, FxLevel.Advanced, "Center of the low-mid band.", LogScale: true),
                new("midfreq", "Mid frequency", 500f, 3000f, 1100f, FxUnit.Hz, FxLevel.Advanced, "Center of the mid band.", LogScale: true),
                new("presencefreq", "Presence frequency", 2000f, 8000f, 3500f, FxUnit.Hz, FxLevel.Advanced, "Center of the presence band.", LogScale: true),
                new("highfreq", "High frequency", 4000f, 16000f, 8000f, FxUnit.Hz, FxLevel.Advanced, "Where the high shelf starts.", LogScale: true),
                new("q", "Width", 0.3f, 4f, 1f, FxUnit.Factor, FxLevel.Advanced, "How wide the three middle bands are. Lower is wider and gentler.", LogScale: true),
            ], m => new EqNode(m)),
        new(HighPass, "High-pass", "EQ & Filter",
            "Cuts low rumble such as desk knocks, footsteps and air conditioning.",
            "highpass low cut rumble bass filter hpf",
            [
                new("frequency", "Frequency", 20f, 1000f, 80f, FxUnit.Hz, FxLevel.Beginner, "Everything below this is cut. 80 Hz suits most voices.", LogScale: true),
                new("slope", "Slope", 0f, 1f, 0f, FxUnit.Toggle, FxLevel.Intermediate, "How steeply it cuts below the frequency.", Choices: ["12 dB/oct", "24 dB/oct"]),
            ], m => new FilterNode(m, highPass: true)),
        new(LowPass, "Low-pass", "EQ & Filter",
            "Rolls off the top end for a darker, softer, more distant sound.",
            "lowpass high cut treble muffled dark filter lpf",
            [
                new("frequency", "Frequency", 500f, 20000f, 12000f, FxUnit.Hz, FxLevel.Beginner, "Everything above this is cut.", LogScale: true),
                new("slope", "Slope", 0f, 1f, 0f, FxUnit.Toggle, FxLevel.Intermediate, "How steeply it cuts above the frequency.", Choices: ["12 dB/oct", "24 dB/oct"]),
            ], m => new FilterNode(m, highPass: false)),

        // ---- Pitch ----
        new("pitch-shifter", "Pitch Shifter", "Pitch", "Moves your voice up or down in pitch.", "pitch higher lower chipmunk deep", [], null),
        new("autotune", "Autotune", "Pitch", "Snaps your voice to the notes of a key, from subtle correction to a robotic effect.", "autotune tune key correction robot", [], null),
        new("formant-shifter", "Formant Shifter", "Pitch", "Changes how big or small your voice sounds while the pitch stays put.", "formant size character", [], null),
        new("harmonizer", "Harmonizer", "Pitch", "Adds extra voices that sing along at set intervals.", "harmony choir voices", [], null),

        // ---- Modulation ----
        new("chorus", "Chorus", "Modulation", "Thickens the sound with slightly drifting copies of itself.", "chorus thick double", [], null),
        new("flanger", "Flanger", "Modulation", "A sweeping, jet-like whoosh.", "flanger jet sweep", [], null),
        new("phaser", "Phaser", "Modulation", "A slow swirling sweep through the sound.", "phaser swirl sweep", [], null),
        new("ring-modulator", "Ring Modulator", "Modulation", "Metallic, robotic, bell-like tones.", "ring robot metallic dalek", [], null),
        new("vibrato", "Vibrato", "Modulation", "Makes the pitch waver, from gentle to seasick.", "vibrato wobble warble", [], null),

        // ---- Space & Reverb ----
        new("reverb", "Reverb", "Space & Reverb", "Puts your voice in a room, from a small booth to a cathedral.", "reverb room hall space echo", [], null),
        new("delay", "Delay", "Space & Reverb", "Repeats the sound as echoes that fade away.", "delay echo repeat slapback", [], null),

        // ---- Character & Distortion ----
        new(Saturator, "Saturator", "Character & Distortion",
            "Adds warmth and grit, from a gentle tape glow to a crunchy overdrive.",
            "saturation warm tape tube drive distortion grit",
            [
                new("drive", "Drive", 0f, 30f, 6f, FxUnit.Db, FxLevel.Beginner, "How hard the sound is pushed. More drive means more grit."),
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Beginner, "Blends the driven sound with the original."),
                new("tone", "Tone", 1000f, 20000f, 12000f, FxUnit.Hz, FxLevel.Intermediate, "Softens the fizz on top of the driven sound.", LogScale: true),
                new("output", "Output", -24f, 6f, 0f, FxUnit.Db, FxLevel.Intermediate, "Level after the drive."),
            ], m => new SaturatorNode(m)),
        new("sub-bass", "Sub Bass", "Character & Distortion", "Adds a low tone under your voice for a heavier sound.", "sub bass deep octave heavy", [], null),
        new("monster", "Monster", "Character & Distortion", "Turns your voice into a growling creature.", "monster growl demon creature", [], null),

        // ---- Lo-fi & Comms ----
        new(Comms, "Comms", "Lo-fi & Comms",
            "Sounds like it is coming through a phone, a two-way radio, a megaphone or from underwater.",
            "telephone phone radio walkie talkie megaphone intercom underwater lofi",
            [
                new("mode", "Device", 0f, 3f, 0f, FxUnit.Choice, FxLevel.Beginner, "Which device to sound like.", Choices: ["Phone", "Radio", "Megaphone", "Underwater"]),
                new("drive", "Drive", 0f, 24f, 6f, FxUnit.Db, FxLevel.Intermediate, "How broken-up and crunchy the device sounds."),
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Intermediate, "Blends the device sound with the original."),
            ], m => new CommsNode(m)),
        new(Bitcrush, "Bitcrush", "Lo-fi & Comms",
            "Lowers the audio quality on purpose, for a crunchy retro or broken-speaker sound.",
            "bitcrush lofi retro 8bit crunchy digital",
            [
                new("bits", "Bits", 2f, 16f, 8f, FxUnit.Bits, FxLevel.Beginner, "Fewer bits means coarser, noisier sound."),
                new("downsample", "Downsample", 1f, 32f, 4f, FxUnit.Factor, FxLevel.Beginner, "Throws away samples for a gritty, aliased sound.", LogScale: true),
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Intermediate, "Blends the crushed sound with the original."),
            ], m => new BitcrushNode(m)),
        new("comb", "Comb", "Lo-fi & Comms", "A metallic ring at a pitch you choose, like a voice inside a tin can.", "comb metallic ring robot", [], null),
        new("squelch", "Squelch", "Lo-fi & Comms", "Radio static that follows your voice, with a burst as you start and stop.", "squelch static radio burst", [], null),

        // ---- Vocal ----
        new("whisper", "Whisper", "Vocal", "Turns your voice into a breathy whisper while the words stay clear.", "whisper breathy quiet", [], null),
        new("intimacy", "Intimacy", "Vocal", "Adds close, soft breath, as if you were right at the mic.", "intimacy close asmr breath", [], null),
        new("de-breath", "De-Breath", "Vocal", "Turns down breaths between words and leaves the words alone.", "breath breathing remove", [], null),

        // ---- Synthesis ----
        new("vocoder", "Vocoder", "Synthesis", "Your words played through a synth, for a classic robot voice.", "vocoder robot synth", [], null),
        new("talkbox", "Talkbox", "Synthesis", "Shapes a tone with the vowels you speak.", "talkbox vowel synth", [], null),
        new("ambient", "Ambient", "Synthesis", "A background bed under your voice: wind, hum, drones or static.", "ambient background bed drone wind", [], null),
        new("scene", "Scene", "Synthesis", "A recorded soundscape under your voice, such as rain, fire or engines.", "scene soundscape rain fire engine", [], null),

        // ---- Plugins ----
        new(Vst, "VST Plugin", "Plugins",
            "Runs a VST2 or VST3 effect you already have installed.",
            "vst vst3 plugin external third party",
            [
                new("mix", "Mix", 0f, 100f, 100f, FxUnit.Percent, FxLevel.Beginner, "Blends the plugin's sound with the original."),
            ], m => new VstNode(m)),
    ];

    private static readonly Dictionary<string, FxEffectInfo> ByType = All.ToDictionary(e => e.Type);

    public static FxEffectInfo? Find(string? type) =>
        type != null && ByType.TryGetValue(type, out var info) ? info : null;
}
