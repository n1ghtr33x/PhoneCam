using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneCam.Core.Protocol;

public sealed record PhoneDevice(string Id, string Name, string Model, string System);

public sealed record FormatCapability(string Resolution, int MaxFps);

public sealed record LensCapability
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public double MinZoom { get; init; } = 1;
    public double MaxZoom { get; init; } = 1;
    public bool HasTorch { get; init; }
    public double MinExposureBias { get; init; }
    public double MaxExposureBias { get; init; }
    public IReadOnlyList<FormatCapability> Formats { get; init; } = [];
    public IReadOnlyList<string> Stabilization { get; init; } = [];
}

public sealed record Capabilities
{
    public IReadOnlyList<LensCapability> Lenses { get; init; } = [];
}

public sealed record CameraSettings
{
    public string Lens { get; init; } = "wide";
    public string Resolution { get; init; } = "1080p";
    public int Fps { get; init; } = 30;
    public int BitrateKbps { get; init; } = 10_000;
    public int KeyframeInterval { get; init; } = 2;
    public double Zoom { get; init; } = 1;
    public double ExposureBias { get; init; }
    public bool AeLock { get; init; }
    public bool AfLock { get; init; }
    public bool WbLock { get; init; }
    public double Torch { get; init; }
    public string Stabilization { get; init; } = "off";
    public bool Mirror { get; init; }
    public string Orientation { get; init; } = "auto";
    public bool Audio { get; init; }
    public bool DimScreen { get; init; }
}

public sealed record PhoneStatus
{
    public double Battery { get; init; } = -1;
    public bool Charging { get; init; }
    public string Thermal { get; init; } = "nominal";
    public string Camera { get; init; } = "stopped";
    public int ActualBitrateKbps { get; init; }
}

/// <summary>Любое управляющее сообщение; заполнены только поля его типа.</summary>
public sealed record ControlMessage
{
    public string Type { get; init; } = "";
    public int? Protocol { get; init; }
    public int? MinProtocol { get; init; }
    public string? ClientId { get; init; }
    public string? Name { get; init; }
    public string? App { get; init; }
    public PhoneDevice? Device { get; init; }
    public Capabilities? Capabilities { get; init; }
    /// <summary>Для set — частичный набор полей, для welcome и state — полный.</summary>
    public JsonElement? Settings { get; init; }
    public PhoneStatus? Status { get; init; }
    public string? Reason { get; init; }
    public string? Message { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static ControlMessage? Parse(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize<ControlMessage>(data, Json); }
        catch (JsonException) { return null; }
    }

    public CameraSettings? ReadSettings() => Settings?.Deserialize<CameraSettings>(Json);

    public static ControlMessage Set(string field, object value) => new()
    {
        Type = "set",
        Settings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [field] = value }, Json),
    };
}
