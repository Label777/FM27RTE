using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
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

        // ---------- WinAPI: кучи процесса ----------
        [DllImport("kernel32.dll")] private static extern uint GetProcessHeaps(uint count, IntPtr[] heaps);
        [DllImport("kernel32.dll")] private static extern bool HeapValidate(IntPtr heap, uint flags, IntPtr mem);
        [DllImport("kernel32.dll")] private static extern UIntPtr HeapSize(IntPtr heap, uint flags, IntPtr mem);
        [DllImport("kernel32.dll")] private static extern IntPtr HeapAlloc(IntPtr heap, uint flags, UIntPtr bytes);

        /// <summary>Куча процесса, которой принадлежит блок ptr (ptr — начало блока), или IntPtr.Zero.</summary>
        internal static IntPtr HeapOf(ulong ptr, out ulong size)
        {
            size = 0;
            var heaps = new IntPtr[256];
            uint n = GetProcessHeaps((uint)heaps.Length, heaps);
            for (int i = 0; i < Math.Min(n, (uint)heaps.Length); i++)
            {
                try
                {
                    if (!HeapValidate(heaps[i], 0, (IntPtr)(long)ptr)) continue;
                    size = (ulong)HeapSize(heaps[i], 0, (IntPtr)(long)ptr);
                    if (size == ulong.MaxValue || size == 0) continue;
                    return heaps[i];
                }
                catch { }
            }
            return IntPtr.Zero;
        }

        // ---------- чтение ----------
        private static ulong Ptr(ulong a) => MemoryScanner.ReadQword(a, out var v) ? v : 0;

        private bool IsClass(ulong obj, string cls)
        {
            if (obj == 0 || !MemoryScanner.ReadQword(obj, out var vt)) return false;
            int c = _mem.FindVtable(vt);
            return c >= 0 && c == _mem.ClassIndexOf(cls);
        }

        internal bool IsTeam(ulong t) => IsClass(t, TeamClass);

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
                    res.Add(new TeamBriefDto { Id = $"{best.team:X}", Club = name, Players = best.s.players, Strength = best.s.strength });
                    if (res.Count >= 400) break;
                }
                return res.OrderByDescending(x => x.Strength).Take(max).ToList();
            }
        }

        /// <summary>Команда, которую тренирует пользователь: db::HUMAN_NON_PLAYER → его NON_PLAYING_DATA → контракт → команда.</summary>
        public TeamBriefDto MyTeam()
        {
            lock (_lock)
            {
                int hIdx = _mem.ClassIndexOf(HumanClass), npdIdx = _mem.ClassIndexOf(Layout.NonPlayingDataClass);
                if (hIdx < 0 || npdIdx < 0) return null;
                var humans = new List<ulong>();
                _mem.ForEachHeapChunk((baseAddr, buf, len) =>
                {
                    ulong* q = (ulong*)buf;
                    int n = len / 8;
                    for (int i = 0; i < n; i++)
                        if (_mem.FindVtable(q[i]) == hIdx) { humans.Add(baseAddr + (ulong)(i * 8)); if (humans.Count > 8) return false; }
                    return true;
                }, overlap: 8);

                foreach (var h in humans)
                {
                    var raw = MemoryScanner.ReadBytes(h, 0x1000);
                    if (raw == null) continue;
                    for (int off = 8; off + 8 <= raw.Length; off += 8)
                    {
                        if (_mem.FindVtable(BitConverter.ToUInt64(raw, off)) != npdIdx) continue;
                        ulong npd = h + (ulong)off;
                        ulong contract = Ptr(npd + Layout.StaffContractPtr);
                        ulong team = contract != 0 ? Ptr(contract + ContractTeam) : 0;
                        if (!IsTeam(team)) continue;
                        var s = Strength(team);
                        return new TeamBriefDto { Id = $"{team:X}", Club = ClubName(team), Players = s.players, Strength = s.strength };
                    }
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
                if (Ptr(p + PlayerTeam2) != from) throw new ArgumentException("Игрок в аренде или заявлен за другую команду клуба — такие переводы пока не поддерживаются.");
                ulong contract = Ptr(p + Layout.ContractPtr);
                if (contract == 0 || Ptr(contract + ContractTeam) != from || Ptr(contract + ContractTeam2) != from)
                    throw new ArgumentException("Контракт игрока не совпадает с его командой (аренда/особый случай) — перевод не выполнен.");
                ulong pb = p + PersonBase;
                if (Ptr(from + TeamCaptain) == pb || Ptr(from + TeamViceCaptain) == pb)
                    throw new ArgumentException("Игрок — капитан или вице-капитан. Сначала назначьте другого капитана в игре.");

                var src = Squad(from) ?? throw new InvalidOperationException("Состав старой команды выглядит необычно — перевод не выполнен.");
                var dst = Squad(to) ?? throw new InvalidOperationException("Состав новой команды выглядит необычно — перевод не выполнен.");
                int idx = src.list.IndexOf(p);
                if (idx < 0) throw new InvalidOperationException("Игрок не найден в составе своей команды — перевод не выполнен.");
                if (dst.list.Contains(p)) throw new InvalidOperationException("Игрок уже числится в составе новой команды.");

                // Готовим новый буфер состава новой команды, если места нет.
                string how;
                ulong newBuf = 0, newCap = 0;
                if (dst.e < dst.c) how = "место в составе было";
                else
                {
                    if (dst.b == 0) throw new InvalidOperationException("У команды назначения пустой состав без памяти — перевод не выполнен.");
                    var heap = HeapOf(dst.b, out var blk);
                    if (heap == IntPtr.Zero)
                        throw new InvalidOperationException("Не удалось расширить состав новой команды (память игры устроена иначе) — перевод не выполнен.");
                    int n = dst.list.Count;
                    int cap = Math.Max(n + 8, n * 3 / 2);
                    var mem = HeapAlloc(heap, 0x8 /* HEAP_ZERO_MEMORY */, (UIntPtr)(ulong)(cap * 8));
                    if (mem == IntPtr.Zero) throw new InvalidOperationException("Нет памяти для расширения состава.");
                    newBuf = (ulong)(long)mem;
                    newCap = newBuf + (ulong)(cap * 8);
                    var copy = MemoryScanner.ReadBytes(dst.b, n * 8);
                    if (copy == null || !MemoryScanner.WriteBytes(newBuf, copy))
                        throw new InvalidOperationException("Не удалось подготовить новый буфер состава.");
                    how = $"состав расширен до {cap}";
                }

                // 1) убираем из старого состава: сдвиг хвоста и end − 8
                int count = src.list.Count;
                if (idx < count - 1)
                {
                    var tail = MemoryScanner.ReadBytes(src.b + (ulong)((idx + 1) * 8), (count - idx - 1) * 8);
                    if (tail == null || !MemoryScanner.WriteBytes(src.b + (ulong)(idx * 8), tail))
                        throw new InvalidOperationException("Не удалось изменить состав старой команды.");
                }
                W64(src.e - 8, 0);
                W64(from + TeamSquad + 8, src.e - 8);

                // 2) добавляем в новый состав
                if (newBuf == 0)
                {
                    W64(dst.e, p);
                    W64(to + TeamSquad + 8, dst.e + 8);
                }
                else
                {
                    ulong end = newBuf + (ulong)(dst.list.Count * 8);
                    W64(end, p);
                    var hdr = new byte[24];
                    BitConverter.GetBytes(newBuf).CopyTo(hdr, 0);
                    BitConverter.GetBytes(end + 8).CopyTo(hdr, 8);
                    BitConverter.GetBytes(newCap).CopyTo(hdr, 16);
                    if (!MemoryScanner.WriteBytes(to + TeamSquad, hdr)) throw new InvalidOperationException("Не удалось записать новый состав.");
                    // старый буфер не освобождаем: на него могут ещё смотреть, утечка — несколько сотен байт
                }

                // 3) ссылки игрока и контракта
                W64(p + PlayerTeam, to);
                W64(p + PlayerTeam2, to);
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
