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
        public const int ApiVersion = 2;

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
        /// <summary>Версия загрузчика (FM27RTE.Plugin.dll); PluginVersion — версия логики.</summary>
        public string HostVersion { get; set; } = "";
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

    /// <summary>Строка таблицы «Скаут» (вся база игроков одним запросом).</summary>
    public class ScoutRowDto
    {
        public string Id { get; set; } = "";
        public uint Uid { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public string Born { get; set; } = "";
        public string Club { get; set; } = "";
        public bool Women { get; set; }
        public string Pos { get; set; } = "";       // «З(Ц), ОП» — позиции с уровнем ≥ 15
        public int PosMask { get; set; }            // бит i — позиция i (порядок Layout) освоена (≥ 15)
        public int Ca { get; set; }
        public int Pa { get; set; }
        public int Wage { get; set; }               // £ в неделю
        public string Until { get; set; } = "";     // контракт до
        public int Cond { get; set; }               // физформа 0–100
        public int Rep { get; set; }                // мировая репутация 0–10000
        public string Attrs { get; set; } = "";     // base64 54 байт атрибутов 1–100 (порядок AttributeMap)
    }

    public class ScoutResultDto
    {
        public string GameDate { get; set; } = "";
        public int ElapsedMs { get; set; }
        public List<ScoutRowDto> Players { get; set; } = new List<ScoutRowDto>();
        public List<string> AttributeKeys { get; set; } = new List<string>();
        public List<string> AttributeNames { get; set; } = new List<string>();
        public List<string> AttributeGroups { get; set; } = new List<string>();
        /// <summary>Списки игроков из игры (Селекция → Списки).</summary>
        public List<ShortlistDto> Lists { get; set; } = new List<ShortlistDto>();
    }

    public class ShortlistDto
    {
        public string Name { get; set; } = "";
        /// <summary>default — «(По умолчанию)», custom — свой список, not_interested — «Не интересующие».</summary>
        public string Kind { get; set; } = "";
        /// <summary>Id игроков (как в ScoutRowDto.Id).</summary>
        public List<string> Ids { get; set; } = new List<string>();
    }

    public class ShortlistsDto
    {
        public List<ShortlistDto> Lists { get; set; } = new List<ShortlistDto>();
    }

    public class PlayerBriefDto
    {
        /// <summary>Адрес объекта в памяти игры (hex) — идентификатор на время сессии.</summary>
        public string Id { get; set; } = "";
        public uint Uid { get; set; }
        public string Name { get; set; } = "";
        public string Club { get; set; } = "";
        public string BirthDate { get; set; } = "";
        public int Ca { get; set; }
        public int Pa { get; set; }
        /// <summary>true — персонал (тренер, скаут, врач…), false — игрок.</summary>
        public bool IsStaff { get; set; }
        public string Kind { get; set; } = "";
    }

    public class AttributeDto
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string Group { get; set; } = "";
        public int Internal { get; set; }
        public int Display { get; set; }
    }

    public class PlayerDto
    {
        public string Id { get; set; } = "";
        public uint Uid { get; set; }
        public string FirstName { get; set; } = "";
        public string LastName { get; set; } = "";
        public string CommonName { get; set; } = "";
        public string FullName { get; set; } = "";
        public string Club { get; set; } = "";
        public string BirthDate { get; set; } = "";
        public int Ca { get; set; }
        public int Pa { get; set; }
        /// <summary>Физическая форма 0–10000.</summary>
        public int Condition { get; set; }
        /// <summary>Игровая практика 0–10000.</summary>
        public int Sharpness { get; set; }
        public int WageWeekly { get; set; }
        public string ContractStart { get; set; } = "";
        public string ContractEnd { get; set; } = "";
        public List<AttributeDto> Attributes { get; set; } = new List<AttributeDto>();
        public List<int> PositionsRaw { get; set; } = new List<int>();
        public bool IsStaff { get; set; }
        /// <summary>Репутации 0–10000: текущая, домашняя, мировая.</summary>
        public int RepCurrent { get; set; }
        public int RepHome { get; set; }
        public int RepWorld { get; set; }
        /// <summary>Атрибуты персонала 1–20 (только для персонала).</summary>
        public List<AttributeDto> StaffAttributes { get; set; } = new List<AttributeDto>();
    }

    public class PlayerSearchResultDto
    {
        public int Total { get; set; }
        public int Indexed { get; set; }
        public double IndexSeconds { get; set; }
        public List<PlayerBriefDto> Players { get; set; } = new List<PlayerBriefDto>();
    }

    public class EditRequestDto
    {
        public string Id { get; set; } = "";
        /// <summary>attr:&lt;ключ&gt;, ca, pa, wage, contract_end</summary>
        public string Field { get; set; } = "";
        public string Value { get; set; } = "";
    }

    public class EditRecordDto
    {
        public int Seq { get; set; }
        public string Time { get; set; } = "";
        public string PlayerId { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public string Field { get; set; } = "";
        public string FieldName { get; set; } = "";
        public string OldValue { get; set; } = "";
        public string NewValue { get; set; } = "";
        public string Address { get; set; } = "";
        public string OldBytes { get; set; } = "";
        public string NewBytes { get; set; } = "";
        public bool Undone { get; set; }
    }

    public class TeamBriefDto
    {
        public string Id { get; set; } = "";      // адрес db::TEAM (hex)
        public string Club { get; set; } = "";
        public int Players { get; set; }
        public int Strength { get; set; }         // сумма CA 11 лучших
    }

    public class TransferRequestDto
    {
        public string PlayerId { get; set; } = "";
        public string TeamId { get; set; } = "";  // пусто — «мой клуб»
    }

    public class EditResultDto
    {
        public EditRecordDto Record { get; set; }
        public PlayerDto Player { get; set; }
    }

    public class UndoRequestDto
    {
        public int Seq { get; set; }
    }

    public class ErrorDto
    {
        public string Error { get; set; } = "";
    }
}
