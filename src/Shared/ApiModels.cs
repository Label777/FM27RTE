// Общие модели API между плагином (внутри игры) и приложением.
// Файл подключается в оба проекта как исходник, отдельной DLL нет.
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FM27RTE.Shared
{
    public static class RteProtocol
    {
        public const string PluginGuid = "com.label777.fm27rte";
        public const string PluginName = "FM27 RTE";
        public const string TokenHeader = "X-RTE-Token";
        public const int DefaultPort = 27271;
        public const int ApiVersion = 1;

        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // кириллица в отчётах без \uXXXX
            WriteIndented = false
        };
    }

    public class StatusDto
    {
        public int ApiVersion { get; set; }
        public string PluginVersion { get; set; } = "";
        public string GameExe { get; set; } = "";
        public string GameVersion { get; set; } = "";
        public string BepInExVersion { get; set; } = "";
        public bool ResearchDone { get; set; }
        public bool ResearchRunning { get; set; }
        /// <summary>Карта данных игры построена — можно читать игроков. Появится на этапе 2.</summary>
        public bool DataMapReady { get; set; }
        /// <summary>null — пока неизвестно (этап 2).</summary>
        public bool? SaveLoaded { get; set; }
        public bool WriteEnabled { get; set; }
        public bool MemoryRunning { get; set; }
        public bool MemoryDone { get; set; }
        public string MemoryMessage { get; set; } = "";
        public bool DevRunning { get; set; }
        public string DevMessage { get; set; } = "";
        public string Message { get; set; } = "";
    }

    public class ResearchSummaryDto
    {
        public string StartedAt { get; set; } = "";
        public double Seconds { get; set; }
        public int AssembliesScanned { get; set; }
        public int TotalTypes { get; set; }
        public int MatchedTypes { get; set; }
        public bool LooksObfuscated { get; set; }
        public string ReportFolder { get; set; } = "";
        public List<string> Assemblies { get; set; } = new List<string>();
        public List<TypeBriefDto> TopTypes { get; set; } = new List<TypeBriefDto>();
        public List<string> Errors { get; set; } = new List<string>();

        // Этап 1б — схема данных из классов *Reference
        public bool SchemaDone { get; set; }
        public int SchemaReferences { get; set; }
        public int SchemaProperties { get; set; }
        public int SchemaErrors { get; set; }
        public string EngineModule { get; set; } = "";
    }

    public class TypeBriefDto
    {
        public string FullName { get; set; } = "";
        public string Assembly { get; set; } = "";
        public string Kind { get; set; } = "";
        public int Score { get; set; }
        public int InstanceMembers { get; set; }
        public int StaticMembers { get; set; }
        public bool HasEntryPointCandidate { get; set; }
    }

    public class TypeDetailDto
    {
        public string FullName { get; set; } = "";
        public string Assembly { get; set; } = "";
        public string Kind { get; set; } = "";
        public List<string> BaseTypes { get; set; } = new List<string>();
        public List<MemberDto> Members { get; set; } = new List<MemberDto>();
        public List<string> Methods { get; set; } = new List<string>();
        public List<string> EnumValues { get; set; } = new List<string>();
    }

    public class MemberDto
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public bool IsStatic { get; set; }
        public bool CanWrite { get; set; }
        public bool EntryPointCandidate { get; set; }
    }

    /// <summary>Запрос на поиск в памяти движка: атрибуты игрока (1–20) и/или имя.</summary>
    public class MemoryRequestDto
    {
        public string Values { get; set; } = "";
        public string Name { get; set; } = "";
    }

    public class DevRequestDto
    {
        public string Commands { get; set; } = "";
    }

    public class ErrorDto
    {
        public string Error { get; set; } = "";
    }
}
