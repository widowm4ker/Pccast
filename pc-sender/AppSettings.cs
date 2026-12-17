using System.Text.Json;

namespace PcCast;

public sealed class AppSettings
{
    public string ClientId { get; set; } = Guid.NewGuid().ToString("N");
    public string LastTv { get; set; } = "";
    public int ResolutionIndex { get; set; } = 0;   // 0 = как на экране, 1 = 1080p, 2 = 720p
    public int Fps { get; set; } = 30;
    public int BitrateMbps { get; set; } = 12;
    public int EncoderIndex { get; set; } = 0;      // 0 = авто
    public int MonitorIndex { get; set; } = 0;
    public string DetectedEncoder { get; set; } = "";

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcCast", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // повреждённый файл — начинаем с настроек по умолчанию
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // не критично
        }
    }
}
