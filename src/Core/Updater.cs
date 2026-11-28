using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace FM27RTE.Core;

/// <summary>
/// Автообновление приложения и плагина.
/// Приложение: скачивает архив релиза, распаковывает во временную папку и запускает
/// PowerShell-скрипт, который ждёт закрытия программы, копирует файлы поверх и перезапускает её.
/// Плагин: когда игра закрыта, кладёт в игру плагин из папки приложения, если он новее.
/// </summary>
public static class Updater
{
    public static string AppDir => AppContext.BaseDirectory.TrimEnd('\\', '/');

    public static string LogPath => Path.Combine(AppDir, "update.log");

    /// <summary>Пишет строку в update.log рядом с программой (туда же пишет и скрипт замены).</summary>
    public static void Log(string message)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{UpdateChecker.Current.ToString(3)}] {message}{Environment.NewLine}";
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 512 * 1024) fi.Delete(); // не даём логу разрастись
            File.AppendAllText(LogPath, line, new UTF8Encoding(true));
        }
        catch { /* нет прав на запись — не страшно */ }
    }

    public static bool CanWriteAppDir()
    {
        try
        {
            var probe = Path.Combine(AppDir, ".write_test_" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Скачивает и подготавливает обновление, запускает скрипт замены.
    /// После успешного вызова приложение должно сразу закрыться.
    /// </summary>
    public static async Task PrepareAndLaunchAsync(UpdateInfo info, IProgress<string> log)
    {
        if (info.ZipUrl == null) throw new InvalidOperationException("В релизе нет архива программы.");
        if (!CanWriteAppDir())
            throw new UnauthorizedAccessException(
                "Нет прав на запись в папку программы. Перенесите папку FM27RTE, например, в Документы.");

        var root = Path.Combine(Path.GetTempPath(), "FM27RTE_update_" + Guid.NewGuid().ToString("N"));
        var zipPath = Path.Combine(root, "update.zip");
        var extract = Path.Combine(root, "files");
        Directory.CreateDirectory(extract);

        log.Report($"Скачиваю версию {info.Latest.ToString(3)}…");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("FM27RTE");
            using var resp = await http.GetAsync(info.ZipUrl, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(zipPath);
            await resp.Content.CopyToAsync(fs);
        }

        log.Report("Распаковываю…");
        ZipFile.ExtractToDirectory(zipPath, extract);
        // Архив может содержать файлы в корне или во вложенной папке — ищем, где лежит exe.
        var exe = Directory.GetFiles(extract, "FM27RTE.exe", SearchOption.AllDirectories).FirstOrDefault()
                  ?? throw new InvalidOperationException("В архиве обновления нет FM27RTE.exe.");
        var src = Path.GetDirectoryName(exe)!;

        var script = Path.Combine(root, "update.ps1");
        File.WriteAllText(script, BuildScript(Environment.ProcessId, src, AppDir, root, info.Latest.ToString(3)),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)); // BOM — чтобы кириллица в путях не ломалась

        log.Report("Перезапускаю программу…");
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    private static string BuildScript(int pid, string src, string dst, string root, string version) => $@"
$ErrorActionPreference = 'Stop'
$log = Join-Path {Q(dst)} 'update.log'
function Write-Log($m) {{ Add-Content -Path $log -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $m) -Encoding UTF8 }}
try {{
  Write-Log 'Обновление до {version}: жду закрытия программы'
  try {{ Wait-Process -Id {pid} -Timeout 60 -ErrorAction SilentlyContinue }} catch {{ }}
  Start-Sleep -Milliseconds 700
  # robocopy есть в любой Windows: сам повторяет попытки, если файл ещё занят. Код < 8 — успех.
  & robocopy.exe {Q(src)} {Q(dst)} /E /R:20 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
  $ok = $LASTEXITCODE -lt 8
  Write-Log ('robocopy: код ' + $LASTEXITCODE)
  if ($ok) {{ Write-Log 'Файлы обновлены' }} else {{ Write-Log 'ОШИБКА: не удалось заменить файлы' }}
  Start-Process -FilePath (Join-Path {Q(dst)} 'FM27RTE.exe') -ArgumentList '--updated', '{version}'
}} catch {{
  Write-Log ('ОШИБКА: ' + $_.Exception.Message)
  Start-Process -FilePath (Join-Path {Q(dst)} 'FM27RTE.exe')
}} finally {{
  Start-Sleep -Seconds 2
  Remove-Item -Path {Q(root)} -Recurse -Force -ErrorAction SilentlyContinue
}}
";

    // ---------- плагин в игре ----------

    public static string BundledPluginPath => Path.Combine(AppDir, "plugin", "FM27RTE.Plugin.dll");

    public static Version? DllVersion(string path)
    {
        try { return File.Exists(path) ? UpdateChecker.Normalize(AssemblyName.GetAssemblyName(path).Version) : null; }
        catch { return null; }
    }

    /// <summary>Плагин в игре старше того, что лежит рядом с программой.</summary>
    public static bool PluginUpdatePending(string game)
    {
        if (!Installer.IsPluginInstalled(game)) return false;
        var bundled = DllVersion(BundledPluginPath);
        var installed = DllVersion(Installer.PluginDll(game));
        return bundled != null && (installed == null || bundled > installed);
    }

    /// <summary>Обновляет плагин в игре. Вызывать только когда игра закрыта.</summary>
    public static bool TryUpdatePlugin(string game, out string message)
    {
        message = "";
        if (!PluginUpdatePending(game)) return false;
        try
        {
            File.Copy(BundledPluginPath, Installer.PluginDll(game), overwrite: true);
            message = $"Плагин в игре обновлён до {DllVersion(BundledPluginPath)?.ToString(3)}.";
            return true;
        }
        catch (Exception ex)
        {
            message = "Не удалось обновить плагин в игре: " + ex.Message;
            return false;
        }
    }
}
