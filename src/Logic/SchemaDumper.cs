using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BepInEx.Logging;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Этап 1б. Данные FM27 живут в нативном движке, а интерфейс Unity получает их через
    /// систему привязок: классы *Reference (PersonReference, ClubReference…) описывают,
    /// какие свойства есть у записи. Здесь мы вызываем их статические методы
    /// GetPropertiesInternal / GetPropertyDescriptionInternal / GetPropertyTypeInternal
    /// и выгружаем полную схему. Ничего не меняем — только читаем описания.
    /// </summary>
    internal class SchemaDumper
    {
        private static readonly HashSet<string> FullDetailAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FM.GamePlugin", "SI.Bindable.Reference.Core", "SI.Marshalling", "SI.Interop", "FMGame"
        };

        private static readonly Regex DetailName = new Regex(
            @"(^IGE|IGE[A-Z]|DataHandler$|^Binder$|^BindingPath$|PropertyRegistration|ReferenceRegistration|^GameInterop|" +
            @"^GamePlugin$|^GameReceiver$|^UiRecordID$|^UIRecordUtils$|^PropertyID$|^ReferenceID$|^ContextID$|" +
            @"^IDataReference$|^BindingKind$|^InGameEditorRequirement$|^EditorMode$|^PersonReference$|^NonPlayerReference$|" +
            @"^PlayerReference$|^ClubReference$|^ContractReference$|^DataReference|^ReferenceManager|^BindingManager|^DataProvider)",
            RegexOptions.Compiled);

        private static readonly string[] KeyReferences =
        {
            "Person", "NonPlayer", "Player", "Staff", "Human", "Club", "Contract", "Injury", "IGE", "Finance", "Team"
        };

        private const int MaxPropsPerReference = 3000;

        private readonly ManualLogSource _log;
        private readonly string _out;

        public SchemaDumper(ManualLogSource log, string outFolder)
        {
            _log = log;
            _out = outFolder;
        }

        public void Run(List<Assembly> assemblies, ResearchSummaryDto summary)
        {
            var sw = Stopwatch.StartNew();
            if (summary == null) return;
            var errors = new List<string>();

            try { AttachIl2CppThread(); }
            catch (Exception ex) { errors.Add("Не удалось подключить поток к IL2CPP: " + ex.Message); }

            try { summary.EngineModule = DumpModules(); }
            catch (Exception ex) { errors.Add("Список модулей: " + ex.Message); }

            try { DumpDetails(assemblies, summary); }
            catch (Exception ex) { errors.Add("Детали классов: " + ex.Message); }

            var schema = new List<ReferenceSchema>();
            foreach (var asm in assemblies)
            {
                var asmName = asm.GetName().Name ?? "?";
                foreach (var t in TypeScanner.SafeGetTypes(asm, summary))
                {
                    if (t == null || !t.Name.EndsWith("Reference", StringComparison.Ordinal)) continue;
                    var getProps = t.GetMethod("GetPropertiesInternal", BindingFlags.Public | BindingFlags.Static);
                    if (getProps == null || getProps.GetParameters().Length != 1) continue;
                    try
                    {
                        schema.Add(DumpReference(t, asmName, getProps));
                    }
                    catch (Exception ex)
                    {
                        var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                        errors.Add($"{t.FullName}: {inner.GetType().Name}: {inner.Message}");
                    }
                }
            }

            summary.SchemaDone = true;
            summary.SchemaReferences = schema.Count;
            summary.SchemaProperties = schema.Sum(s => s.Properties.Count);
            summary.SchemaErrors = errors.Count;
            summary.Errors.AddRange(errors.Take(100).Select(e => "схема: " + e));

            var opts = new JsonSerializerOptions(RteProtocol.Json) { WriteIndented = true };
            File.WriteAllText(Path.Combine(_out, "schema.json"), JsonSerializer.Serialize(schema, opts));
            File.WriteAllText(Path.Combine(_out, "schema.md"), BuildMarkdown(schema, errors));
            File.WriteAllText(Path.Combine(_out, "summary.json"), JsonSerializer.Serialize(summary, opts));

            _log.LogInfo($"[FM27 RTE] Схема данных готова за {sw.Elapsed.TotalSeconds:0.0} с: классов {schema.Count}, " +
                         $"свойств {summary.SchemaProperties}, ошибок {errors.Count}");
        }

        // ---------- IL2CPP ----------

        private static void AttachIl2CppThread()
        {
            // Через рефлексию, чтобы не зависеть от версии Il2CppInterop при сборке.
            var il2cpp = Type.GetType("Il2CppInterop.Runtime.IL2CPP, Il2CppInterop.Runtime", throwOnError: true);
            var domain = (IntPtr)il2cpp.GetMethod("il2cpp_domain_get", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
            il2cpp.GetMethod("il2cpp_thread_attach", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { domain });
        }

        // ---------- схема одного *Reference ----------

        private static ReferenceSchema DumpReference(Type t, string asmName, MethodInfo getProps)
        {
            const BindingFlags st = BindingFlags.Public | BindingFlags.Static;
            var getDesc = t.GetMethod("GetPropertyDescriptionInternal", st, null, new[] { typeof(uint) }, null);
            var getKind = t.GetMethod("GetPropertyTypeInternal", st, null, new[] { typeof(uint) }, null);

            var r = new ReferenceSchema { Reference = t.FullName ?? t.Name, Assembly = asmName };
            try
            {
                var idProp = t.GetProperty("Identifier", st);
                if (idProp != null) r.ReferenceId = ExtractUInt(idProp.GetValue(null))?.ToString() ?? "";
            }
            catch { }

            var listType = getProps.GetParameters()[0].ParameterType;
            var list = Activator.CreateInstance(listType);
            getProps.Invoke(null, new[] { list });

            int count = Convert.ToInt32(listType.GetProperty("Count").GetValue(list));
            var item = listType.GetProperty("Item");
            for (int i = 0; i < count && i < MaxPropsPerReference; i++)
            {
                var pid = item.GetValue(list, new object[] { i });
                var id = ExtractUInt(pid);
                var p = new PropertySchema { Id = id?.ToString() ?? pid?.ToString() ?? "?" };
                if (id.HasValue)
                {
                    try { p.Name = getDesc?.Invoke(null, new object[] { id.Value })?.ToString() ?? ""; } catch { p.Name = "!"; }
                    try { p.Kind = getKind?.Invoke(null, new object[] { id.Value })?.ToString() ?? ""; } catch { p.Kind = "!"; }
                }
                r.Properties.Add(p);
            }
            r.Truncated = count > MaxPropsPerReference;
            return r;
        }

        /// <summary>Достаёт числовой идентификатор из PropertyID / ReferenceID (обёртки над uint).</summary>
        private static uint? ExtractUInt(object o)
        {
            if (o == null) return null;
            switch (o)
            {
                case uint u: return u;
                case int i: return unchecked((uint)i);
                case ushort us: return us;
                case ulong ul: return unchecked((uint)ul);
            }
            var t = o.GetType();
            const BindingFlags inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (var f in t.GetFields(inst))
                if (f.FieldType == typeof(uint) || f.FieldType == typeof(int))
                    return Convert.ToUInt32(unchecked((long)Convert.ToInt64(f.GetValue(o)) & 0xFFFFFFFF));
            foreach (var p in t.GetProperties(inst))
                if ((p.PropertyType == typeof(uint) || p.PropertyType == typeof(int)) && p.GetIndexParameters().Length == 0)
                    return Convert.ToUInt32(unchecked((long)Convert.ToInt64(p.GetValue(o)) & 0xFFFFFFFF));
            return uint.TryParse(o.ToString(), out var parsed) ? parsed : (uint?)null;
        }

        // ---------- модули процесса ----------

        private string DumpModules()
        {
            var rows = new List<(string name, long baseAddr, int size, string path)>();
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
            {
                try { rows.Add((m.ModuleName, m.BaseAddress.ToInt64(), m.ModuleMemorySize, m.FileName)); }
                catch { }
            }
            rows.Sort((a, b) => b.size.CompareTo(a.size));
            var sb = new StringBuilder();
            sb.AppendLine("Загруженные модули процесса (по размеру):");
            foreach (var r in rows)
                sb.AppendLine($"{r.size,12:N0}  0x{r.size:X8}  base 0x{r.baseAddr:X}  {r.name}  {r.path}");
            File.WriteAllText(Path.Combine(_out, "modules.txt"), sb.ToString());

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var engine = rows.FirstOrDefault(r =>
                !string.IsNullOrEmpty(r.path) && !r.path.StartsWith(windows, StringComparison.OrdinalIgnoreCase));
            return engine.name == null ? "" : $"{engine.name} (0x{engine.size:X})";
        }

        // ---------- полные описания классов связки ----------

        private void DumpDetails(List<Assembly> assemblies, ResearchSummaryDto summary)
        {
            var list = new List<TypeDetailDto>();
            foreach (var asm in assemblies)
            {
                var asmName = asm.GetName().Name ?? "?";
                bool all = FullDetailAssemblies.Contains(asmName);
                foreach (var t in TypeScanner.SafeGetTypes(asm, summary))
                {
                    if (t == null || t.Name.Contains("<") || t.Name.Contains("__c") || t.Name.Contains("DisplayClass")) continue;
                    if (!all && !DetailName.IsMatch(t.Name)) continue;
                    list.Add(TypeScanner.Describe(t, asmName));
                    if (list.Count >= 4000) break;
                }
            }
            File.WriteAllText(Path.Combine(_out, "details_extra.json"),
                JsonSerializer.Serialize(list, new JsonSerializerOptions(RteProtocol.Json) { WriteIndented = true }));

            var sb = new StringBuilder();
            sb.AppendLine("# Классы связки интерфейса с движком (полностью)");
            foreach (var d in list.OrderBy(x => x.Assembly).ThenBy(x => x.FullName))
            {
                sb.AppendLine();
                sb.AppendLine($"## {d.FullName}  ({d.Kind}, {d.Assembly})");
                if (d.BaseTypes.Count > 0) sb.AppendLine("Базовые: " + string.Join(" → ", d.BaseTypes));
                foreach (var m in d.Members) sb.AppendLine($"- {(m.IsStatic ? "static " : "")}{m.Type} {m.Name}");
                foreach (var v in d.EnumValues) sb.AppendLine($"- {v}");
                foreach (var m in d.Methods) sb.AppendLine($"  M {m}");
            }
            File.WriteAllText(Path.Combine(_out, "details_extra.md"), sb.ToString());
        }

        // ---------- отчёт ----------

        private static string BuildMarkdown(List<ReferenceSchema> schema, List<string> errors)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# FM27 RTE — схема данных (классы *Reference)");
            sb.AppendLine();
            sb.AppendLine($"Классов: {schema.Count}, свойств: {schema.Sum(s => s.Properties.Count)}, ошибок: {errors.Count}");

            bool IsKey(ReferenceSchema s)
            {
                var n = s.Reference.Substring(s.Reference.LastIndexOf('.') + 1);
                return KeyReferences.Any(k => n.StartsWith(k, StringComparison.Ordinal));
            }

            sb.AppendLine();
            sb.AppendLine("## Главные классы (люди, клубы, контракты, редактор) — все свойства");
            foreach (var s in schema.Where(IsKey).OrderBy(x => x.Reference))
            {
                sb.AppendLine();
                sb.AppendLine($"### {s.Reference}  (id {s.ReferenceId}, {s.Assembly}, свойств {s.Properties.Count}{(s.Truncated ? ", обрезано" : "")})");
                foreach (var p in s.Properties) sb.AppendLine($"- {p.Id}  [{p.Kind}]  {p.Name}");
            }

            sb.AppendLine();
            sb.AppendLine("## Остальные классы");
            foreach (var s in schema.Where(x => !IsKey(x)).OrderBy(x => x.Reference))
                sb.AppendLine($"- {s.Reference} — {s.Properties.Count}: " +
                              string.Join(", ", s.Properties.Take(12).Select(p => p.Name)) +
                              (s.Properties.Count > 12 ? ", …" : ""));

            if (errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Ошибки");
                foreach (var e in errors.Take(200)) sb.AppendLine("- " + e);
            }
            return sb.ToString();
        }

        private class ReferenceSchema
        {
            public string Reference { get; set; } = "";
            public string Assembly { get; set; } = "";
            public string ReferenceId { get; set; } = "";
            public bool Truncated { get; set; }
            public List<PropertySchema> Properties { get; set; } = new List<PropertySchema>();
        }

        private class PropertySchema
        {
            public string Id { get; set; } = "";
            public string Kind { get; set; } = "";
            public string Name { get; set; } = "";
        }
    }
}
