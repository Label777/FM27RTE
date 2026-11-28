using System;
using System.Collections.Generic;
using BepInEx.Logging;

namespace FM27RTE.Host
{
    // Контракт между загрузчиком (FM27RTE.Plugin.dll, меняется редко) и логикой
    // (FM27RTE.Logic.bin, обновляется без перезапуска игры). Меняйте этот файл только вместе с версией API хоста.

    public class HttpRequestData
    {
        public string Method = "GET";
        public string Path = "/";
        public Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Body = "";
    }

    public class HttpResponseData
    {
        public int Status = 200;
        public string Body = "{}";
    }

    public interface IRteHost
    {
        ManualLogSource Log { get; }
        string PluginFolder { get; }
        string HostVersion { get; }
        int HostApiVersion { get; }
        string Keywords { get; }
        bool ScanAllAssemblies { get; }
        bool ResearchOnStart { get; }
        /// <summary>Когда загружена текущая логика и была ли ошибка при последней попытке перезагрузки.</summary>
        string LogicInfo { get; }
    }

    public interface IRteLogic : IDisposable
    {
        void Init(IRteHost host);
        HttpResponseData Handle(HttpRequestData request);
        /// <summary>Идёт фоновая работа — перезагружать логику сейчас нельзя.</summary>
        bool IsBusy { get; }
        string Version { get; }
    }
}
