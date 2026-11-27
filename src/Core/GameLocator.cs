using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FM27RTE.Core;

public record GameInstall(string Path, string Source);

/// <summary>Ищет папку Football Manager 2027 в Steam и Epic Games.</summary>
public static class GameLocator
{
    // Точное имя папки FM27 подтвердим на этапе 1; проверяем все правдоподобные варианты.
    private static readonly string[] FolderNames =
    {
        "Football Manager 27", "Football Manager 2027", "FootballManager27", "FootballManager2027", "FM27"
    };

    public static List<GameInstall> FindAll()
    {
        var found = new List<GameInstall>();
        foreach (var lib in SteamLibraries())
            foreach (var name in FolderNames)
            {
                var p = Path.Combine(lib, "steamapps", "common", name);
                if (Validate(p).Ok) found.Add(new GameInstall(p, "Steam"));
            }

        foreach (var p in EpicInstalls())
            if (Validate(p).Ok) found.Add(new GameInstall(p, "Epic Games"));

        return found
            .GroupBy(g => Path.GetFullPath(g.Path).TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>Проверяет, что в папке лежит Unity IL2CPP-игра (FM26/FM27 собраны именно так).</summary>
    public static (bool Ok, string Message, string? ExePath) Validate(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return (false, "Папка не найдена", null);
        if (!File.Exists(Path.Combine(folder, "GameAssembly.dll")))
            return (false, "В папке нет GameAssembly.dll — это не папка игры (нужна та, где лежит exe игры)", null);

        var exe = Directory.GetFiles(folder, "*.exe")
            .Where(e => !Path.GetFileName(e).StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => Path.GetFileName(e).StartsWith("fm", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        if (exe == null) return (false, "В папке нет exe-файла игры", null);
        return (true, "Игра найдена: " + Path.GetFileName(exe), exe);
    }

    private static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string sp)
                roots.Add(sp.Replace('/', '\\'));
            if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) is string ip)
                roots.Add(ip);
        }
        catch { /* не Windows или нет доступа */ }
        roots.Add(@"C:\Program Files (x86)\Steam");

        var libs = new List<string>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            libs.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }
        }
        return libs.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EpicInstalls()
    {
        var dir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.GetFiles(dir, "*.item"))
        {
            string? loc = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                var name = r.TryGetProperty("DisplayName", out var dn) ? dn.GetString() ?? "" : "";
                if (name.Contains("Football Manager", StringComparison.OrdinalIgnoreCase)
                    && (name.Contains("27") || name.Contains("2027"))
                    && r.TryGetProperty("InstallLocation", out var il))
                    loc = il.GetString();
            }
            catch { }
            if (!string.IsNullOrEmpty(loc)) yield return loc;
        }
    }
}
