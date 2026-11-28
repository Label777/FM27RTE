namespace FM27RTE.Core;

/// <summary>Резервная копия последнего сейва FM27 перед изменениями.</summary>
public static class SaveBackup
{
    public static string BackupDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FM27RTE", "backups");

    /// <summary>Папки с сейвами: Документы\Sports Interactive\Football Manager 27*\games (и похожие).</summary>
    public static IEnumerable<string> SaveFolders()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var si = Path.Combine(docs, "Sports Interactive");
        if (!Directory.Exists(si)) yield break;
        foreach (var dir in Directory.GetDirectories(si))
        {
            var name = Path.GetFileName(dir);
            if (!name.Contains("Football Manager", StringComparison.OrdinalIgnoreCase) || !(name.Contains("27") || name.Contains("2027"))) continue;
            var games = Path.Combine(dir, "games");
            if (Directory.Exists(games)) yield return games;
        }
    }

    public static FileInfo? LatestSave() =>
        SaveFolders()
            .SelectMany(d => new DirectoryInfo(d).GetFiles("*.fm", SearchOption.AllDirectories))
            .OrderByDescending(f => f.LastWriteTime)
            .FirstOrDefault();

    /// <summary>Копирует последний сейв. Возвращает путь копии или null, если сейвов не найдено.</summary>
    public static string? BackupLatest()
    {
        var save = LatestSave();
        if (save == null) return null;
        Directory.CreateDirectory(BackupDir);
        var dst = Path.Combine(BackupDir, $"{Path.GetFileNameWithoutExtension(save.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}.fm");
        using (var src = new FileStream(save.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var d = File.Create(dst))
            src.CopyTo(d);
        return dst;
    }
}
