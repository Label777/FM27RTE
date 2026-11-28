using System;
using System.IO;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using FM27RTE.Host;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Загрузчик. Регистрируется в BepInEx, поднимает локальный API и загружает логику
    /// из FM27RTE.Logic.bin (с перезагрузкой при изменении файла — без перезапуска игры).
    /// </summary>
    [BepInPlugin(PluginGuid, "FM27 RTE", PluginVersion)]
    public class Plugin : BasePlugin, IRteHost
    {
        public const string PluginGuid = "com.label777.fm27rte";
        public const string PluginVersion = "0.1.0";
        public const int ApiVersion = 2;
        public const int DefaultPort = 27271;
        public const string LogicFileName = "FM27RTE.Logic.bin";

        private ConfigEntry<int> _port;
        private ConfigEntry<string> _token;
        private ConfigEntry<string> _keywords;
        private ConfigEntry<bool> _scanAll;
        private ConfigEntry<bool> _researchOnStart;
        private MiniHttpServer _server;
        private LogicHost _logicHost;

        // IRteHost
        ManualLogSource IRteHost.Log => Log;
        public string PluginFolder { get; private set; }
        public string HostVersion => PluginVersion;
        public int HostApiVersion => ApiVersion;
        public string Keywords => _keywords.Value;
        public bool ScanAllAssemblies => _scanAll.Value;
        public bool ResearchOnStart => _researchOnStart.Value;
        public string LogicInfo => _logicHost == null ? "" :
            $"логика v{_logicHost.LogicVersion}, загружена {_logicHost.LoadedAt:HH:mm:ss}" +
            (string.IsNullOrEmpty(_logicHost.LastError) ? "" : "; ошибка: " + _logicHost.LastError);

        public override void Load()
        {
            PluginFolder = Path.Combine(Paths.PluginPath, "FM27RTE");
            Directory.CreateDirectory(PluginFolder);

            _port = Config.Bind("Связь", "Port", DefaultPort,
                "Порт локального API (только 127.0.0.1). Приложение FM27 RTE читает его отсюда.");
            _token = Config.Bind("Связь", "Token", "",
                "Секретный токен. Генерируется автоматически при первом запуске.");
            _keywords = Config.Bind("Исследование", "Keywords",
                "Person,Player,Staff,NonPlayer,Human,Club,Team,Contract,Finance,Budget,Injury,Morale,Happiness," +
                "Attribute,Ability,Potential,Condition,Fitness,Sharpness,Wage,Salary,Reputation,Nation,Database," +
                "Transfer,Value,Youth,Academy,Stadium,Facilit,Position,Stats",
                "Ключевые слова для поиска классов игровой базы данных (через запятую).");
            _scanAll = Config.Bind("Исследование", "ScanAllAssemblies", false,
                "Сканировать и системные сборки Unity/Il2Cpp (обычно не нужно).");
            _researchOnStart = Config.Bind("Исследование", "ResearchOnStart", true,
                "Запускать исследование автоматически при старте игры.");

            if (string.IsNullOrWhiteSpace(_token.Value))
            {
                _token.Value = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                Config.Save();
            }

            _logicHost = new LogicHost(Path.Combine(PluginFolder, LogicFileName), this, Log);
            _logicHost.EnsureFresh(force: true);

            try
            {
                _server = new MiniHttpServer(_port.Value, _token.Value, Log, _logicHost.Handle);
                _server.Start();
                Log.LogInfo($"[FM27 RTE] Загрузчик v{PluginVersion}: API на 127.0.0.1:{_port.Value}");
            }
            catch (Exception ex)
            {
                Log.LogError($"[FM27 RTE] Не удалось запустить API на порту {_port.Value}: {ex.Message}. " +
                             "Поменяйте Port в BepInEx/config/" + PluginGuid + ".cfg");
            }
        }

        public override bool Unload()
        {
            _server?.Stop();
            _logicHost?.Shutdown();
            return true;
        }
    }
}
