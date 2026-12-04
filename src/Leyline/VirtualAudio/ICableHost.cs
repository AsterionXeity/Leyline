using System.Text.Json;

namespace Leyline.VirtualAudio;

/// <summary>Where a cable's Windows device stands.</summary>
public enum CableState
{
    /// <summary>Windows shows the device and apps can use it.</summary>
    Ready,
    /// <summary>The sound card is being plugged in and Windows hasn't created this device yet.</summary>
    Waiting,
    /// <summary>The sound card is in, but Windows didn't create this device (or the card isn't plugged in).</summary>
    Missing,
    /// <summary>Turned off in Leyline (hidden from Windows' device lists; the card stays plugged in).</summary>
    Off,
}

/// <summary>
/// Leyline's virtual sound card as the app sees it: hosted by the Leyline Audio service (<c>ServiceCableHost</c>),
/// or inside Leyline itself when the service isn't installed (<see cref="VirtualAudioHost"/>).
/// </summary>
public interface ICableHost
{
    /// <summary>The cables' audio buffers, in <c>LeylineCableService.Cables</c> order.</summary>
    IReadOnlyList<VirtualCable> Cables { get; }

    /// <summary>Every device that is turned on has its Windows endpoint.</summary>
    bool IsReady { get; }

    /// <summary>What the host is doing now, in words (for the status popup).</summary>
    string Stage { get; }

    /// <summary>True while it is still working on something (starting, waiting for Windows).</summary>
    bool IsBusy { get; }

    /// <summary>When the current stage began.</summary>
    DateTime StageSince { get; }

    /// <summary>Who runs the sound card, in words ("the Leyline Audio service", "Leyline").</summary>
    string Runner { get; }

    /// <summary>The latest things the host logged, oldest first.</summary>
    IReadOnlyList<(DateTime At, string Text)> Recent { get; }

    /// <summary>Turned-on cables whose Windows device hasn't appeared (none when all are up).</summary>
    IReadOnlyList<VirtualCable> MissingCables { get; }

    /// <summary>Raised (on a worker thread) when the cables' Windows endpoints appear, go away, or are turned on or off.</summary>
    event Action? EndpointsChanged;

    /// <summary>Windows endpoint ID of a cable, or null while it has none (not attached, missing or turned off).</summary>
    string? EndpointId(int cableIndex);

    CableState GetState(int cableIndex);

    bool IsEnabled(int cableIndex);

    /// <summary>Turns one device on or off in Windows; the sound card stays plugged in. Remembered.</summary>
    void SetEnabled(int cableIndex, bool enabled);

    /// <summary>Plugs the sound card in (nothing when it already is).</summary>
    void Start();

    /// <summary>Unplugs the sound card.</summary>
    void Stop();

    /// <summary>Unplugs the sound card and plugs it in again. Blocks for seconds.</summary>
    void Reconnect();

    /// <summary>Leyline is exiting: unplug when Leyline hosts the card itself, just disconnect from the service.</summary>
    void Close();
}

/// <summary>
/// Which devices are turned on, and the endpoint ID each last had (a turned-off endpoint can't always be read back
/// from Windows by its topology), saved as JSON.
/// </summary>
public sealed class DeviceSwitches(string path)
{
    sealed class Entry
    {
        public bool Enabled { get; set; } = true;
        public string? EndpointId { get; set; }
    }

    readonly object _lock = new();
    Dictionary<string, Entry>? _entries;

    Dictionary<string, Entry> Entries
    {
        get
        {
            if (_entries != null) return _entries;
            try
            {
                if (File.Exists(path))
                    _entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path));
            }
            catch { }
            return _entries ??= new();
        }
    }

    public bool IsEnabled(string cable)
    {
        lock (_lock) return !Entries.TryGetValue(cable, out var e) || e.Enabled;
    }

    public string? KnownEndpointId(string cable)
    {
        lock (_lock) return Entries.TryGetValue(cable, out var e) ? e.EndpointId : null;
    }

    public void SetEnabled(string cable, bool enabled) => Update(cable, e => e.Enabled = enabled);

    public void RememberEndpoint(string cable, string endpointId)
    {
        lock (_lock)
            if (Entries.TryGetValue(cable, out var e) && e.EndpointId == endpointId)
                return;
        Update(cable, e => e.EndpointId = endpointId);
    }

    void Update(string cable, Action<Entry> change)
    {
        lock (_lock)
        {
            if (!Entries.TryGetValue(cable, out var e))
                Entries[cable] = e = new Entry();
            change(e);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(Entries, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
