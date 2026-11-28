using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Раскладка данных движка FM27 (game_plugin.dll), найденная исследованием (docs/RESEARCH.md).
    /// Все смещения подтверждены на Андрее Лунине; где не подтверждено — помечено.
    /// </summary>
    internal static class Layout
    {
        public const string PlayerClass = "db::ACTUAL_PLAYER";
        public const string PlayingDataClass = "db::PLAYING_DATA";

        // db::ACTUAL_PLAYER
        public const int CommonNamePtr = 0xF0;     // → [u32 len][utf8], часто пусто
        public const int TeamPtr = 0x130;          // → db::TEAM (текущая команда)
        public const int PlayingData = 0x148;      // встроенный db::PLAYING_DATA
        public const int Sharpness = 0x258;        // u16 0–10000, игровая практика (сверено с экраном «Состав»)
        public const int Condition = 0x25C;        // u16 0–10000, физическая форма (сердце «Сост»)
        public const int CurrentAbility = 0x264;   // u16
        public const int PotentialAbility = 0x266; // u16 (может быть «отрицательным» диапазоном)
        public const int Uid = 0x294;              // u32
        public const int FullNamePtr = 0x2C8;      // → [u32 len][utf8], часто пусто
        public const int FirstNameEntry = 0x2D8;   // → запись имени → [u32 len][utf8]
        public const int LastNameEntry = 0x2E0;    // → запись фамилии → [u32 len][utf8]
        public const int BirthDate = 0x310;        // date (u16 день года с 1, u16 год)
        public const int ContractPtr = 0x330;      // → db::FULL_CONTRACT

        // db::PLAYING_DATA (от его начала)
        public const int Positions = 0x08;         // 15 байт 1–20, порядок — AttributeMap.PositionNames
        public const int AttributesStart = 0x17;   // 54 байта 1–100

        // db::TEAM
        public const int TeamClubPtr = 0x30;       // → db::CLUB

        // db::CLUB
        public const int ClubNamePtr = 0xC0;       // → [u32 len][utf8]
        public const int ClubShortNamePtr = 0xC8;

        // db::FULL_CONTRACT
        public const int ContractWage = 0x20;      // u32, фунты в неделю
        public const int ContractEnd = 0x48;       // date
        public const int ContractStart = 0x4C;     // date (переход в клуб)
    }

    internal static class AttributeMap
    {
        public static readonly (int off, string key, string name, string group)[] All =
        {
            // Техника
            (0x32, "corners", "Угловые", "Техника"),
            (0x17, "crossing", "Навесы", "Техника"),
            (0x18, "dribbling", "Дриблинг", "Техника"),
            (0x19, "finishing", "Завершение", "Техника"),
            (0x2D, "first_touch", "Первое касание", "Техника"),
            (0x3A, "free_kicks", "Исполнение штрафных", "Техника"),
            (0x1A, "heading", "Игра головой", "Техника"),
            (0x1B, "long_shots", "Дальние удары", "Техника"),
            (0x35, "long_throws", "Вбрасывание аутов", "Техника"),
            (0x1C, "marking", "Опека", "Техника"),
            (0x1E, "passing", "Пас", "Техника"),
            (0x1F, "penalty", "Пенальти", "Техника"),
            (0x20, "tackling", "Отбор", "Техника"),
            (0x2E, "technique", "Техника", "Техника"),
            // Психология
            (0x44, "aggression", "Агрессивность", "Психология"),
            (0x28, "anticipation", "Интуиция", "Психология"),
            (0x42, "bravery", "Храбрость", "Психология"),
            (0x4B, "composure", "Самообладание", "Психология"),
            (0x4C, "concentration", "Концентрация", "Психология"),
            (0x29, "decisions", "Принятие решений", "Психология"),
            (0x4A, "determination", "Решительность", "Психология"),
            (0x31, "flair", "Импровизация", "Психология"),
            (0x3F, "leadership", "Лидерство", "Психология"),
            (0x1D, "off_the_ball", "Игра без мяча", "Психология"),
            (0x2B, "positioning", "Выбор позиции", "Психология"),
            (0x33, "teamwork", "Командная игра", "Психология"),
            (0x21, "vision", "Видение поля", "Психология"),
            (0x34, "work_rate", "Работоспособность", "Психология"),
            // Физика
            (0x39, "acceleration", "Ускорение", "Физика"),
            (0x45, "agility", "Ловкость", "Физика"),
            (0x41, "balance", "Координация", "Физика"),
            (0x3E, "jumping", "Высота прыжка", "Физика"),
            (0x49, "natural_fitness", "Природные данные", "Физика"),
            (0x3D, "pace", "Скорость", "Физика"),
            (0x3C, "stamina", "Выносливость", "Физика"),
            (0x3B, "strength", "Сила", "Физика"),
            // Вратарские
            (0x23, "aerial_reach", "Уровень игры в воздухе", "Вратарские"),
            (0x24, "command_of_area", "Игра в штрафной", "Вратарские"),
            (0x25, "communication", "Взаимодействие", "Вратарские"),
            (0x36, "eccentricity", "Эксцентричность", "Вратарские"),
            (0x22, "handling", "Игра руками", "Вратарские"),
            (0x26, "kicking", "Выбивание", "Вратарские"),
            (0x2A, "one_on_ones", "Один на один", "Вратарские"),
            (0x2C, "reflexes", "Реакция", "Вратарские"),
            (0x37, "rushing_out", "Игра на выходах", "Вратарские"),
            (0x38, "punching", "Отбивание кулаками", "Вратарские"),
            (0x27, "throwing", "Ввод мяча", "Вратарские"),
            // Скрытые
            (0x43, "consistency", "Стабильность", "Скрытые"),
            (0x40, "dirtiness", "Грязная игра", "Скрытые"),
            (0x46, "important_matches", "Важные матчи", "Скрытые"),
            (0x47, "injury_proneness", "Предрасположенность к травмам", "Скрытые"),
            (0x48, "versatility", "Универсальность", "Скрытые"),
            // Ноги
            (0x2F, "left_foot", "Левая нога", "Ноги"),
            (0x30, "right_foot", "Правая нога", "Ноги"),
        };

        public static int Display(int v) => Math.Max(1, Math.Min(20, (v + 2) / 5));

        /// <summary>
        /// Порядок байтов знания позиций. Определён по игрокам с известными позициями
        /// (Лунин GK, Модрич DM/MC/AMC, Мбаппе AML/ST, крайние защитники с WBL/WBR).
        /// </summary>
        public static readonly string[] PositionNames =
        {
            "Вратарь", "Либеро", "Защитник слева", "Защитник в центре", "Защитник справа",
            "Опорный полузащитник", "Полузащитник слева", "Полузащитник в центре", "Полузащитник справа",
            "Атакующий слева", "Атакующий в центре", "Атакующий справа", "Нападающий",
            "Латераль слева", "Латераль справа"
        };

        public static readonly string[] PositionShort =
        {
            "GK", "SW", "DL", "DC", "DR", "DM", "ML", "MC", "MR", "AML", "AMC", "AMR", "ST", "WBL", "WBR"
        };
    }

    /// <summary>Этап 2: чтение игроков из памяти движка (только чтение).</summary>
    internal class PlayerReader
    {
        private readonly MemoryScanner _mem;
        private readonly object _lock = new object();
        private List<(ulong addr, string name, string norm)> _index;
        private DateTime _indexedAt;
        private double _indexSeconds;

        public PlayerReader(MemoryScanner mem) { _mem = mem; }

        // ---------- низкоуровневое чтение ----------

        internal static ulong Ptr(ulong addr) => MemoryScanner.ReadQword(addr, out var v) ? v : 0;

        private static int U16(ulong addr)
        {
            var b = MemoryScanner.ReadBytes(addr, 2);
            return b == null ? 0 : BitConverter.ToUInt16(b, 0);
        }

        private static uint U32(ulong addr)
        {
            var b = MemoryScanner.ReadBytes(addr, 4);
            return b == null ? 0 : BitConverter.ToUInt32(b, 0);
        }

        /// <summary>Строка движка: указатель на [u32 длина][utf8].</summary>
        private static string Str(ulong lenPtr)
        {
            if (lenPtr < 0x10000) return "";
            var lenBytes = MemoryScanner.ReadBytes(lenPtr, 4);
            if (lenBytes == null) return "";
            int len = BitConverter.ToInt32(lenBytes, 0);
            if (len <= 0 || len > 256) return "";
            var data = MemoryScanner.ReadBytes(lenPtr + 4, len);
            return data == null ? "" : Encoding.UTF8.GetString(data);
        }

        internal static string Date(ulong addr)
        {
            var b = MemoryScanner.ReadBytes(addr, 4);
            if (b == null) return "";
            int day = BitConverter.ToUInt16(b, 0), year = BitConverter.ToUInt16(b, 2);
            if (year < 1900 || year > 2200 || day < 1 || day > 366) return "";
            return new DateTime(year, 1, 1).AddDays(day - 1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        }

        internal bool IsPlayer(ulong addr)
        {
            int idx = _mem.ClassIndexOf(Layout.PlayerClass);
            return idx >= 0 && MemoryScanner.ReadQword(addr, out var vt) && _mem.FindVtable(vt) == idx;
        }

        private static string FirstName(ulong p) => Str(Ptr(Ptr(p + Layout.FirstNameEntry)));
        private static string LastName(ulong p) => Str(Ptr(Ptr(p + Layout.LastNameEntry)));

        internal static string DisplayName(ulong p)
        {
            var common = Str(Ptr(p + Layout.CommonNamePtr));
            var first = FirstName(p);
            var last = LastName(p);
            var full = (first + " " + last).Trim();
            return full.Length > 0 ? full : common;
        }

        private static string ClubName(ulong p)
        {
            ulong team = Ptr(p + Layout.TeamPtr);
            if (team == 0) return "";
            ulong club = Ptr(team + Layout.TeamClubPtr);
            return club == 0 ? "" : Str(Ptr(club + Layout.ClubNamePtr));
        }

        internal static string Normalize(string s)
        {
            var d = (s ?? "").Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(d.Length);
            foreach (var c in d)
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        // ---------- индекс ----------

        private void EnsureIndex(bool rebuild)
        {
            lock (_lock)
            {
                if (_index != null && !rebuild && DateTime.Now - _indexedAt < TimeSpan.FromMinutes(30)) return;
                _mem.EnsureRtti();
                int idx = _mem.ClassIndexOf(Layout.PlayerClass);
                if (idx < 0) throw new InvalidOperationException("Класс " + Layout.PlayerClass + " не найден в движке.");
                var sw = Stopwatch.StartNew();
                var addrs = new List<ulong>();
                var seen = new HashSet<ulong>();
                _mem.ForEachHeapChunk((baseAddr, buf, len) =>
                {
                    unsafe
                    {
                        ulong* q = (ulong*)buf;
                        int n = len / 8;
                        for (int i = 0; i < n; i++)
                            if (_mem.FindVtable(q[i]) == idx)
                            {
                                ulong a = baseAddr + (ulong)(i * 8);
                                if (seen.Add(a)) addrs.Add(a);
                            }
                    }
                    return true;
                }, overlap: 8);

                var list = new List<(ulong, string, string)>(addrs.Count);
                foreach (var a in addrs)
                {
                    var name = DisplayName(a);
                    if (name.Length == 0) continue;
                    list.Add((a, name, Normalize(name)));
                }
                _index = list;
                _indexedAt = DateTime.Now;
                _indexSeconds = sw.Elapsed.TotalSeconds;
            }
        }

        private static readonly Dictionary<char, string> Translit = new Dictionary<char, string>
        {
            ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['ґ'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e",
            ['є'] = "ye", ['ж'] = "zh", ['з'] = "z", ['и'] = "i", ['і'] = "i", ['ї'] = "yi", ['й'] = "y", ['к'] = "k",
            ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t",
            ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch",
            ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya"
        };

        /// <summary>Имена в базе латиницей — кириллический запрос («Лунин») переводим в латиницу.</summary>
        internal static string ToLatin(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s.ToLowerInvariant())
                sb.Append(Translit.TryGetValue(c, out var t) ? t : c.ToString());
            return sb.ToString();
        }

        public PlayerSearchResultDto Search(string query, int max, bool rebuild)
        {
            EnsureIndex(rebuild);
            var q = Normalize(ToLatin(query?.Trim() ?? ""));
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var res = new PlayerSearchResultDto { Indexed = _index.Count, IndexSeconds = Math.Round(_indexSeconds, 1) };
            if (words.Length == 0) return res;

            var hits = _index.Where(x => words.All(w => x.norm.Contains(w))).ToList();
            res.Total = hits.Count;
            foreach (var h in hits
                         .OrderByDescending(x => x.norm.StartsWith(words[0]) || x.norm.Contains(" " + words[0]))
                         .ThenBy(x => x.name.Length)
                         .Take(max))
            {
                if (!IsPlayer(h.addr)) continue; // объект мог исчезнуть (игрок завершил карьеру и т. п.)
                res.Players.Add(new PlayerBriefDto
                {
                    Id = $"{h.addr:X}",
                    Uid = U32(h.addr + Layout.Uid),
                    Name = h.name,
                    Club = ClubName(h.addr),
                    BirthDate = Date(h.addr + Layout.BirthDate),
                    Ca = U16(h.addr + Layout.CurrentAbility),
                    Pa = (short)U16(h.addr + Layout.PotentialAbility)
                });
            }
            return res;
        }

        public PlayerDto Get(string id)
        {
            _mem.EnsureRtti();
            if (!ulong.TryParse(id, NumberStyles.HexNumber, null, out var p) || !IsPlayer(p))
                return null;

            var dto = new PlayerDto
            {
                Id = $"{p:X}",
                Uid = U32(p + Layout.Uid),
                FirstName = FirstName(p),
                LastName = LastName(p),
                CommonName = Str(Ptr(p + Layout.CommonNamePtr)),
                FullName = Str(Ptr(p + Layout.FullNamePtr)),
                Club = ClubName(p),
                BirthDate = Date(p + Layout.BirthDate),
                Ca = U16(p + Layout.CurrentAbility),
                Pa = (short)U16(p + Layout.PotentialAbility),
                Condition = U16(p + Layout.Condition),
                Sharpness = U16(p + Layout.Sharpness)
            };

            ulong contract = Ptr(p + Layout.ContractPtr);
            if (contract != 0)
            {
                dto.WageWeekly = (int)U32(contract + Layout.ContractWage);
                dto.ContractEnd = Date(contract + Layout.ContractEnd);
                dto.ContractStart = Date(contract + Layout.ContractStart);
            }

            ulong pd = p + Layout.PlayingData;
            var block = MemoryScanner.ReadBytes(pd, 0x50);
            if (block != null)
            {
                for (int i = 0; i < 15; i++) dto.PositionsRaw.Add(block[Layout.Positions + i]);
                foreach (var (off, key, name, group) in AttributeMap.All)
                {
                    int v = block[off];
                    dto.Attributes.Add(new AttributeDto
                    {
                        Key = key, Name = name, Group = group,
                        Internal = v, Display = AttributeMap.Display(v)
                    });
                }
            }
            return dto;
        }
    }
}
