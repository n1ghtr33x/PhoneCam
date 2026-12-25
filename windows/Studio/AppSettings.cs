using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PhoneCam.Core.Net;
using PhoneCam.Core.Vanish;
using PhoneCam.Core.Video;

namespace PhoneCam.Studio;

/// <summary>Настройки студии в %AppData%\PhoneCam\settings.json.</summary>
public sealed record AppSettings
{
    /// <summary>По этому идентификатору телефон узнаёт разрешённый компьютер.</summary>
    public string ClientId { get; init; } = Guid.NewGuid().ToString();
    public ConnectionTarget Target { get; init; } = ConnectionTarget.Auto;
    public string ManualAddress { get; init; } = "";
    /// <summary>Где телефон нашёлся в прошлый раз.</summary>
    public string LastAddress { get; init; } = "";
    public PictureOptions Picture { get; init; } = new();
    public VanishOptions Vanish { get; init; } = new();
    public DecoderKind Decoder { get; init; }
    public string? AudioDeviceId { get; init; }
    public bool MinimizeToTray { get; init; } = true;
    public bool CloseToTray { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>PHONECAM_DATA переносит настройки в другую папку, например для отладки.</summary>
    public static string Directory { get; } = Environment.GetEnvironmentVariable("PHONECAM_DATA") is { Length: > 0 } custom
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneCam");

    /// <summary>Отладочный экземпляр не трогает камеру и память обычной студии.</summary>
    public static bool IsIsolated { get; } = Environment.GetEnvironmentVariable("PHONECAM_DATA") is { Length: > 0 };

    private static string FilePath => Path.Combine(Directory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject json)
            {
                VanishOptions.Upgrade(json[nameof(Vanish)]);
                if (json.Deserialize<AppSettings>(Json) is { } saved) return saved;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        var created = new AppSettings();
        created.Save(); // ClientId должен сохраниться сразу, иначе телефон будет спрашивать каждый раз
        return created;
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
