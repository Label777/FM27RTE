using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using BepInEx.Logging;

namespace FM27RTE.Host
{
    /// <summary>
    /// Загружает FM27RTE.Logic.bin в отдельный (выгружаемый) контекст и перезагружает его,
    /// когда файл меняется. Файл читается целиком в память — на диске он не заблокирован,
    /// поэтому программа может заменить его, пока игра запущена.
    /// </summary>
    internal class LogicHost
    {
        private class LogicContext : AssemblyLoadContext
        {
            public LogicContext() : base("FM27RTE.Logic", isCollectible: true) { }
            // null → сборки (BepInEx, этот загрузчик, Il2Cpp*) берутся из основного контекста.
            protected override Assembly Load(AssemblyName name) => null;
        }

        private readonly object _lock = new object();
        private readonly string _path;
        private readonly ManualLogSource _log;
        private readonly IRteHost _host;
        private IRteLogic _logic;
        private LogicContext _ctx;
        private DateTime _loadedStamp;
        private DateTime _lastCheck;

        public string LastError { get; private set; } = "";
        public DateTime LoadedAt { get; private set; }
        public string LogicVersion => _logic?.Version ?? "";

        public LogicHost(string path, IRteHost host, ManualLogSource log)
        {
            _path = path;
            _host = host;
            _log = log;
        }

        public void EnsureFresh(bool force = false)
        {
            lock (_lock)
            {
                if (!force && DateTime.UtcNow - _lastCheck < TimeSpan.FromSeconds(1) && _logic != null) return;
                _lastCheck = DateTime.UtcNow;
                if (!File.Exists(_path))
                {
                    if (_logic == null) LastError = "Нет файла логики: " + _path;
                    return;
                }
                var stamp = File.GetLastWriteTimeUtc(_path);
                if (_logic != null && stamp == _loadedStamp) return;
                if (_logic != null && _logic.IsBusy) return; // перезагрузим, когда закончится фоновая работа

                LogicContext ctx = null;
                try
                {
                    byte[] bytes = ReadShared(_path);
                    ctx = new LogicContext();
                    var asm = ctx.LoadFromStream(new MemoryStream(bytes));
                    var type = asm.GetTypes().FirstOrDefault(t => typeof(IRteLogic).IsAssignableFrom(t) && !t.IsAbstract)
                               ?? throw new InvalidOperationException("В логике нет класса, реализующего IRteLogic.");
                    var logic = (IRteLogic)Activator.CreateInstance(type);
                    logic.Init(_host);

                    var old = _logic;
                    var oldCtx = _ctx;
                    _logic = logic;
                    _ctx = ctx;
                    _loadedStamp = stamp;
                    LoadedAt = DateTime.Now;
                    LastError = "";
                    _log.LogInfo($"[FM27 RTE] Логика v{logic.Version} загружена{(old != null ? " (обновление без перезапуска игры)" : "")}.");

                    if (old != null)
                    {
                        try { old.Dispose(); } catch (Exception ex) { _log.LogWarning("[FM27 RTE] Освобождение старой логики: " + ex.Message); }
                        try { oldCtx?.Unload(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    var inner = ex is ReflectionTypeLoadException rtle && rtle.LoaderExceptions.Length > 0 ? rtle.LoaderExceptions[0] : ex;
                    LastError = "Не удалось загрузить логику: " + inner.Message;
                    _loadedStamp = stamp; // не пытаемся снова, пока файл не поменяется
                    _log.LogError("[FM27 RTE] " + LastError + "\n" + ex);
                    try { ctx?.Unload(); } catch { }
                }
            }
        }

        private static byte[] ReadShared(string path)
        {
            // Программа может как раз записывать файл — пробуем несколько раз.
            for (int i = 0; ; i++)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    return ms.ToArray();
                }
                catch (IOException) when (i < 10)
                {
                    System.Threading.Thread.Sleep(100);
                }
            }
        }

        public HttpResponseData Handle(HttpRequestData req)
        {
            EnsureFresh();
            if (req.Method == "GET" && req.Path.TrimEnd('/') == "/api/host")
                return Json($"{{\"hostVersion\":\"{_host.HostVersion}\",\"logicVersion\":\"{Esc(LogicVersion)}\",\"loadedAt\":\"{LoadedAt:yyyy-MM-dd HH:mm:ss}\",\"error\":\"{Esc(LastError)}\"}}", 200);
            var logic = _logic;
            if (logic == null)
                return Json($"{{\"error\":\"{Esc(LastError.Length > 0 ? LastError : "Логика не загружена")}\"}}", 503);
            return logic.Handle(req);
        }

        public void Shutdown()
        {
            lock (_lock)
            {
                try { _logic?.Dispose(); } catch { }
                try { _ctx?.Unload(); } catch { }
                _logic = null;
                _ctx = null;
            }
        }

        private static HttpResponseData Json(string body, int status) => new HttpResponseData { Status = status, Body = body };

        private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
    }
}
