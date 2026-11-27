using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Logging;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Этап 1. Читает только метаданные interop-сборок (имена классов, полей, методов).
    /// Данные игры не трогает и в память ничего не пишет, поэтому безопасен в фоновом потоке.
    /// </summary>
    internal class TypeScanner
    {
        private static readonly string[] SystemPrefixes =
        {
            "UnityEngine", "Unity.", "Il2Cppmscorlib", "Il2CppSystem", "Il2CppMono", "Il2CppInterop",
            "System", "Mono.", "mscorlib", "netstandard", "__Generated", "Microsoft.", "Newtonsoft",
            "Il2CppNewtonsoft", "Il2CppTMPro", "Il2CppDOTween", "BepInEx", "0Harmony", "MonoMod"
        };

        private static readonly string[] EntryHints =
        {
            "Instance", "Current", "Main", "Singleton", "Game", "Database", "Db", "World", "Manager", "Get"
        };

        private readonly ManualLogSource _log;
        private readonly string _outFolder;
        private readonly string[] _keywords;
        private readonly bool _scanAll;
        private readonly Dictionary<string, TypeDetailDto> _details = new Dictionary<string, TypeDetailDto>();
        private int _running;

        public ResearchSummaryDto Summary { get; private set; }
        public bool IsRunning => Volatile.Read(ref _running) == 1;

        public TypeScanner(ManualLogSource log, string outFolder, string keywords, bool scanAll)
        {
            _log = log;
            _outFolder = outFolder;
            _scanAll = scanAll;
            _keywords = (keywords ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();
        }

        public List<Assembly> Assemblies { get; private set; } = new List<Assembly>();

        /// <param name="withSchema">Этап 1б: дополнительно вызвать статические методы классов *Reference и выгрузить схему данных.</param>
        public bool RunInBackground(bool withSchema = false)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
            Task.Run(() =>
            {
                try
                {
                    Run();
                    if (withSchema)
                        new SchemaDumper(_log, _outFolder).Run(Assemblies, Summary);
                }
                catch (Exception ex) { _log.LogError("[FM27 RTE] Исследование упало: " + ex); }
                finally { Volatile.Write(ref _running, 0); }
            });
            return true;
        }

        public TypeDetailDto GetDetail(string fullName)
        {
            lock (_details)
                return _details.TryGetValue(fullName ?? "", out var d) ? d : null;
        }

        private void Run()
        {
            var sw = Stopwatch.StartNew();
            var summary = new ResearchSummaryDto
            {
                StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ReportFolder = _outFolder
            };
            Directory.CreateDirectory(_outFolder);

            var assemblies = LoadGameAssemblies(summary);
            Assemblies = assemblies;
            var allNames = new List<string>();
            var matched = new List<(TypeDetailDto detail, TypeBriefDto brief)>();
            int shortNames = 0;

            foreach (var asm in assemblies)
            {
                var asmName = asm.GetName().Name ?? "?";
                summary.Assemblies.Add(asmName);
                foreach (var t in SafeGetTypes(asm, summary))
                {
                    if (t == null || t.IsNested && t.Name.Contains("<")) continue;
                    summary.TotalTypes++;
                    allNames.Add($"{asmName}\t{t.FullName}");
                    if (t.Name.Length <= 3) shortNames++;

                    int score = Score(t.Name);
                    if (score == 0) continue;

                    var detail = Describe(t, asmName);
                    var brief = new TypeBriefDto
                    {
                        FullName = t.FullName ?? t.Name,
                        Assembly = asmName,
                        Kind = detail.Kind,
                        InstanceMembers = detail.Members.Count(m => !m.IsStatic),
                        StaticMembers = detail.Members.Count(m => m.IsStatic),
                        HasEntryPointCandidate = detail.Members.Any(m => m.EntryPointCandidate)
                    };
                    // Чем больше полей и есть статическая «точка входа», тем интереснее класс.
                    brief.Score = score * 10 + Math.Min(brief.InstanceMembers, 50) + (brief.HasEntryPointCandidate ? 25 : 0);
                    matched.Add((detail, brief));
                }
            }

            summary.MatchedTypes = matched.Count;
            summary.LooksObfuscated = summary.TotalTypes > 500 && shortNames > summary.TotalTypes * 0.3;
            matched.Sort((a, b) => b.brief.Score.CompareTo(a.brief.Score));
            summary.TopTypes = matched.Take(300).Select(m => m.brief).ToList();

            lock (_details)
            {
                _details.Clear();
                foreach (var m in matched) _details[m.detail.FullName] = m.detail;
            }

            summary.Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            WriteFiles(summary, matched.Select(m => m.detail).ToList(), allNames);
            Summary = summary;
            _log.LogInfo($"[FM27 RTE] Исследование готово за {summary.Seconds} с: типов {summary.TotalTypes}, " +
                         $"подходящих {summary.MatchedTypes}. Отчёт: {_outFolder}");
        }

        private List<Assembly> LoadGameAssemblies(ResearchSummaryDto summary)
        {
            var result = new List<Assembly>();
            var interop = Path.Combine(Paths.BepInExRootPath, "interop");
            if (!Directory.Exists(interop))
            {
                summary.Errors.Add("Нет папки BepInEx/interop — BepInEx ещё не сгенерировал interop-сборки. " +
                                   "Запустите игру один раз и дождитесь главного меню.");
                return result;
            }

            foreach (var path in Directory.GetFiles(interop, "*.dll"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!_scanAll && SystemPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    continue;
                try
                {
                    // Загрузка по имени: резолвер BepInEx отдаёт ту же сборку, что использует игра, без дублей.
                    result.Add(Assembly.Load(AssemblyName.GetAssemblyName(path)));
                }
                catch (Exception ex)
                {
                    summary.Errors.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            summary.AssembliesScanned = result.Count;
            return result;
        }

        internal static IEnumerable<Type> SafeGetTypes(Assembly asm, ResearchSummaryDto summary)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                summary.Errors.Add($"{asm.GetName().Name}: часть типов не загрузилась ({ex.LoaderExceptions?.Length ?? 0})");
                return ex.Types.Where(t => t != null);
            }
            catch (Exception ex)
            {
                summary.Errors.Add($"{asm.GetName().Name}: {ex.Message}");
                return Array.Empty<Type>();
            }
        }

        private int Score(string typeName)
        {
            int s = 0;
            foreach (var k in _keywords)
                if (typeName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) s++;
            return s;
        }

        internal static TypeDetailDto Describe(Type t, string asmName)
        {
            var d = new TypeDetailDto
            {
                FullName = t.FullName ?? t.Name,
                Assembly = asmName,
                Kind = t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : "class"
            };

            for (var b = t.BaseType; b != null && d.BaseTypes.Count < 4; b = b.BaseType)
                d.BaseTypes.Add(b.FullName ?? b.Name);

            if (t.IsEnum)
            {
                try
                {
                    foreach (var n in Enum.GetNames(t))
                        d.EnumValues.Add($"{n} = {Convert.ToInt64(Enum.Parse(t, n))}");
                }
                catch { }
                return d;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            try
            {
                // В interop-сборках поля IL2CPP-объектов видны как свойства.
                foreach (var p in t.GetProperties(flags))
                {
                    var getter = p.GetGetMethod();
                    bool isStatic = getter != null && getter.IsStatic;
                    d.Members.Add(new MemberDto
                    {
                        Name = p.Name,
                        Type = TypeName(p.PropertyType),
                        IsStatic = isStatic,
                        CanWrite = p.CanWrite,
                        EntryPointCandidate = isStatic && IsEntryHint(p.Name, p.PropertyType, t)
                    });
                }
                foreach (var f in t.GetFields(flags))
                {
                    if (f.Name.StartsWith("NativeFieldInfoPtr_") || f.Name.StartsWith("NativeMethodInfoPtr_")) continue;
                    d.Members.Add(new MemberDto
                    {
                        Name = f.Name,
                        Type = TypeName(f.FieldType),
                        IsStatic = f.IsStatic,
                        CanWrite = !f.IsInitOnly && !f.IsLiteral,
                        EntryPointCandidate = f.IsStatic && IsEntryHint(f.Name, f.FieldType, t)
                    });
                }
                foreach (var m in t.GetMethods(flags))
                {
                    if (m.IsSpecialName) continue; // get_/set_ уже видны как свойства
                    var pars = string.Join(", ", m.GetParameters().Select(x => TypeName(x.ParameterType)));
                    d.Methods.Add($"{(m.IsStatic ? "static " : "")}{TypeName(m.ReturnType)} {m.Name}({pars})");
                    if (d.Methods.Count >= 120) break;
                }
            }
            catch (Exception ex)
            {
                d.Methods.Add("!! ошибка чтения членов: " + ex.Message);
            }
            return d;
        }

        private static bool IsEntryHint(string name, Type memberType, Type owner)
        {
            if (memberType == owner) return true;
            return EntryHints.Any(h => name.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string TypeName(Type t)
        {
            if (t == null) return "?";
            if (!t.IsGenericType) return t.Name;
            var baseName = t.Name.Split('`')[0];
            return $"{baseName}<{string.Join(", ", t.GetGenericArguments().Select(TypeName))}>";
        }

        private void WriteFiles(ResearchSummaryDto summary, List<TypeDetailDto> details, List<string> allNames)
        {
            File.WriteAllText(Path.Combine(_outFolder, "summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions(RteProtocol.Json) { WriteIndented = true }));
            File.WriteAllLines(Path.Combine(_outFolder, "types_all.txt"), allNames.OrderBy(x => x));
            File.WriteAllText(Path.Combine(_outFolder, "types_matched.json"),
                JsonSerializer.Serialize(details, new JsonSerializerOptions(RteProtocol.Json) { WriteIndented = true }));

            var sb = new StringBuilder();
            sb.AppendLine("# FM27 RTE — отчёт исследования");
            sb.AppendLine();
            sb.AppendLine($"- Время: {summary.StartedAt} ({summary.Seconds} с)");
            sb.AppendLine($"- Сборок: {summary.AssembliesScanned}: {string.Join(", ", summary.Assemblies)}");
            sb.AppendLine($"- Всего типов: {summary.TotalTypes}, подходящих: {summary.MatchedTypes}");
            sb.AppendLine($"- Похоже на обфускацию: {(summary.LooksObfuscated ? "ДА" : "нет")}");
            if (summary.Errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Ошибки");
                foreach (var e in summary.Errors) sb.AppendLine("- " + e);
            }
            sb.AppendLine();
            sb.AppendLine("## Самые интересные классы (по убыванию)");
            sb.AppendLine();
            var byName = details.GroupBy(x => x.FullName).ToDictionary(g => g.Key, g => g.First());
            foreach (var b in summary.TopTypes.Take(150))
            {
                if (!byName.TryGetValue(b.FullName, out var d)) continue;
                sb.AppendLine($"### {d.FullName}  ({d.Kind}, {d.Assembly}, очки {b.Score})");
                if (d.BaseTypes.Count > 0) sb.AppendLine("Базовые: " + string.Join(" → ", d.BaseTypes));
                foreach (var m in d.Members.Where(m => m.IsStatic))
                    sb.AppendLine($"- static {m.Type} {m.Name}{(m.EntryPointCandidate ? "   ⚑ возможная точка входа" : "")}");
                foreach (var m in d.Members.Where(m => !m.IsStatic).Take(80))
                    sb.AppendLine($"- {m.Type} {m.Name}{(m.CanWrite ? "" : "  (только чтение)")}");
                foreach (var v in d.EnumValues.Take(120)) sb.AppendLine($"- {v}");
                if (d.Methods.Count > 0)
                    sb.AppendLine("Методы: " + string.Join("; ", d.Methods.Take(40)));
                sb.AppendLine();
            }
            File.WriteAllText(Path.Combine(_outFolder, "report.md"), sb.ToString());
        }
    }
}
