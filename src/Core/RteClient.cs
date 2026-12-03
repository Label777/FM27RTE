using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FM27RTE.Shared;

namespace FM27RTE.Core;

public record PluginConnection(int Port, string Token);

/// <summary>Клиент локального API плагина. Порт и токен берёт из конфига BepInEx в папке игры.</summary>
public class RteClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    // Первый поиск строит индекс игроков (сканирование памяти) — нужен запас по времени.
    private readonly HttpClient _slow = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly HttpClient _bulk = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Вся база игроков для «Скаута» (десятки тысяч строк, первый раз — со сканированием памяти).</summary>
    public async Task<ScoutResultDto?> LoadScoutAsync(PluginConnection c)
    {
        using var resp = await _bulk.SendAsync(Req(HttpMethod.Get, c, "/api/scout"), HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<ScoutResultDto>(RteProtocol.Json);
    }

    public static string ConfigPath(string game) =>
        Path.Combine(game, "BepInEx", "config", RteProtocol.PluginGuid + ".cfg");

    public static PluginConnection? ReadConnection(string game)
    {
        var p = ConfigPath(game);
        if (!File.Exists(p)) return null;
        var text = File.ReadAllText(p);
        var port = Regex.Match(text, @"^\s*Port\s*=\s*(\d+)", RegexOptions.Multiline);
        var token = Regex.Match(text, @"^\s*Token\s*=\s*([0-9a-fA-F]+)", RegexOptions.Multiline);
        if (!token.Success) return null;
        return new PluginConnection(port.Success ? int.Parse(port.Groups[1].Value) : RteProtocol.DefaultPort,
            token.Groups[1].Value);
    }

    private HttpRequestMessage Req(HttpMethod m, PluginConnection c, string path)
    {
        var r = new HttpRequestMessage(m, $"http://127.0.0.1:{c.Port}{path}");
        r.Headers.Add(RteProtocol.TokenHeader, c.Token);
        return r;
    }

    public async Task<StatusDto?> GetStatusAsync(PluginConnection c)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Get, c, "/api/status"));
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<StatusDto>(RteProtocol.Json);
        }
        catch { return null; }
    }

    public async Task<string?> RunResearchAsync(PluginConnection c)
    {
        using var resp = await _http.SendAsync(Req(HttpMethod.Post, c, "/api/research/run"));
        if (resp.IsSuccessStatusCode) return null;
        var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
        return err?.Error ?? resp.StatusCode.ToString();
    }

    public async Task<string?> RunMemoryAsync(PluginConnection c, string values, string name)
    {
        var req = Req(HttpMethod.Post, c, "/api/memory/run");
        // StringContent отправляет Content-Length (JsonContent шлёт chunked — мини-сервер плагина 0.1.6 его не понимал).
        var json = System.Text.Json.JsonSerializer.Serialize(new MemoryRequestDto { Values = values, Name = name }, RteProtocol.Json);
        req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req);
        if (resp.IsSuccessStatusCode) return null;
        var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
        return err?.Error ?? resp.StatusCode.ToString();
    }

    public async Task<string?> RunDevAsync(PluginConnection c, string commands)
    {
        var req = Req(HttpMethod.Post, c, "/api/dev/run");
        var json = System.Text.Json.JsonSerializer.Serialize(new DevRequestDto { Commands = commands }, RteProtocol.Json);
        req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req);
        if (resp.IsSuccessStatusCode) return null;
        var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
        return err?.Error ?? resp.StatusCode.ToString();
    }

    public async Task<PlayerSearchResultDto?> SearchPlayersAsync(PluginConnection c, string query, bool rebuild = false, string kind = "all")
    {
        using var resp = await _slow.SendAsync(Req(HttpMethod.Get, c,
            "/api/players?max=200&kind=" + kind + "&q=" + Uri.EscapeDataString(query) + (rebuild ? "&rebuild=1" : "")));
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<PlayerSearchResultDto>(RteProtocol.Json);
    }

    public async Task<PlayerDto?> GetPlayerAsync(PluginConnection c, string id)
    {
        using var resp = await _slow.SendAsync(Req(HttpMethod.Get, c, "/api/player?id=" + Uri.EscapeDataString(id)));
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<PlayerDto>(RteProtocol.Json);
    }

    private async Task<T?> PostAsync<T>(PluginConnection c, string path, object body)
    {
        var req = Req(HttpMethod.Post, c, path);
        req.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body, RteProtocol.Json), System.Text.Encoding.UTF8, "application/json");
        using var resp = await _slow.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<T>(RteProtocol.Json);
    }

    public Task<EditResultDto?> EditAsync(PluginConnection c, string id, string field, string value) =>
        PostAsync<EditResultDto>(c, "/api/edit", new EditRequestDto { Id = id, Field = field, Value = value });

    public Task<EditRecordDto?> UndoAsync(PluginConnection c, int seq) =>
        PostAsync<EditRecordDto>(c, "/api/undo", new UndoRequestDto { Seq = seq });

    public Task<EditResultDto?> TransferAsync(PluginConnection c, string playerId, string teamId) =>
        PostAsync<EditResultDto>(c, "/api/transfer", new TransferRequestDto { PlayerId = playerId, TeamId = teamId });

    public Task<EditResultDto?> ReleaseAsync(PluginConnection c, string playerId) =>
        PostAsync<EditResultDto>(c, "/api/release", new TransferRequestDto { PlayerId = playerId });

    public async Task<List<TeamBriefDto>?> FindTeamsAsync(PluginConnection c, string query)
    {
        using var resp = await _slow.SendAsync(Req(HttpMethod.Get, c, "/api/teams?max=40&q=" + Uri.EscapeDataString(query)));
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<List<TeamBriefDto>>(RteProtocol.Json);
    }

    public async Task<ShortlistsDto?> GetShortlistsAsync(PluginConnection c)
    {
        using var resp = await _slow.SendAsync(Req(HttpMethod.Get, c, "/api/shortlists"));
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(RteProtocol.Json);
            throw new InvalidOperationException(err?.Error ?? resp.StatusCode.ToString());
        }
        return await resp.Content.ReadFromJsonAsync<ShortlistsDto>(RteProtocol.Json);
    }

    public async Task<TeamBriefDto?> GetMyTeamAsync(PluginConnection c)
    {
        using var resp = await _slow.SendAsync(Req(HttpMethod.Get, c, "/api/myteam"));
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<TeamBriefDto>(RteProtocol.Json);
    }

    public async Task<List<EditRecordDto>?> GetJournalAsync(PluginConnection c)
    {
        using var resp = await _http.SendAsync(Req(HttpMethod.Get, c, "/api/journal"));
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<List<EditRecordDto>>(RteProtocol.Json);
    }

    public async Task<ResearchSummaryDto?> GetResearchAsync(PluginConnection c)
    {
        using var resp = await _http.SendAsync(Req(HttpMethod.Get, c, "/api/research"));
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ResearchSummaryDto>(RteProtocol.Json);
    }

    public async Task<TypeDetailDto?> GetTypeAsync(PluginConnection c, string fullName)
    {
        using var resp = await _http.SendAsync(Req(HttpMethod.Get, c, "/api/research/type?name=" + Uri.EscapeDataString(fullName)));
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<TypeDetailDto>(RteProtocol.Json);
    }

    /// <summary>Запущена ли игра из указанной папки.</summary>
    public static bool IsGameRunning(string? game)
    {
        if (string.IsNullOrEmpty(game) || !Directory.Exists(game)) return false;
        try
        {
            // Проверяем все exe из папки игры: имя exe у FM27 может отличаться от ожидаемого.
            foreach (var exe in Directory.GetFiles(game, "*.exe"))
            {
                var name = Path.GetFileNameWithoutExtension(exe);
                if (name.StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase)) continue;
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return true;
            }
        }
        catch { }
        return false;
    }
}
