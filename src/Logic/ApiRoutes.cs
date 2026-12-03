using System;
using FM27RTE.Host;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Маршруты локального API.
    /// Этап 1: статус и исследование. Чтение игроков — этап 2, запись — этап 3.
    /// </summary>
    internal class ApiRoutes
    {
        private readonly LogicMain _p;
        public ApiRoutes(LogicMain p) { _p = p; }

        public HttpResponseData Handle(HttpRequestData r)
        {
            switch (r.Method + " " + r.Path.TrimEnd('/'))
            {
                case "GET /api/status":
                    return Resp.Json(_p.BuildStatus());

                case "POST /api/research/run":
                    return _p.Scanner.RunInBackground(withSchema: true)
                        ? Resp.Json(_p.BuildStatus(), 202)
                        : Resp.Error("Исследование уже идёт", 409);

                case "POST /api/memory/run":
                {
                    MemoryRequestDto req = null;
                    try { req = System.Text.Json.JsonSerializer.Deserialize<MemoryRequestDto>(r.Body ?? "", RteProtocol.Json); } catch { }
                    req ??= new MemoryRequestDto();
                    return _p.Memory.RunInBackground(req.Values, req.Name)
                        ? Resp.Json(_p.BuildStatus(), 202)
                        : Resp.Error("Поиск в памяти уже идёт", 409);
                }

                case "POST /api/dev/run":
                {
                    DevRequestDto req = null;
                    try { req = System.Text.Json.JsonSerializer.Deserialize<DevRequestDto>(r.Body ?? "", RteProtocol.Json); } catch { }
                    return _p.Dev.RunInBackground(req?.Commands ?? "")
                        ? Resp.Json(_p.BuildStatus(), 202)
                        : Resp.Error("Консоль уже выполняет команды", 409);
                }

                case "GET /api/research":
                    return _p.Scanner.Summary != null
                        ? Resp.Json(_p.Scanner.Summary)
                        : Resp.Error("Исследование ещё не готово", 404);

                case "GET /api/research/type":
                    r.Query.TryGetValue("name", out var name);
                    var d = _p.Scanner.GetDetail(name);
                    return d != null ? Resp.Json(d) : Resp.Error("Тип не найден: " + name, 404);

                case "GET /api/players":
                {
                    r.Query.TryGetValue("q", out var q);
                    int max = r.Query.TryGetValue("max", out var m) && int.TryParse(m, out var mm) ? Math.Clamp(mm, 1, 500) : 100;
                    bool rebuild = r.Query.TryGetValue("rebuild", out var rb) && rb == "1";
                    r.Query.TryGetValue("kind", out var kind);
                    return Resp.Json(_p.Players.Search(q ?? "", max, rebuild, string.IsNullOrEmpty(kind) ? "all" : kind));
                }

                case "GET /api/player":
                {
                    r.Query.TryGetValue("id", out var id);
                    var pl = _p.Players.Get(id ?? "");
                    return pl != null ? Resp.Json(pl) : Resp.Error("Игрок не найден (возможно, объект в памяти сменился — повторите поиск)", 404);
                }

                case "POST /api/edit":
                {
                    var req = System.Text.Json.JsonSerializer.Deserialize<EditRequestDto>(r.Body ?? "", RteProtocol.Json);
                    try { return Resp.Json(_p.Editor.Edit(req)); }
                    catch (ArgumentException ex) { return Resp.Error(ex.Message, 400); }
                    catch (InvalidOperationException ex) { return Resp.Error(ex.Message, 409); }
                }

                case "POST /api/undo":
                {
                    var req = System.Text.Json.JsonSerializer.Deserialize<UndoRequestDto>(r.Body ?? "", RteProtocol.Json);
                    try { return Resp.Json(_p.Editor.Undo(req?.Seq ?? 0)); }
                    catch (ArgumentException ex) { return Resp.Error(ex.Message, 400); }
                    catch (InvalidOperationException ex) { return Resp.Error(ex.Message, 409); }
                }

                case "GET /api/scout":
                {
                    bool rebuild = r.Query.TryGetValue("rebuild", out var rb) && rb == "1";
                    try { return Resp.Json(_p.Scout.Load(rebuild)); }
                    catch (InvalidOperationException ex) { return Resp.Error(ex.Message, 409); }
                }

                case "GET /api/shortlists":
                    return Resp.Json(_p.Shortlists.Load());

                case "GET /api/teams":
                {
                    r.Query.TryGetValue("q", out var q);
                    int max = r.Query.TryGetValue("max", out var m) && int.TryParse(m, out var mm) ? Math.Clamp(mm, 1, 200) : 40;
                    return Resp.Json(_p.Transfers.FindTeams(q ?? "", max));
                }

                case "GET /api/myteam":
                {
                    var t = _p.Transfers.MyTeam();
                    return t != null ? Resp.Json(t) : Resp.Error("Не удалось определить ваш клуб", 404);
                }

                case "POST /api/transfer":
                {
                    var req = System.Text.Json.JsonSerializer.Deserialize<TransferRequestDto>(r.Body ?? "", RteProtocol.Json);
                    try { return Resp.Json(_p.Editor.Transfer(req)); }
                    catch (ArgumentException ex) { return Resp.Error(ex.Message, 400); }
                    catch (InvalidOperationException ex) { return Resp.Error(ex.Message, 409); }
                }

                case "POST /api/release":
                {
                    var req = System.Text.Json.JsonSerializer.Deserialize<TransferRequestDto>(r.Body ?? "", RteProtocol.Json);
                    try { return Resp.Json(_p.Editor.Release(req?.PlayerId)); }
                    catch (ArgumentException ex) { return Resp.Error(ex.Message, 400); }
                    catch (InvalidOperationException ex) { return Resp.Error(ex.Message, 409); }
                }

                case "GET /api/journal":
                    return Resp.Json(_p.Editor.Journal());

                default:
                    return Resp.Error("Нет такого метода: " + r.Method + " " + r.Path, 404);
            }
        }
    }
}
