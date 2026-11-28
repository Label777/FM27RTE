using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    [BepInPlugin(RteProtocol.PluginGuid, RteProtocol.PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginVersion = "0.1.1";

        internal static Plugin Instance { get; private set; }

        internal ConfigEntry<int> Port;
        internal ConfigEntry<string> Token;
        internal ConfigEntry<string> Keywords;
        internal ConfigEntry<bool> ScanAllAssemblies;
        internal ConfigEntry<bool> ResearchOnStart;

        internal string PluginFolder { get; private set; }
        internal string ResearchFolder => Path.Combine(PluginFolder, "research");
        internal TypeScanner Scanner { get; private set; }
        internal MemoryScanner Memory { get; private set; }
        internal DevConsole Dev { get; private set; }
        internal PlayerReader Players { get; private set; }

        private MiniHttpServer _server;

        public override void Load()
        {
            Instance = this;
            PluginFolder = Path.Combine(Paths.PluginPath, "FM27RTE");
            Directory.CreateDirectory(PluginFolder);

            Port = Config.Bind("Связь", "Port", RteProtocol.DefaultPort,
                "Порт локального API (только 127.0.0.1). Приложение FM27 RTE читает его отсюда.");
            Token = Config.Bind("Связь", "Token", "",
                "Секретный токен. Генерируется автоматически при первом запуске.");
            Keywords = Config.Bind("Исследование", "Keywords",
                "Person,Player,Staff,NonPlayer,Human,Club,Team,Contract,Finance,Budget,Injury,Morale,Happiness," +
                "Attribute,Ability,Potential,Condition,Fitness,Sharpness,Wage,Salary,Reputation,Nation,Database," +
                "Transfer,Value,Youth,Academy,Stadium,Facilit,Position,Stats",
                "Ключевые слова для поиска классов игровой базы данных (через запятую).");
            ScanAllAssemblies = Config.Bind("Исследование", "ScanAllAssemblies", false,
                "Сканировать и системные сборки Unity/Il2Cpp (обычно не нужно).");
            ResearchOnStart = Config.Bind("Исследование", "ResearchOnStart", true,
                "Запускать исследование автоматически при старте игры.");

            if (string.IsNullOrWhiteSpace(Token.Value))
            {
                Token.Value = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                Config.Save();
            }

            Scanner = new TypeScanner(Log, ResearchFolder, Keywords.Value, ScanAllAssemblies.Value);
            Memory = new MemoryScanner(Log, ResearchFolder);
            Dev = new DevConsole(Memory, Log, ResearchFolder);
            Players = new PlayerReader(Memory);

            try
            {
                _server = new MiniHttpServer(Port.Value, Token.Value, Log, new ApiRoutes(this).Handle);
                _server.Start();
                Log.LogInfo($"[FM27 RTE] API запущен на 127.0.0.1:{Port.Value}");
            }
            catch (Exception ex)
            {
                Log.LogError($"[FM27 RTE] Не удалось запустить API на порту {Port.Value}: {ex.Message}. " +
                             "Поменяйте Port в BepInEx/config/" + RteProtocol.PluginGuid + ".cfg");
            }

            if (ResearchOnStart.Value)
                Scanner.RunInBackground();

            Log.LogInfo($"[FM27 RTE] v{PluginVersion} загружен. Запись данных отключена до этапа 3.");
        }

        public override bool Unload()
        {
            _server?.Stop();
            return true;
        }

        internal StatusDto BuildStatus()
        {
            string exe = "", ver = "";
            try
            {
                var main = Process.GetCurrentProcess().MainModule;
                exe = Path.GetFileName(main?.FileName ?? "");
                ver = main?.FileVersionInfo?.ProductVersion ?? main?.FileVersionInfo?.FileVersion ?? "";
            }
            catch { /* не критично */ }

            string bep = "";
            try { bep = typeof(Paths).Assembly.GetName().Version?.ToString() ?? ""; } catch { }

            return new StatusDto
            {
                ApiVersion = RteProtocol.ApiVersion,
                PluginVersion = PluginVersion,
                GameExe = exe,
                GameVersion = ver,
                BepInExVersion = bep,
                ResearchDone = Scanner.Summary != null,
                ResearchRunning = Scanner.IsRunning,
                DataMapReady = true,
                SaveLoaded = null,
                WriteEnabled = false,
                MemoryRunning = Memory.IsRunning,
                MemoryDone = Memory.Done,
                MemoryMessage = Memory.Message,
                DevRunning = Dev.IsRunning,
                DevMessage = Dev.Message,
                Message = Scanner.IsRunning
                    ? "Идёт исследование классов игры…"
                    : Scanner.Summary == null
                        ? "Исследование ещё не запускалось."
                        : "Этап 2: поиск и карточка игрока (только чтение)."
            };
        }
    }
}
