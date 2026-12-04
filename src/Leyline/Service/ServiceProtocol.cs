using System.Text.Json;
using System.Text.Json.Serialization;
using Leyline.VirtualAudio;

namespace Leyline.Service;

/// <summary>
/// One line of JSON on the Leyline Audio service's control pipe. The app sends <see cref="Cmd"/> (with an
/// <see cref="Id"/> the reply echoes); the service answers with <see cref="Ok"/> / <see cref="Error"/> and, for
/// "status" and to subscribers, a <see cref="Status"/>.
/// <list type="bullet">
/// <item><c>status</c>: the current <see cref="ServiceStatus"/>.</item>
/// <item><c>subscribe</c>: a status now and whenever it changes (checked twice a second), until the pipe closes.</item>
/// <item><c>plug</c>: plug the sound card in if it isn't (and isn't on its way).</item>
/// <item><c>unplug</c>, <c>reconnect</c>: unplug it; unplug and plug it in again.</item>
/// <item><c>setEnabled</c> with <see cref="Cable"/> and <see cref="Enabled"/>: turn one device on or off.</item>
/// </list>
/// </summary>
public sealed class PipeMessage
{
    public int Id { get; set; }
    public string? Cmd { get; set; }
    public int Cable { get; set; } = -1;
    public bool Enabled { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public ServiceStatus? Status { get; set; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToLine() => JsonSerializer.Serialize(this, Json);
    public static PipeMessage? FromLine(string line) => JsonSerializer.Deserialize<PipeMessage>(line, Json);
}

/// <summary>What the service is doing, and every device.</summary>
public sealed class ServiceStatus
{
    public string Stage { get; set; } = "";
    public bool Busy { get; set; }
    public DateTime StageSince { get; set; }
    public bool Ready { get; set; }
    public bool Attached { get; set; }
    public int? UsbipPort { get; set; }
    public bool UsbipInstalled { get; set; }
    /// <summary>A Leyline app is mapped onto the cables and beating.</summary>
    public bool AppConnected { get; set; }
    public string Version { get; set; } = "";
    public List<CableStatus> Cables { get; set; } = new();
    public List<LogLine> Recent { get; set; } = new();
}

public sealed class CableStatus
{
    public string Name { get; set; } = "";
    public CableDirection Direction { get; set; }
    public bool Enabled { get; set; }
    public string? EndpointId { get; set; }
    public CableState State { get; set; }
    public long Underruns { get; set; }
    public int LagMs { get; set; }
}

public sealed class LogLine
{
    public DateTime At { get; set; }
    public string Text { get; set; } = "";
}
