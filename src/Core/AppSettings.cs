using System.Text.Json;

namespace FM27RTE.Core;

/// <summary>Настройки приложения в %AppData%\FM27RTE\settings.json.</summary>
public class AppSettings
{
    public string? GamePath { get; set; }
    public string BepInExUrl { get; set; } = Installer.DefaultBepInExUrl;
    public string UpdateRepo { get; set; } = "Label777/FM27RTE";
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Название клуба пользователя (как в FM, например «R. Madrid») — для кнопки «Трансфер в мой клуб».</summary>
    public string? MyClub { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FM27RTE", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
