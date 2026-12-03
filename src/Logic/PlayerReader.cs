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
        public const int RepCurrent = 0x25E;       // u16 0–10000, текущая репутация
        public const int RepHome = 0x260;          // u16 0–10000, домашняя репутация
        public const int RepWorld = 0x262;         // u16 0–10000, мировая репутация
        public const int CurrentAbility = 0x264;   // u16
        public const int PotentialAbility = 0x266; // u16 (может быть «отрицательным» диапазоном)
        public const int Uid = 0x294;              // u32
        public const int FullNamePtr = 0x2C8;      // → [u32 len][utf8], часто пусто
        public const int FirstNameEntry = 0x2D8;   // → запись имени → [u32 len][utf8]
        public const int LastNameEntry = 0x2E0;    // → запись фамилии → [u32 len][utf8]
        public const int BirthDate = 0x310;        // date (u16 день года с 1, u16 год)
        public const int ContractPtr = 0x330;      // → db::FULL_CONTRACT

        // Персонал. У любого сотрудника (db::ACTUAL_NON_PLAYER и играющие тренеры db::ACTUAL_PLAYER_AND_NON_PLAYER)
        // есть встроенный db::NON_PLAYING_DATA; все поля сотрудника — по смещениям от него.
        // Идентификатор сотрудника в API — адрес этого блока (его первое qword — vtable NON_PLAYING_DATA).
        public const string NonPlayingDataClass = "db::NON_PLAYING_DATA";
        public const int StaffHiddenStart = 0x08;      // 26 байт 1–20: скрытые/личностные (не трогаем)
        public const int StaffAttributesStart = 0x22;  // 26 байт 1–100: видимые атрибуты персонала (на экране (v+2)/5)
        public const int StaffAttributeCount = 26;
        public const int StaffRepCurrent = 0xCC;       // u16 0–10000
        public const int StaffRepHome = 0xCE;
        public const int StaffRepWorld = 0xD0;
        public const int StaffCurrentAbility = 0xD2;   // u16 1–200 (у Хедиры 124)
        public const int StaffPotentialAbility = 0xD4; // u16 (у Хедиры 137)
        public const int StaffFullNamePtr = 0x138;
        public const int StaffFirstNameEntry = 0x148;
        public const int StaffLastNameEntry = 0x150;
        public const int StaffBirthDate = 0x180;       // date (Хедира 4.4.1987 — сверено)
        public const int StaffContractPtr = 0x1A0;     // → db::FULL_CONTRACT
        public const int ContractTeamPtr = 0x10;      // FULL_CONTRACT → db::TEAM работодателя
        public const int StaffTeamPtr = 0x58;          // → db::TEAM текущего места работы (Кабанийяс: Реал)
        public const int StaffClubPtr = 0x200;         // → db::CLUB (не текущий клуб: у Кабанийяса — Хетафе Б; запасной вариант)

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

    /// <summary>
    /// Атрибуты персонала: байты 1–100 внутри NON_PLAYING_DATA (Layout.StaffAttributesStart + индекс).
    /// </summary>
    internal static class StaffAttributeMap
    {
        // Сопоставлено по 5 сотрудникам Реала (Кабанийяс, Пинтус, Нуну Сантуш, Хедира, Тралган): описания на экране
        // монотонно зависят от значения 1–100 без единого противоречия. Пороги описаний (приблизительно):
        // ≤15 Неподходящие, ≤30 Приемлемые, ≤47 Опытные, ≤57 Средние, ≤74 Хорошие, ≤89 Очень хорошие, ≤95 Превосходные, выше — Особые.
        private const string Coach = "Тренерские", Mental = "Психологические", Know = "Уровень знаний", Med = "Мед. персонал", Scout = "Скаут", Other = "Не сопоставлено";
        public static readonly (int idx, string key, string name, string group)[] All =
        {
            (8, "attacking", "Атака", Coach),
            (11, "possession", "Владение", Coach),
            (9, "defending", "Защита", Coach),
            (25, "set_pieces", "Стандартные положения", Coach),
            (13, "tactical", "Тактика", Coach),
            (12, "technical", "Техника", Coach),
            (1, "goalkeeping", "Тренировка вратарей", Coach),
            (10, "fitness", "Физ. подготовка", Coach),
            (5, "motivating", "Мотивирование", Mental),
            (4, "man_management", "Работа с персоналом", Mental),
            (23, "negotiating", "Ведение переговоров", Know),
            (3, "judging_potential", "Оценка потенциала игрока", Know),
            (2, "judging_ability", "Оценка способностей игрока", Know),
            (24, "judging_staff", "Оценка способностей персонала", Know),
            (7, "tactical_knowledge", "Тактические знания", Know),
            (6, "sports_science", "Спортивная медицина", Med),
            (21, "physiotherapy", "Физиотерапия", Med),
            (18, "data_analysis", "Анализ данных", Scout),
            // Пока не сопоставлены: среди них «Работа с молодыми», «Авторитет», «Адаптивность», «Решительность»
            (0, "b0", "Байт 0", Other), (14, "b14", "Байт 14", Other), (15, "b15", "Байт 15", Other), (16, "b16", "Байт 16", Other),
            (17, "b17", "Байт 17", Other), (19, "b19", "Байт 19", Other), (20, "b20", "Байт 20", Other), (22, "b22", "Байт 22", Other),
        };
    }

    /// <summary>Этап 2: чтение игроков из памяти движка (только чтение).</summary>
    internal class PlayerReader
    {
        private readonly MemoryScanner _mem;
        private readonly object _lock = new object();
        private List<(ulong addr, string name, string norm, bool staff)> _index;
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
        internal static string Str(ulong lenPtr)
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

        /// <summary>0 — не человек, 1 — игрок (адрес ACTUAL_PLAYER), 2 — персонал (адрес блока NON_PLAYING_DATA).</summary>
        internal int KindOf(ulong addr)
        {
            if (!MemoryScanner.ReadQword(addr, out var vt)) return 0;
            int c = _mem.FindVtable(vt);
            if (c < 0) return 0;
            if (c == _mem.ClassIndexOf(Layout.PlayerClass)) return 1;
            if (c == _mem.ClassIndexOf(Layout.NonPlayingDataClass)) return 2;
            return 0;
        }

        internal bool IsPerson(ulong addr) => KindOf(addr) != 0;
        internal bool IsPlayer(ulong addr) => KindOf(addr) == 1;
        internal bool IsStaff(ulong addr) => KindOf(addr) == 2;

        private static string FirstName(ulong p, bool staff) => Str(Ptr(Ptr(p + (ulong)(staff ? Layout.StaffFirstNameEntry : Layout.FirstNameEntry))));
        private static string LastName(ulong p, bool staff) => Str(Ptr(Ptr(p + (ulong)(staff ? Layout.StaffLastNameEntry : Layout.LastNameEntry))));

        internal static string DisplayName(ulong p, bool staff)
        {
            var common = staff ? "" : Str(Ptr(p + Layout.CommonNamePtr));
            var first = FirstName(p, staff);
            var last = LastName(p, staff);
            var full = (first + " " + last).Trim();
            return full.Length > 0 ? full : common;
        }

        internal string DisplayName(ulong p) => DisplayName(p, IsStaff(p));

        internal static ulong ContractOf(ulong p, bool staff) => Ptr(p + (ulong)(staff ? Layout.StaffContractPtr : Layout.ContractPtr));

        internal static ulong RepAddr(ulong p, int which, bool staff) => p + (ulong)(staff
            ? (which == 0 ? Layout.StaffRepCurrent : which == 1 ? Layout.StaffRepHome : Layout.StaffRepWorld)
            : (which == 0 ? Layout.RepCurrent : which == 1 ? Layout.RepHome : Layout.RepWorld));

        private static string ClubName(ulong p, bool staff)
        {
            ulong club;
            if (staff)
            {
                // Текущий работодатель — команда из контракта (FULL_CONTRACT +0x10); +0x58 и +0x200 — запасные варианты
                ulong contract = Ptr(p + Layout.StaffContractPtr);
                ulong team = contract != 0 ? Ptr(contract + Layout.ContractTeamPtr) : 0;
                if (team == 0) team = Ptr(p + Layout.StaffTeamPtr);
                club = team != 0 ? Ptr(team + Layout.TeamClubPtr) : 0;
                if (club == 0) club = Ptr(p + Layout.StaffClubPtr);
            }
            else
            {
                ulong team = Ptr(p + Layout.TeamPtr);
                club = team != 0 ? Ptr(team + Layout.TeamClubPtr) : 0;
            }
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
                int sidx = _mem.ClassIndexOf(Layout.NonPlayingDataClass);
                if (idx < 0) throw new InvalidOperationException("Класс " + Layout.PlayerClass + " не найден в движке.");
                var sw = Stopwatch.StartNew();
                var addrs = new List<(ulong a, bool staff)>();
                var seen = new HashSet<ulong>();
                _mem.ForEachHeapChunk((baseAddr, buf, len) =>
                {
                    unsafe
                    {
                        ulong* q = (ulong*)buf;
                        int n = len / 8;
                        for (int i = 0; i < n; i++)
                        {
                            int c = _mem.FindVtable(q[i]);
                            if (c < 0 || (c != idx && c != sidx)) continue;
                            ulong a = baseAddr + (ulong)(i * 8);
                            if (seen.Add(a)) addrs.Add((a, c == sidx));
                        }
                    }
                    return true;
                }, overlap: 8);

                var list = new List<(ulong, string, string, bool)>(addrs.Count);
                foreach (var (a, staff) in addrs)
                {
                    var name = DisplayName(a, staff);
                    if (name.Length == 0) continue;
                    list.Add((a, name, Normalize(name), staff));
                }
                StaffIndexed = list.Count(x => x.Item4);
                _index = list;
                _names = null;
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

        public int StaffIndexed { get; private set; }

        /// <summary>kind: "all" — все, "players" — только игроки, "staff" — только персонал.</summary>
        public PlayerSearchResultDto Search(string query, int max, bool rebuild, string kind = "all")
        {
            EnsureIndex(rebuild);
            var q = Normalize(ToLatin(query?.Trim() ?? ""));
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var res = new PlayerSearchResultDto { Indexed = _index.Count, IndexSeconds = Math.Round(_indexSeconds, 1) };
            if (words.Length == 0) return res;

            var hits = _index.Where(x => (kind != "players" || !x.staff) && (kind != "staff" || x.staff)
                                         && words.All(w => x.norm.Contains(w))).ToList();
            res.Total = hits.Count;
            foreach (var h in hits
                         .OrderByDescending(x => x.norm.StartsWith(words[0]) || x.norm.Contains(" " + words[0]))
                         .ThenBy(x => x.name.Length)
                         .Take(max))
            {
                int k = KindOf(h.addr);
                if (k == 0 || (k == 2) != h.staff) continue; // объект мог исчезнуть (завершил карьеру и т. п.)
                bool st = h.staff;
                res.Players.Add(new PlayerBriefDto
                {
                    Id = $"{h.addr:X}",
                    Uid = st ? 0 : U32(h.addr + Layout.Uid),
                    Name = h.name,
                    Club = ClubName(h.addr, st),
                    BirthDate = Date(h.addr + (ulong)(st ? Layout.StaffBirthDate : Layout.BirthDate)),
                    Ca = U16(h.addr + (ulong)(st ? Layout.StaffCurrentAbility : Layout.CurrentAbility)),
                    Pa = (short)U16(h.addr + (ulong)(st ? Layout.StaffPotentialAbility : Layout.PotentialAbility)),
                    IsStaff = st,
                    Kind = st ? "Персонал" : "Игрок"
                });
            }
            return res;
        }

        // ---------- таблицы имён ----------
        // Имя/фамилия человека — указатель на общую запись таблицы имён (одна запись «Andriy» на всех Андриев).
        // Чтобы переименовать одного человека, переводим его указатель на другую существующую запись.
        private Dictionary<string, ulong>[] _names;

        internal static ulong NameEntryAddr(ulong p, bool staff, bool last) =>
            p + (ulong)(last ? (staff ? Layout.StaffLastNameEntry : Layout.LastNameEntry)
                             : (staff ? Layout.StaffFirstNameEntry : Layout.FirstNameEntry));

        internal static string NameOfEntry(ulong entry) => Str(Ptr(entry));

        /// <summary>Запись таблицы имён с точно таким текстом (сначала с учётом регистра). 0 — нет в базе.</summary>
        internal ulong FindNameEntry(string text, bool last)
        {
            EnsureIndex(false);
            lock (_lock)
            {
                if (_names == null)
                {
                    var first = new Dictionary<string, ulong>(StringComparer.Ordinal);
                    var second = new Dictionary<string, ulong>(StringComparer.Ordinal);
                    foreach (var x in _index)
                        for (int k = 0; k < 2; k++)
                        {
                            ulong e = Ptr(NameEntryAddr(x.addr, x.staff, k == 1));
                            if (e < 0x10000) continue;
                            var s = NameOfEntry(e);
                            if (s.Length == 0) continue;
                            var d = k == 1 ? second : first;
                            if (!d.ContainsKey(s)) d[s] = e;
                        }
                    _names = new[] { first, second };
                }
                var own = _names[last ? 1 : 0];
                var other = _names[last ? 0 : 1];
                if (own.TryGetValue(text, out var hit) || other.TryGetValue(text, out hit)) return hit;
                foreach (var d in new[] { own, other })
                    foreach (var kv in d)
                        if (string.Equals(kv.Key, text, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                return 0;
            }
        }

        /// <summary>Адреса и имена всех игроков из индекса (без персонала).</summary>
        internal List<(ulong addr, string name)> IndexedPlayers(bool rebuild)
        {
            EnsureIndex(rebuild);
            lock (_lock) return _index.Where(x => !x.staff).Select(x => (x.addr, x.name)).ToList();
        }

        /// <summary>Адреса NON_PLAYING_DATA всего персонала из индекса.</summary>
        internal List<ulong> IndexedStaff(bool rebuild)
        {
            EnsureIndex(rebuild);
            lock (_lock) return _index.Where(x => x.staff).Select(x => x.addr).ToList();
        }

        public PlayerDto Get(string id)
        {
            _mem.EnsureRtti();
            if (!ulong.TryParse(id, NumberStyles.HexNumber, null, out var p)) return null;
            int kind = KindOf(p);
            if (kind == 0) return null;
            bool st = kind == 2;

            var dto = new PlayerDto
            {
                Id = $"{p:X}",
                IsStaff = st,
                Uid = st ? 0 : U32(p + Layout.Uid),
                FirstName = FirstName(p, st),
                LastName = LastName(p, st),
                CommonName = st ? "" : Str(Ptr(p + Layout.CommonNamePtr)),
                FullName = Str(Ptr(p + (ulong)(st ? Layout.StaffFullNamePtr : Layout.FullNamePtr))),
                Club = ClubName(p, st),
                BirthDate = Date(p + (ulong)(st ? Layout.StaffBirthDate : Layout.BirthDate)),
                Ca = U16(p + (ulong)(st ? Layout.StaffCurrentAbility : Layout.CurrentAbility)),
                Pa = (short)U16(p + (ulong)(st ? Layout.StaffPotentialAbility : Layout.PotentialAbility)),
                Condition = st ? 0 : U16(p + Layout.Condition),
                Sharpness = st ? 0 : U16(p + Layout.Sharpness),
                RepCurrent = U16(RepAddr(p, 0, st)),
                RepHome = U16(RepAddr(p, 1, st)),
                RepWorld = U16(RepAddr(p, 2, st))
            };

            if (st)
            {
                var sa = MemoryScanner.ReadBytes(p + Layout.StaffAttributesStart, Layout.StaffAttributeCount);
                if (sa != null)
                    foreach (var (i, key, name, group) in StaffAttributeMap.All)
                        dto.StaffAttributes.Add(new AttributeDto { Key = key, Name = name, Group = group, Internal = sa[i], Display = AttributeMap.Display(sa[i]) });
                ulong sc = ContractOf(p, true);
                if (sc != 0)
                {
                    dto.WageWeekly = (int)U32(sc + Layout.ContractWage);
                    dto.ContractEnd = Date(sc + Layout.ContractEnd);
                    dto.ContractStart = Date(sc + Layout.ContractStart);
                }
                return dto;
            }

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
