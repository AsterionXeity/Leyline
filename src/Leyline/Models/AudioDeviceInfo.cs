namespace Leyline.Models;

public enum AudioEndpointKind
{
    None,
    CaptureInput,
    RenderOutput,
    VirtualEndpoint
}

public enum ListenKind
{
    /// <summary>A monitor, a digital or line output, or unknown.</summary>
    Other,
    Headphones,
    Speakers
}

public sealed class AudioDeviceInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public AudioEndpointKind Kind { get; set; }
    public bool IsDefault { get; set; }
    public bool IsVirtual { get; set; }

    /// <summary>What you hear it with, for a playback device.</summary>
    public ListenKind ListenKind { get; set; }

    /// <summary>Speakers (Leyline's own and other virtual devices say so too).</summary>
    public bool IsSpeakers => ListenKind == ListenKind.Speakers;

    /// <summary>The headphone jack on a microphone, which Windows calls speakers.</summary>
    public bool IsMicrophoneJack { get; set; }

    public bool IsNone => string.IsNullOrEmpty(Id);

    public string DisplayBadge => IsNone
        ? "OFF"
        : Name.Contains("Leyline", StringComparison.OrdinalIgnoreCase) ? "LEYLINE"
        : IsVirtual ? "VIRTUAL"
        : (Kind == AudioEndpointKind.CaptureInput ? "INPUT" : "OUTPUT");

    public static AudioDeviceInfo CreateNone(string label = "None") => new()
    {
        Id = string.Empty,
        Name = label,
        Kind = AudioEndpointKind.None,
        IsDefault = false,
        IsVirtual = false
    };

    public override string ToString() => Name;
}
