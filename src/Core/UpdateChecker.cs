using System.Text.Json;

namespace FM27RTE.Core;

public record UpdateInfo(Version Latest, string PageUrl, string? ZipUrl);

/// <summary>Проверка новой версии через GitHub Releases (репозиторий публичный, токен не нужен).</summary>
public static class UpdateChecker
{
    public static Version Current => Normalize(typeof(UpdateChecker).Assembly.GetName().Version);

    /// <summary>Сравниваем только X.Y.Z: иначе 0.1.5 и 0.1.5.0 считались бы разными версиями.</summary>
    public static Version Normalize(Version? v) =>
        v == null ? new Version(0, 0, 0) : new Version(v.Major, v.Minor, Math.Max(v.Build, 0));

    public static async Task<UpdateInfo?> CheckAsync(string repo)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FM27RTE");
        using var resp = await http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // релизов ещё нет
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) return null;
        var page = doc.RootElement.GetProperty("html_url").GetString() ?? "";
        string? zip = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    zip = a.GetProperty("browser_download_url").GetString();
            }
        return new UpdateInfo(Normalize(latest), page, zip);
    }
}
