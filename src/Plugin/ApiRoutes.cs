using System;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Маршруты локального API.
    /// Этап 1: статус и исследование. Чтение игроков — этап 2, запись — этап 3.
    /// </summary>
    internal class ApiRoutes
    {
        private readonly Plugin _p;
        public ApiRoutes(Plugin p) { _p = p; }

        public HttpResponseData Handle(HttpRequestData r)
        {
            switch (r.Method + " " + r.Path.TrimEnd('/'))
            {
                case "GET /api/status":
                    return HttpResponseData.Json(_p.BuildStatus());

                case "POST /api/research/run":
                    return _p.Scanner.RunInBackground(withSchema: true)
                        ? HttpResponseData.Json(_p.BuildStatus(), 202)
                        : HttpResponseData.Error("Исследование уже идёт", 409);

                case "POST /api/memory/run":
                {
                    MemoryRequestDto req = null;
                    try { req = System.Text.Json.JsonSerializer.Deserialize<MemoryRequestDto>(r.Body ?? "", RteProtocol.Json); } catch { }
                    req ??= new MemoryRequestDto();
                    return _p.Memory.RunInBackground(req.Values, req.Name)
                        ? HttpResponseData.Json(_p.BuildStatus(), 202)
                        : HttpResponseData.Error("Поиск в памяти уже идёт", 409);
                }

                case "POST /api/dev/run":
                {
                    DevRequestDto req = null;
                    try { req = System.Text.Json.JsonSerializer.Deserialize<DevRequestDto>(r.Body ?? "", RteProtocol.Json); } catch { }
                    return _p.Dev.RunInBackground(req?.Commands ?? "")
                        ? HttpResponseData.Json(_p.BuildStatus(), 202)
                        : HttpResponseData.Error("Консоль уже выполняет команды", 409);
                }

                case "GET /api/research":
                    return _p.Scanner.Summary != null
                        ? HttpResponseData.Json(_p.Scanner.Summary)
                        : HttpResponseData.Error("Исследование ещё не готово", 404);

                case "GET /api/research/type":
                    r.Query.TryGetValue("name", out var name);
                    var d = _p.Scanner.GetDetail(name);
                    return d != null ? HttpResponseData.Json(d) : HttpResponseData.Error("Тип не найден: " + name, 404);

                case "GET /api/players":
                {
                    r.Query.TryGetValue("q", out var q);
                    int max = r.Query.TryGetValue("max", out var m) && int.TryParse(m, out var mm) ? Math.Clamp(mm, 1, 500) : 100;
                    bool rebuild = r.Query.TryGetValue("rebuild", out var rb) && rb == "1";
                    return HttpResponseData.Json(_p.Players.Search(q ?? "", max, rebuild));
                }

                case "GET /api/player":
                {
                    r.Query.TryGetValue("id", out var id);
                    var pl = _p.Players.Get(id ?? "");
                    return pl != null ? HttpResponseData.Json(pl) : HttpResponseData.Error("Игрок не найден (возможно, объект в памяти сменился — повторите поиск)", 404);
                }

                case "POST /api/edit":
                case "POST /api/undo":
                    return HttpResponseData.Error(
                        "Запись появится на этапе 3.", 501);

                default:
                    return HttpResponseData.Error("Нет такого метода: " + r.Method + " " + r.Path, 404);
            }
        }
    }
}
