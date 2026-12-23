using Leyline.Service;
using Leyline.VirtualAudio;

namespace Leyline.Services;

/// <summary>A Leyline virtual cable: a channel input apps play into, or a mix output apps record.</summary>
public sealed record LeylineCable(string Id, string DisplayName, bool IsMixOutput);

/// <summary>
/// Leyline's cables on its virtual USB sound card ("Leyline Virtual Audio", see <see cref="VirtualAudioHost"/>).
/// A channel input cable is a Windows playback device that Leyline reads directly; a mix output cable is a Windows
/// recording device that Leyline fills. All cables exist while Leyline runs.
/// </summary>
public static class LeylineCableService
{
    public static readonly IReadOnlyList<LeylineCable> Cables =
    [
        new("System",     "System",     IsMixOutput: false),
        new("Game",       "Game",       IsMixOutput: false),
        new("Browser",    "Browser",    IsMixOutput: false),
        new("Music",      "Music",      IsMixOutput: false),
        new("VoiceChat",  "Voice Chat", IsMixOutput: false),
        new("StreamMix",  "Stream Mix", IsMixOutput: true),    // carries the Stream Mix (OBS records it)
        new("Microphone", "Microphone", IsMixOutput: true),    // carries the Mic Rec mix (Discord uses it as a mic)
        new("DiscordRecord", "Discord Record", IsMixOutput: true),   // carries the Discord Record mix (OBS records it)
        // New cables go last: Windows ties each device to its place in this list
        new("StreamApps", "Stream Apps", IsMixOutput: false),   // OBS, Streamer.bot and other streaming tools
    ];

    public const string StreamMixCableId = "StreamMix";
    public const string MicrophoneCableId = "Microphone";
    public const string DiscordRecordCableId = "DiscordRecord";

    /// <summary>Output device ID the engine plays a mix into a cable with (see <see cref="TryGetCable"/>).</summary>
    const string CableDevicePrefix = "leyline-cable:";

    static readonly Lazy<ICableHost> _host = new(CreateHost);

    /// <summary>
    /// The sound card: run by the Leyline Audio service when it is installed (the devices then stay while Leyline is
    /// closed), otherwise by Leyline itself as before (a build that wasn't installed).
    /// </summary>
    public static ICableHost Host => _host.Value;

    static ICableHost CreateHost()
    {
        var cables = Cables.Select(c => new VirtualCable(c.DisplayName, c.IsMixOutput ? CableDirection.Capture : CableDirection.Render)).ToList();
        if (LeylineAudioService.IsInstalled())
        {
            LeylineDriverService.Log("sound card: run by the Leyline Audio service");
            return new ServiceCableHost(cables, LeylineDriverService.Log);
        }
        LeylineDriverService.Log("sound card: the Leyline Audio service isn't installed, Leyline runs it itself");
        string switches = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Leyline", "devices.json");
        return new VirtualAudioHost(cables, new DeviceSwitches(switches), LeylineDriverService.Log);
    }

    public static LeylineCable? Find(string? cableId) =>
        Cables.FirstOrDefault(c => c.Id.Equals(cableId, StringComparison.OrdinalIgnoreCase));

    static int IndexOf(string? cableId)
    {
        for (int i = 0; i < Cables.Count; i++)
            if (Cables[i].Id.Equals(cableId, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>The audio buffer of a cable (read by its channel, or written by its mix).</summary>
    public static VirtualCable? GetCable(string? cableId)
    {
        int i = IndexOf(cableId);
        return i >= 0 ? Host.Cables[i] : null;
    }

    /// <summary>True when Windows shows Leyline's audio devices (usbip-win2 attached the sound card).</summary>
    public static bool IsDriverRunning() => Host.IsReady;

    /// <summary>
    /// Windows endpoint of a cable: the playback device apps are routed to for a channel input cable, the recording
    /// device apps record for a mix output cable. Null while the sound card is not attached.
    /// </summary>
    public static string? FindEndpointId(string cableId)
    {
        int i = IndexOf(cableId);
        return i >= 0 ? Host.EndpointId(i) : null;
    }

    /// <summary>Device ID that makes the engine play a mix into this cable instead of a Windows device.</summary>
    public static string CableDeviceId(string cableId) => CableDevicePrefix + cableId;

    public static bool TryGetCable(string? deviceId, out VirtualCable cable)
    {
        cable = null!;
        if (deviceId == null || !deviceId.StartsWith(CableDevicePrefix, StringComparison.Ordinal))
            return false;
        var found = GetCable(deviceId[CableDevicePrefix.Length..]);
        if (found == null)
            return false;
        cable = found;
        return true;
    }
}
