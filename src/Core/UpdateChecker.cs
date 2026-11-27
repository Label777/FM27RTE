using System.Text.Json;

namespace FM27RTE.Core;

public record UpdateInfo(Version Latest, string PageUrl, string? ZipUrl);

/// <summary>
/// Проверка новой версии через GitHub Releases.
/// Полное автообновление (скачать, заменить себя и плагин) — этап 4.
/// </summary>
public static class UpdateChecker
{
    public static Version Current =>
        typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0);

    public static async Task<UpdateInfo?> CheckAsync(string repo)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FM27RTE");
        var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
        using var doc = JsonDocument.Parse(json);
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) return null;
        var page = doc.RootElement.GetProperty("html_url").GetString() ?? "";
        string? zip = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    zip = a.GetProperty("browser_download_url").GetString();
            }
        return new UpdateInfo(latest, page, zip);
    }
}
