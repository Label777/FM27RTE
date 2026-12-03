using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FM27RTE.Host;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    internal static class Resp
    {
        public static HttpResponseData Json(object o, int status = 200) =>
            new HttpResponseData { Status = status, Body = JsonSerializer.Serialize(o, RteProtocol.Json) };

        public static HttpResponseData Error(string message, int status) => Json(new ErrorDto { Error = message }, status);
    }

    /// <summary>Точка входа логики: создаётся загрузчиком при каждой (пере)загрузке FM27RTE.Logic.bin.</summary>
    public sealed class LogicMain : IRteLogic
    {
        internal IRteHost Host { get; private set; }
        internal string ResearchFolder => Path.Combine(Host.PluginFolder, "research");
        internal TypeScanner Scanner { get; private set; }
        internal MemoryScanner Memory { get; private set; }
        internal DevConsole Dev { get; private set; }
        internal PlayerReader Players { get; private set; }
        internal PlayerEditor Editor { get; private set; }
        internal TransferService Transfers { get; private set; }
        internal ScoutService Scout { get; private set; }
        internal ShortlistService Shortlists { get; private set; }
        private ApiRoutes _routes;

        public string Version =>
            UpdateVersion(typeof(LogicMain).Assembly.GetName().Version);

        private static string UpdateVersion(Version v) => v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";

        public bool IsBusy => Scanner.IsRunning || Memory.IsRunning || Dev.IsRunning;

        public void Init(IRteHost host)
        {
            Host = host;
            Directory.CreateDirectory(ResearchFolder);
            Scanner = new TypeScanner(host.Log, ResearchFolder, host.Keywords, host.ScanAllAssemblies);
            Memory = new MemoryScanner(host.Log, ResearchFolder);
            Players = new PlayerReader(Memory);
            Dev = new DevConsole(Memory, host.Log, ResearchFolder) { Players = Players };
            Transfers = new TransferService(Memory, Players);
            Editor = new PlayerEditor(Players, ResearchFolder) { Transfers = Transfers };
            Dev.Transfers = Transfers;
            Dev.Editor = Editor;
            Shortlists = new ShortlistService(Memory, Transfers);
            Scout = new ScoutService(Players, Transfers) { Shortlists = Shortlists };
            _routes = new ApiRoutes(this);
            if (host.ResearchOnStart) Scanner.RunInBackground();
        }

        public HttpResponseData Handle(HttpRequestData request) => _routes.Handle(request);

        public void Dispose() => Memory?.Dispose();

        internal StatusDto BuildStatus()
        {
            string exe = "", ver = "";
            try
            {
                var main = Process.GetCurrentProcess().MainModule;
                exe = Path.GetFileName(main?.FileName ?? "");
                ver = main?.FileVersionInfo?.ProductVersion ?? main?.FileVersionInfo?.FileVersion ?? "";
            }
            catch { }

            string bep = "";
            try { bep = typeof(BepInEx.Paths).Assembly.GetName().Version?.ToString() ?? ""; } catch { }

            return new StatusDto
            {
                ApiVersion = RteProtocol.ApiVersion,
                PluginVersion = Version,
                HostVersion = Host.HostVersion,
                GameExe = exe,
                GameVersion = ver,
                BepInExVersion = bep,
                ResearchDone = Scanner.Summary != null,
                ResearchRunning = Scanner.IsRunning,
                DataMapReady = true,
                SaveLoaded = null,
                WriteEnabled = true,
                MemoryRunning = Memory.IsRunning,
                MemoryDone = Memory.Done,
                MemoryMessage = Memory.Message,
                DevRunning = Dev.IsRunning,
                DevMessage = Dev.Message,
                Message = "Этап 3: поиск, карточка и изменение игроков. " + Host.LogicInfo
            };
        }
    }
}
