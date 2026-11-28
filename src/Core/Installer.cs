using System.IO.Compression;
using System.Text.Json;
using FM27RTE.Shared;

namespace FM27RTE.Core;

/// <summary>Ставит BepInEx 6 IL2CPP и плагин FM27 RTE в папку игры и умеет всё убрать.</summary>
public class Installer
{
    // FM26 требует BepInEx 6 IL2CPP be.755 или новее (be.674 не запускает игру). Для FM27 проверим на этапе 1.
    public const string DefaultBepInExUrl =
        "https://builds.bepinex.dev/projects/bepinex_be/755/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.755%2B3fab71a.zip";

    private const string ManifestName = "install_manifest.json";
    private readonly HttpClient _http;

    public Installer(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public static string PluginDir(string game) => Path.Combine(game, "BepInEx", "plugins", "FM27RTE");
    public static string PluginDll(string game) => Path.Combine(PluginDir(game), "FM27RTE.Plugin.dll");
    public const string LogicFileName = "FM27RTE.Logic.bin";
    public static string LogicPath(string game) => Path.Combine(PluginDir(game), LogicFileName);
    public static bool IsBepInExInstalled(string game) =>
        File.Exists(Path.Combine(game, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"));
    public static bool IsPluginInstalled(string game) => File.Exists(PluginDll(game));
    public static bool IsInteropGenerated(string game)
    {
        var d = Path.Combine(game, "BepInEx", "interop");
        return Directory.Exists(d) && Directory.EnumerateFiles(d, "*.dll").Any();
    }

    public async Task InstallAsync(string game, string pluginSourceFolder, string bepInExUrl, IProgress<string> log)
    {
        var manifest = ReadManifest(game) ?? new InstallManifest();

        if (!IsBepInExInstalled(game))
        {
            log.Report("Скачиваю BepInEx 6 IL2CPP…");
            var zipPath = Path.Combine(Path.GetTempPath(), "fm27rte_bepinex.zip");
            using (var resp = await _http.GetAsync(bepInExUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zipPath);
                await resp.Content.CopyToAsync(fs);
            }

            log.Report("Распаковываю BepInEx в папку игры…");
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    var dest = Path.GetFullPath(Path.Combine(game, entry.FullName));
                    if (!dest.StartsWith(Path.GetFullPath(game), StringComparison.OrdinalIgnoreCase))
                        continue; // защита от путей вида ../
                    if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(dest); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (File.Exists(dest)) continue; // чужие файлы не перезаписываем
                    entry.ExtractToFile(dest);
                    manifest.BepInExFiles.Add(Path.GetRelativePath(game, dest));
                }
            }
            File.Delete(zipPath);
            manifest.InstalledBepInEx = true;
            log.Report("BepInEx установлен.");
        }
        else
        {
            log.Report("BepInEx уже установлен — оставляю как есть.");
        }

        var src = Path.Combine(pluginSourceFolder, "FM27RTE.Plugin.dll");
        if (!File.Exists(src))
            throw new FileNotFoundException("Не найден плагин рядом с приложением: " + src);

        Directory.CreateDirectory(PluginDir(game));
        File.Copy(src, PluginDll(game), overwrite: true);
        var logic = Path.Combine(pluginSourceFolder, LogicFileName);
        if (File.Exists(logic)) File.Copy(logic, LogicPath(game), overwrite: true);
        manifest.PluginVersion = typeof(Installer).Assembly.GetName().Version?.ToString(3) ?? "";
        WriteManifest(game, manifest);
        log.Report("Плагин FM27 RTE скопирован в " + PluginDir(game));

        if (!IsInteropGenerated(game))
            log.Report("Теперь запустите игру. Первый запуск с BepInEx идёт дольше обычного (до нескольких минут): " +
                       "BepInEx создаёт interop-сборки. Дождитесь главного меню.");
    }

    public void Uninstall(string game, IProgress<string> log)
    {
        var manifest = ReadManifest(game);

        if (Directory.Exists(PluginDir(game)))
        {
            Directory.Delete(PluginDir(game), recursive: true);
            log.Report("Плагин FM27 RTE удалён.");
        }

        var cfg = Path.Combine(game, "BepInEx", "config", RteProtocol.PluginGuid + ".cfg");
        if (File.Exists(cfg)) File.Delete(cfg);

        if (manifest?.InstalledBepInEx != true)
        {
            log.Report("BepInEx ставили не мы — его не трогаю.");
            return;
        }

        var plugins = Path.Combine(game, "BepInEx", "plugins");
        if (Directory.Exists(plugins) && Directory.EnumerateFileSystemEntries(plugins).Any())
        {
            log.Report("В BepInEx/plugins есть другие моды — BepInEx оставляю, чтобы они работали.");
            return;
        }

        foreach (var rel in manifest.BepInExFiles)
        {
            var f = Path.Combine(game, rel);
            if (File.Exists(f)) File.Delete(f);
        }
        // Убираем опустевшие папки, которые создал BepInEx (например, dotnet\).
        foreach (var dir in manifest.BepInExFiles
                     .Select(rel => Path.GetDirectoryName(Path.Combine(game, rel))!)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(d => d.Length))
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()
                && !string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), Path.GetFullPath(game).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase))
                Directory.Delete(dir);
        }
        var bep = Path.Combine(game, "BepInEx");
        if (Directory.Exists(bep)) Directory.Delete(bep, recursive: true); // interop, cache, логи
        log.Report("BepInEx удалён. Игра вернулась в исходное состояние.");
    }

    private static string ManifestPath(string game) =>
        Path.Combine(game, "BepInEx", "fm27rte_" + ManifestName);

    private static InstallManifest? ReadManifest(string game)
    {
        try
        {
            var p = ManifestPath(game);
            return File.Exists(p) ? JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(p)) : null;
        }
        catch { return null; }
    }

    private static void WriteManifest(string game, InstallManifest m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ManifestPath(game))!);
        File.WriteAllText(ManifestPath(game), JsonSerializer.Serialize(m, new JsonSerializerOptions { WriteIndented = true }));
    }

    public class InstallManifest
    {
        public bool InstalledBepInEx { get; set; }
        public string PluginVersion { get; set; } = "";
        public List<string> BepInExFiles { get; set; } = new();
    }
}
