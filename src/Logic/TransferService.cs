using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Перевод игрока в другой клуб (как «сменить клуб» в FMRTE).
    ///
    /// Что меняется (найдено разбором ссылок на игрока, см. docs/RESEARCH.md):
    ///  - состав старой команды: db::TEAM +0x38 — std::vector&lt;ACTUAL_PLAYER*&gt; (begin/end/cap) — игрок удаляется;
    ///  - состав новой команды — игрок добавляется в конец;
    ///  - игрок +0x130 и +0x138 — команда;
    ///  - контракт (FULL_CONTRACT) +0x10 и +0x18 — команда.
    /// Контракт (зарплата, срок) сохраняется. Деньги клубам не переводятся.
    /// Не поддерживаем: свободных агентов, аренды (разные команды в +0x130/+0x138), капитанов (TEAM +0x88/+0x90).
    /// </summary>
    internal unsafe class TransferService
    {
        public const string TeamClass = "db::TEAM";
        public const string HumanClass = "db::HUMAN_NON_PLAYER";
        public const int TeamClub = 0x30;
        public const int TeamUid = 0x0C;         // u32: у мужских клубов маленький, у женских ≈ 2 млрд
        public const int TeamSquad = 0x38;       // begin, +0x40 end, +0x48 capacity
        public const int TeamCaptain = 0x88;     // → игрок + 0x288 (база PERSON)
        public const int TeamViceCaptain = 0x90;
        public const int PersonBase = 0x288;
        public const int PlayerTeam = 0x130;
        public const int PlayerTeam2 = 0x138;
        public const int ContractTeam = 0x10;
        public const int ContractTeam2 = 0x18;

        private readonly MemoryScanner _mem;
        private readonly PlayerReader _reader;
        private readonly object _lock = new object();
        private List<(ulong team, ulong club)> _teams;
        private DateTime _teamsAt;

        public TransferService(MemoryScanner mem, PlayerReader reader) { _mem = mem; _reader = reader; }

        // ---------- чтение ----------
        private static ulong Ptr(ulong a) => MemoryScanner.ReadQword(a, out var v) ? v : 0;

        private bool IsClass(ulong obj, string cls)
        {
            if (obj == 0 || !MemoryScanner.ReadQword(obj, out var vt)) return false;
            int c = _mem.FindVtable(vt);
            return c >= 0 && c == _mem.ClassIndexOf(cls);
        }

        internal bool IsTeam(ulong t) => IsClass(t, TeamClass);

        internal static bool IsWomen(ulong team) =>
            MemoryScanner.ReadBytes(team + TeamUid, 4) is byte[] b && BitConverter.ToUInt32(b, 0) >= 0x7000_0000;

        internal string ClubName(ulong team)
        {
            ulong club = Ptr(team + TeamClub);
            return club == 0 ? "" : PlayerReader.Str(Ptr(club + Layout.ClubNamePtr));
        }

        /// <summary>Состав команды: (begin, end, cap) и список игроков. null — вектор выглядит неправильно.</summary>
        internal (ulong b, ulong e, ulong c, List<ulong> list)? Squad(ulong team)
        {
            ulong b = Ptr(team + TeamSquad), e = Ptr(team + TeamSquad + 8), c = Ptr(team + TeamSquad + 16);
            if (b == 0 && e == 0 && c == 0) return (0, 0, 0, new List<ulong>());
            if (b == 0 || e < b || c < e || (e - b) % 8 != 0 || (c - b) % 8 != 0 || (e - b) / 8 > 400) return null;
            var list = new List<ulong>();
            int n = (int)((e - b) / 8);
            var raw = n > 0 ? MemoryScanner.ReadBytes(b, n * 8) : new byte[0];
            if (raw == null) return null;
            for (int i = 0; i < n; i++) list.Add(BitConverter.ToUInt64(raw, i * 8));
            return (b, e, c, list);
        }

        private List<(ulong team, ulong club)> Teams(bool refresh = false)
        {
            if (_teams != null && !refresh && DateTime.Now - _teamsAt < TimeSpan.FromMinutes(10)) return _teams;
            int idx = _mem.ClassIndexOf(TeamClass);
            var list = new List<(ulong, ulong)>();
            var seen = new HashSet<ulong>();
            if (idx >= 0)
                _mem.ForEachHeapChunk((baseAddr, buf, len) =>
                {
                    ulong* q = (ulong*)buf;
                    int n = len / 8;
                    for (int i = 0; i < n; i++)
                    {
                        if (_mem.FindVtable(q[i]) != idx) continue;
                        ulong a = baseAddr + (ulong)(i * 8);
                        if (!seen.Add(a)) continue;
                        ulong club = Ptr(a + TeamClub);
                        if (club != 0) list.Add((a, club));
                    }
                    return true;
                }, overlap: 8);
            _teams = list;
            _teamsAt = DateTime.Now;
            return list;
        }

        /// <summary>Сила команды — сумма CA лучших 11 игроков, у которых эта команда указана как своя.</summary>
        private (int players, int strength) Strength(ulong team)
        {
            var sq = Squad(team);
            if (sq == null) return (0, 0);
            var cas = new List<int>();
            foreach (var p in sq.Value.list)
                if (_reader.IsPlayer(p) && Ptr(p + PlayerTeam) == team)
                    cas.Add(BitConverter.ToUInt16(MemoryScanner.ReadBytes(p + Layout.CurrentAbility, 2) ?? new byte[2], 0));
            return (sq.Value.list.Count, cas.OrderByDescending(x => x).Take(11).Sum());
        }

        /// <summary>Клубы по названию; у каждого — основная команда (самая сильная из команд клуба).</summary>
        public List<TeamBriefDto> FindTeams(string q, int max)
        {
            lock (_lock)
            {
                var norm = PlayerReader.Normalize(q ?? "");
                var byClub = Teams().GroupBy(t => t.club);
                var res = new List<TeamBriefDto>();
                foreach (var g in byClub)
                {
                    var name = PlayerReader.Str(Ptr(g.Key + Layout.ClubNamePtr));
                    var shortName = PlayerReader.Str(Ptr(g.Key + Layout.ClubShortNamePtr));
                    if (string.IsNullOrEmpty(name)) continue;
                    if (norm.Length > 0 && !PlayerReader.Normalize(name).Contains(norm) && !PlayerReader.Normalize(shortName).Contains(norm)) continue;
                    var best = g.Select(t => (t.team, s: Strength(t.team))).OrderByDescending(x => x.s.strength).First();
                    if (best.s.players == 0) continue;
                    res.Add(new TeamBriefDto { Id = $"{best.team:X}", Club = name + (IsWomen(best.team) ? " (жен.)" : ""), Players = best.s.players, Strength = best.s.strength });
                    if (res.Count >= 400) break;
                }
                return res.OrderByDescending(x => x.Strength).Take(max).ToList();
            }
        }

        /// <summary>Команда, которую тренирует пользователь: db::HUMAN_NON_PLAYER → его NON_PLAYING_DATA → контракт → команда.</summary>
        /// <summary>Люди-менеджеры (db::HUMAN_NON_PLAYER) и их NON_PLAYING_DATA внутри объекта.</summary>
        internal List<(ulong human, ulong npd)> HumanNpds()
        {
            var res = new List<(ulong, ulong)>();
            int hIdx = _mem.ClassIndexOf(HumanClass), npdIdx = _mem.ClassIndexOf(Layout.NonPlayingDataClass);
            if (hIdx < 0 || npdIdx < 0) return res;
            var humans = new List<ulong>();
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                ulong* q = (ulong*)buf;
                int n = len / 8;
                for (int i = 0; i < n; i++)
                    if (_mem.FindVtable(q[i]) == hIdx) { humans.Add(baseAddr + (ulong)(i * 8)); if (humans.Count > 8) return false; }
                return true;
            }, overlap: 8);
            foreach (var h in humans.Distinct())
            {
                var raw = MemoryScanner.ReadBytes(h, 0x1000);
                if (raw == null) continue;
                for (int off = 8; off + 8 <= raw.Length; off += 8)
                    if (_mem.FindVtable(BitConverter.ToUInt64(raw, off)) == npdIdx) { res.Add((h, h + (ulong)off)); break; }
            }
            if (res.Count > 0) return res;

            // В части сейвов объект человека не начинается с vtable HUMAN_NON_PLAYER (видно только NPD).
            // Тогда узнаём человека по спискам игроков: только у него NPD +0x228 содержит списки, чей владелец — NPD − 8.
            foreach (var npd in _reader.IndexedStaff(false))
                if (OwnsLists(npd)) res.Add((npd - 8, npd));
            return res;
        }

        internal const int NpdLists = 0x228;

        /// <summary>NPD +0x228 — вектор списков игроков, у каждого +0xD0 = NPD − 8 (так устроено только у человека).</summary>
        internal static bool OwnsLists(ulong npd)
        {
            var v = MemoryScanner.ReadBytes(npd + NpdLists, 16);
            if (v == null) return false;
            ulong b = BitConverter.ToUInt64(v, 0), e = BitConverter.ToUInt64(v, 8);
            if (b == 0 || e <= b || (e - b) % 8 != 0 || (e - b) / 8 > 64) return false;
            ulong first = Ptr(b);
            return first != 0 && Ptr(first + 0xD0) == npd - 8;
        }

        public TeamBriefDto MyTeam()
        {
            lock (_lock)
            {
                foreach (var (_, npd) in HumanNpds())
                {
                    ulong contract = Ptr(npd + Layout.StaffContractPtr);
                    ulong team = contract != 0 ? Ptr(contract + ContractTeam) : 0;
                    if (!IsTeam(team)) continue;
                    var s = Strength(team);
                    return new TeamBriefDto { Id = $"{team:X}", Club = ClubName(team), Players = s.players, Strength = s.strength };
                }
                return null;
            }
        }

        // ---------- запись ----------

        private static void W64(ulong addr, ulong v)
        {
            if (!MemoryScanner.WriteBytes(addr, BitConverter.GetBytes(v)))
                throw new InvalidOperationException($"Не удалось записать по адресу 0x{addr:X}");
        }

        /// <summary>
        /// Записать список в буфер [b, c) и (если keepHeader=false) заголовок вектора команды (begin/end/cap).
        /// Хвост буфера обнуляется.
        /// </summary>
        private static void WriteList(ulong team, ulong b, ulong c, List<ulong> list, bool keepHeader)
        {
            int cap = (int)((c - b) / 8);
            if (list.Count > cap) throw new InvalidOperationException("Внутренняя ошибка: список не помещается в буфер");
            var data = new byte[cap * 8];
            for (int i = 0; i < list.Count; i++) BitConverter.GetBytes(list[i]).CopyTo(data, i * 8);
            if (cap > 0 && !MemoryScanner.WriteBytes(b, data)) throw new InvalidOperationException("Не удалось записать состав");
            var hdr = new byte[24];
            BitConverter.GetBytes(b).CopyTo(hdr, 0);
            BitConverter.GetBytes(b + (ulong)(list.Count * 8)).CopyTo(hdr, 8);
            BitConverter.GetBytes(c).CopyTo(hdr, 16);
            if (keepHeader)
            {
                if (!MemoryScanner.WriteBytes(team + TeamSquad + 8, hdr.Skip(8).Take(8).ToArray())) throw new InvalidOperationException("Не удалось записать состав");
            }
            else if (!MemoryScanner.WriteBytes(team + TeamSquad, hdr)) throw new InvalidOperationException("Не удалось записать состав");
        }

        /// <summary>Команда-донор буфера: ёмкость ≥ need, а её состав помещается в буфер ёмкостью capDst. Берём самый маленький подходящий.</summary>
        private (ulong team, ulong b, ulong c, List<ulong> list)? FindDonor(ulong from, ulong to, int need, ulong capDst)
        {
            (ulong, ulong, ulong, List<ulong>)? best = null;
            ulong bestCap = ulong.MaxValue;
            foreach (var (team, _) in Teams())
            {
                if (team == from || team == to) continue;
                var sq = Squad(team);
                if (sq == null || sq.Value.b == 0) continue;
                ulong cap = (sq.Value.c - sq.Value.b) / 8;
                if (cap < (ulong)need || (ulong)sq.Value.list.Count > capDst || cap >= bestCap) continue;
                if (!sq.Value.list.All(x => _reader.IsPlayer(x))) continue;
                best = (team, sq.Value.b, sq.Value.c, sq.Value.list);
                bestCap = cap;
            }
            return best;
        }

        /// <summary>Если игрок — капитан или вице-капитан команды, место освобождается (пустой капитан — обычное состояние у многих команд).</summary>
        private static void ClearCaptaincy(ulong team, ulong p)
        {
            ulong pb = p + PersonBase;
            if (Ptr(team + TeamCaptain) == pb) W64(team + TeamCaptain, 0);
            if (Ptr(team + TeamViceCaptain) == pb) W64(team + TeamViceCaptain, 0);
        }

        /// <summary>
        /// Сделать свободным агентом: убрать из состава, обнулить команду (+0x130/+0x138) и контракт (+0x330) — так устроены
        /// свободные агенты в памяти игры. Объект контракта не удаляется: его адрес нужен для отката.
        /// </summary>
        public (ulong from, ulong contract, bool team2) Release(ulong p)
        {
            lock (_lock)
            {
                if (!_reader.IsPlayer(p)) throw new ArgumentException("Это не игрок (или объект в памяти сменился — повторите поиск).");
                ulong from = Ptr(p + PlayerTeam);
                if (from == 0) throw new ArgumentException("Игрок уже свободный агент.");
                ulong team2 = Ptr(p + PlayerTeam2);
                if (!IsTeam(from) || (team2 != from && team2 != 0))
                    throw new ArgumentException("Игрок в аренде или заявлен за другую команду клуба — пропущен.");
                ulong contract = Ptr(p + Layout.ContractPtr);
                if (contract == 0 || Ptr(contract + ContractTeam) != from)
                    throw new ArgumentException("Контракт игрока не совпадает с его командой (аренда/особый случай) — пропущен.");
                var src = Squad(from) ?? throw new InvalidOperationException("Состав команды выглядит необычно — операция не выполнена.");
                if (!src.list.Contains(p)) throw new InvalidOperationException("Игрок не найден в составе своей команды — операция не выполнена.");

                WriteList(from, src.b, src.c, src.list.Where(x => x != p).ToList(), keepHeader: true);
                ClearCaptaincy(from, p);
                W64(p + PlayerTeam, 0);
                W64(p + PlayerTeam2, 0);
                W64(p + Layout.ContractPtr, 0);

                if (Ptr(p + PlayerTeam) != 0 || (Squad(from)?.list.Contains(p) ?? true))
                    throw new InvalidOperationException("Проверка после операции не прошла — отмените её в журнале.");
                return (from, contract, team2 != 0);
            }
        }

        /// <summary>Откат «свободного агента»: вернуть контракт, команду и место в составе.</summary>
        public void Restore(ulong p, ulong team, ulong contract, bool team2)
        {
            lock (_lock)
            {
                if (!_reader.IsPlayer(p)) throw new ArgumentException("Игрок не найден в памяти.");
                if (Ptr(p + PlayerTeam) != 0) throw new InvalidOperationException("Игрок уже в команде — откат не нужен.");
                if (!IsTeam(team) || !IsClass(contract, "db::FULL_CONTRACT") || Ptr(contract + ContractTeam) != team)
                    throw new InvalidOperationException("Команда или контракт уже не те (игра перезапускалась?) — откат невозможен.");
                var dst = Squad(team) ?? throw new InvalidOperationException("Состав команды выглядит необычно.");
                var dstNew = dst.list.Concat(new[] { p }).ToList();
                if (dst.e < dst.c) WriteList(team, dst.b, dst.c, dstNew, keepHeader: true);
                else
                {
                    var donor = FindDonor(0, team, dstNew.Count, (dst.c - dst.b) / 8)
                        ?? throw new InvalidOperationException("Не нашёл, как расширить состав команды.");
                    WriteList(team, donor.b, donor.c, dstNew, keepHeader: false);
                    WriteList(donor.team, dst.b, dst.c, donor.list, keepHeader: false);
                }
                W64(p + Layout.ContractPtr, contract);
                W64(p + PlayerTeam, team);
                if (team2) W64(p + PlayerTeam2, team);
            }
        }

        /// <summary>Перевод. Возвращает (старая команда, новая команда). Бросает исключение до любой записи, если что-то не сходится.</summary>
        public (ulong from, ulong to, string how) Transfer(ulong p, ulong to)
        {
            lock (_lock)
            {
                if (!_reader.IsPlayer(p)) throw new ArgumentException("Это не игрок (или объект в памяти сменился — повторите поиск).");
                if (!IsTeam(to)) throw new ArgumentException("Команда назначения не найдена в памяти — повторите поиск клуба.");
                ulong from = Ptr(p + PlayerTeam);
                if (from == 0 || !IsTeam(from)) throw new ArgumentException("У игрока нет клуба (свободный агент) — такие переводы пока не поддерживаются.");
                if (from == to) throw new ArgumentException("Игрок уже в этой команде.");
                // +0x138 у части игроков основы пустое (Беллингем, Мбаппе…) — это обычное состояние; другое значение — аренда/особый случай
                ulong team2 = Ptr(p + PlayerTeam2);
                if (team2 != from && team2 != 0) throw new ArgumentException("Игрок в аренде или заявлен за другую команду клуба — такие переводы пока не поддерживаются.");
                ulong contract = Ptr(p + Layout.ContractPtr);
                if (contract == 0 || Ptr(contract + ContractTeam) != from || Ptr(contract + ContractTeam2) != from)
                    throw new ArgumentException("Контракт игрока не совпадает с его командой (аренда/особый случай) — перевод не выполнен.");

                var src = Squad(from) ?? throw new InvalidOperationException("Состав старой команды выглядит необычно — перевод не выполнен.");
                var dst = Squad(to) ?? throw new InvalidOperationException("Состав новой команды выглядит необычно — перевод не выполнен.");
                int idx = src.list.IndexOf(p);
                if (idx < 0) throw new InvalidOperationException("Игрок не найден в составе своей команды — перевод не выполнен.");
                if (dst.list.Contains(p)) throw new InvalidOperationException("Игрок уже числится в составе новой команды.");

                if (IsWomen(from) != IsWomen(to))
                    throw new ArgumentException("Нельзя переводить между мужской и женской командой.");

                var srcRest = src.list.Where(x => x != p).ToList();
                var dstNew = dst.list.Concat(new[] { p }).ToList();
                string how;
                if (dst.e < dst.c)
                {
                    how = "в составе было место";
                    WriteList(from, src.b, src.c, srcRest, keepHeader: true);
                    WriteList(to, dst.b, dst.c, dstNew, keepHeader: true);
                }
                else
                {
                    // Состав новой команды заполнен. Память под составы выделяет собственный распределитель игры —
                    // расширить «свой» буфер нельзя. Поэтому меняемся буферами с командой, у которой буфер больше:
                    // все буферы остаются выделенными игрой, у каждого вектора — правильная ёмкость.
                    ulong capDst = (dst.c - dst.b) / 8, capSrc = (src.c - src.b) / 8;
                    if (src.b != 0 && capSrc >= (ulong)dstNew.Count && capDst >= (ulong)srcRest.Count)
                    {
                        how = "обмен буферами со старой командой";
                        WriteList(to, src.b, src.c, dstNew, keepHeader: false);
                        WriteList(from, dst.b, dst.c, srcRest, keepHeader: false);
                    }
                    else
                    {
                        var donor = FindDonor(from, to, dstNew.Count, capDst)
                            ?? throw new InvalidOperationException("Не нашёл, как расширить состав новой команды — перевод не выполнен.");
                        how = $"обмен буферами с «{ClubName(donor.team)}»";
                        WriteList(from, src.b, src.c, srcRest, keepHeader: true);
                        WriteList(to, donor.b, donor.c, dstNew, keepHeader: false);
                        WriteList(donor.team, dst.b, dst.c, donor.list, keepHeader: false);
                    }
                }

                ClearCaptaincy(from, p);

                // 3) ссылки игрока и контракта
                W64(p + PlayerTeam, to);
                if (team2 != 0) W64(p + PlayerTeam2, to);
                W64(contract + ContractTeam, to);
                W64(contract + ContractTeam2, to);

                // проверка
                var s1 = Squad(from); var s2 = Squad(to);
                if (s1 == null || s2 == null || s1.Value.list.Contains(p) || !s2.Value.list.Contains(p) || Ptr(p + PlayerTeam) != to)
                    throw new InvalidOperationException("Проверка после перевода не прошла — проверьте игрока в игре и отмените перевод в журнале.");
                return (from, to, how);
            }
        }
    }
}
