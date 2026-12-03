using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Консоль исследования памяти движка (только чтение). Команды приходят из программы,
    /// результат пишется в research/dev_out.txt. Нужна, чтобы исследовать структуры без перезапуска игры.
    /// </summary>
    internal unsafe class DevConsole
    {
        private const string Help = @"Команды (адреса в hex, можно 0x1234+0x148):
  read АДРЕС [ДЛИНА]          — hex-дамп с пометками vtable
  obj АДРЕС [ДЛИНА]           — дамп + куда ведут указатели (класс объекта или строка)
  str АДРЕС [ДЛИНА]           — прочитать строку UTF-8 и UTF-16
  find ТЕКСТ [МАКС]           — найти текст в памяти (UTF-8 и UTF-16), с владельцем
  findhex ""AA BB CC"" [МАКС]   — найти байты
  findptr АДРЕС [ОКНО] [МАКС] — кто ссылается на [АДРЕС, АДРЕС+ОКНО)
  squad КОМАНДА               — состав команды (адрес db::TEAM из teams)
  release ИГРОК…              — сделать свободными агентами (пишется в журнал, отменяется там же)
  transfer КОМАНДА ИГРОК…     — перевести игроков в команду (пишется в журнал)
  myteam                      — ваш клуб (команда, которую вы тренируете)
  lists                       — списки игроков из игры (Селекция → Списки)
  teams НАЗВАНИЕ              — клубы: основная команда, состав, куча памяти состава
  refs АДРЕС [МАКС]           — кто ссылается на объект; для ссылок из массивов — чей это массив (владелец, смещение, длина)
  findval ЧИСЛО РАЗМЕР [КЛАСС] [МАКС] — найти число (1/2/4/8 байт), можно только внутри объектов класса
  inst КЛАСС [МАКС]           — адреса объектов класса
  classes ФИЛЬТР              — классы движка, в имени которых есть фильтр
  field КЛАСС СМЕЩЕНИЕ РАЗМЕР [МАКС] — значения поля у первых объектов класса
  player ИМЯ                  — найти игрока: адрес, клуб, байты позиций
  staff ИМЯ                   — найти персонал: адрес, клуб, байты атрибутов
  snap ИМЯ [ДЛИНА]            — запомнить объект игрока (и его контракт) для сравнения
  diff ИМЯ                    — что изменилось в объекте с момента snap
  scanfields КЛАСС ДЛИНА РАЗМЕР [N] — статистика каждого поля по N объектам класса (поиск полей по диапазону)
  snapdeep ИМЯ                — снимок игрока и всех объектов, на которые он ссылается (по 0x300 байт)
  diffdeep ИМЯ                — что изменилось в игроке и связанных объектах с момента snapdeep";

        private readonly MemoryScanner _mem;
        internal PlayerReader Players { get; set; }
        internal TransferService Transfers { get; set; }
        internal PlayerEditor Editor { get; set; }
        private readonly Dictionary<string, (ulong addr, byte[] data, ulong contract, byte[] cdata)> _snaps = new Dictionary<string, (ulong, byte[], ulong, byte[])>();
        private readonly ManualLogSource _log;
        private readonly string _out;
        private int _running;

        public bool IsRunning => Volatile.Read(ref _running) == 1;
        public string Message { get; private set; } = "";

        public DevConsole(MemoryScanner mem, ManualLogSource log, string outFolder)
        {
            _mem = mem;
            _log = log;
            _out = outFolder;
        }

        public bool RunInBackground(string commands)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
            Message = "Выполняю…";
            Task.Run(() =>
            {
                var sb = new StringBuilder();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    _mem.EnsureRtti();
                    foreach (var raw in (commands ?? "").Split('\n'))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        sb.AppendLine("> " + line);
                        try { Execute(line, sb); }
                        catch (Exception ex) { sb.AppendLine("ОШИБКА: " + ex.Message); }
                        sb.AppendLine();
                    }
                    Message = $"Готово за {sw.Elapsed.TotalSeconds:0.0} с.";
                }
                catch (Exception ex)
                {
                    sb.AppendLine("ОШИБКА: " + ex);
                    Message = "Ошибка: " + ex.Message;
                }
                finally
                {
                    try
                    {
                        Directory.CreateDirectory(_out);
                        File.WriteAllText(Path.Combine(_out, "dev_out.txt"), sb.ToString());
                        File.AppendAllText(Path.Combine(_out, "dev_log.txt"),
                            $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{sb}");
                    }
                    catch { }
                    Volatile.Write(ref _running, 0);
                }
            });
            return true;
        }

        // ---------------- разбор ----------------

        private static List<string> Tokenize(string line)
        {
            var list = new List<string>();
            var cur = new StringBuilder();
            bool q = false;
            foreach (var c in line)
            {
                if (c == '"') { q = !q; continue; }
                if (char.IsWhiteSpace(c) && !q)
                {
                    if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0) list.Add(cur.ToString());
            return list;
        }

        private static ulong Num(string s)
        {
            ulong total = 0;
            foreach (var part in s.Split('+'))
            {
                var p = part.Trim();
                if (p.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    total += ulong.Parse(p.Substring(2), NumberStyles.HexNumber);
                else if (p.Length > 0 && p.All(char.IsDigit) && !p.Any(c => "abcdefABCDEF".Contains(c)) && p.Length < 6)
                    total += ulong.Parse(p);           // короткие десятичные числа: длины, количества
                else
                    total += ulong.Parse(p, NumberStyles.HexNumber);
            }
            return total;
        }

        private static int Int(List<string> t, int i, int def) => t.Count > i ? (int)Num(t[i]) : def;

        private void Execute(string line, StringBuilder sb)
        {
            var t = Tokenize(line);
            var cmd = t[0].ToLowerInvariant();
            switch (cmd)
            {
                case "help": sb.AppendLine(Help); break;
                case "read": sb.Append(_mem.Dump(Num(t[1]), Math.Min(Int(t, 2, 0x200), 0x4000), "read")); break;
                case "obj": Obj(Num(t[1]), Math.Min(Int(t, 2, 0x400), 0x2000), sb); break;
                case "str": Str(Num(t[1]), Math.Min(Int(t, 2, 0x100), 0x1000), sb); break;
                case "find": FindBytes(Variants(t[1]), Int(t, 2, 30), sb); break;
                case "findhex":
                    FindBytes(new List<(string, byte[])> { ("hex", t[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => Convert.ToByte(x, 16)).ToArray()) }, Int(t, 2, 30), sb);
                    break;
                case "findptr": FindPtr(Num(t[1]), Int(t, 2, 8), Int(t, 3, 30), sb); break;
                case "findval": FindVal(t, sb); break;
                case "refs": Refs(Num(t[1]), Int(t, 2, 200), sb); break;
                case "squad":
                {
                    ulong tm = Num(t[1]);
                    var sq = Transfers.Squad(tm);
                    sb.AppendLine($"{Transfers.ClubName(tm)}: {(sq == null ? "?" : sq.Value.list.Count.ToString())} игроков");
                    if (sq != null)
                        foreach (var pl in sq.Value.list)
                            sb.AppendLine($"  0x{pl:X}  {Players.DisplayName(pl)}  | команда 0x{PlayerReader.Ptr(pl + TransferService.PlayerTeam):X} / 0x{PlayerReader.Ptr(pl + TransferService.PlayerTeam2):X}");
                    break;
                }
                case "release":
                    foreach (var id in t.Skip(1))
                        try { var r = Editor.Release($"{Num(id):X}"); sb.AppendLine($"  {r.Record.PlayerName}: {r.Record.OldValue} → свободный агент (журнал №{r.Record.Seq})"); }
                        catch (Exception ex) { sb.AppendLine($"  0x{Num(id):X}: НЕ ВЫПОЛНЕНО — {ex.Message}"); }
                    break;
                case "transfer":
                {
                    string team = $"{Num(t[1]):X}";
                    foreach (var id in t.Skip(2))
                        try { var r = Editor.Transfer(new FM27RTE.Shared.TransferRequestDto { PlayerId = $"{Num(id):X}", TeamId = team }); sb.AppendLine($"  {r.Record.PlayerName}: {r.Record.OldValue} → {r.Record.NewValue} (журнал №{r.Record.Seq})"); }
                        catch (Exception ex) { sb.AppendLine($"  0x{Num(id):X}: НЕ ВЫПОЛНЕНО — {ex.Message}"); }
                    break;
                }
                case "myteam":
                {
                    var m = Transfers?.MyTeam();
                    sb.AppendLine(m == null ? "Ваш клуб не найден" : $"Ваш клуб: {m.Club}, команда 0x{m.Id}, игроков {m.Players}, сила {m.Strength}");
                    break;
                }
                case "teams":
                    foreach (var tm in Transfers.FindTeams(string.Join(" ", t.Skip(1)), 20))
                    {
                        ulong ta = ulong.Parse(tm.Id, NumberStyles.HexNumber);
                        var sq = Transfers.Squad(ta);
                        ulong b = sq?.b ?? 0;
                        sb.AppendLine($"  0x{tm.Id}  {tm.Club} | игроков {tm.Players} | сила {tm.Strength} | состав 0x{b:X} cap {(sq == null ? 0 : (int)((sq.Value.c - sq.Value.b) / 8))}");
                    }
                    break;
                case "inst": Inst(t[1], Int(t, 2, 10), sb); break;
                case "lists":
                {
                    var ls = new ShortlistService(_mem, Transfers).Load();
                    sb.AppendLine($"Списков: {ls.Lists.Count}");
                    foreach (var l in ls.Lists)
                    {
                        sb.AppendLine($"  {l.Name} [{l.Kind}] — игроков {l.Ids.Count}");
                        foreach (var id in l.Ids.Take(60)) sb.AppendLine($"    0x{id}  {Players.DisplayName(ulong.Parse(id, NumberStyles.HexNumber))}");
                    }
                    break;
                }
                case "classes":
                    var f = t.Count > 1 ? t[1] : "";
                    foreach (var n in _mem.ClassNames.Where(n => n.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(n => n).Take(500))
                        sb.AppendLine("  " + n);
                    break;
                case "field": Field(t, sb); break;
                case "player": PlayerCmd(string.Join(" ", t.Skip(1)), sb); break;
                case "staff": StaffCmd(string.Join(" ", t.Skip(1)), sb); break;
                case "staffpattern": StaffPattern(t, sb); break;
                case "staffrestore": StaffRestore(t, sb); break;
                case "snap": Snap(t, sb); break;
                case "diff": Diff(string.Join(" ", t.Skip(1)), sb); break;
                case "scanfields": ScanFields(t, sb); break;
                case "snapdeep": SnapDeep(string.Join(" ", t.Skip(1)), sb); break;
                case "diffdeep": DiffDeep(string.Join(" ", t.Skip(1)), sb); break;
                default: sb.AppendLine("Неизвестная команда. help — список команд."); break;
            }
        }

        // ---------------- команды ----------------

        private string Describe(ulong ptr)
        {
            if (ptr < 0x10000 || ptr > 0x7FFF_FFFF_FFFF) return null;
            if (ptr >= _mem.ModuleBase && ptr < _mem.ModuleBase + _mem.ModuleSize)
            {
                int c = _mem.FindVtable(ptr);
                return c >= 0 ? "vtable " + _mem.ClassNames[c] : $"engine+0x{ptr - _mem.ModuleBase:X}";
            }
            if (!MemoryScanner.ReadQword(ptr, out var first)) return null;
            int cls = _mem.FindVtable(first);
            if (cls >= 0) return "объект " + _mem.ClassNames[cls];
            var data = MemoryScanner.ReadBytes(ptr, 64);
            if (data == null) return "?";
            var s8 = Printable(Encoding.UTF8.GetString(data));
            var s16 = Printable(Encoding.Unicode.GetString(data));
            if (s16.Length >= 3 && s16.Length >= s8.Length / 2) return $"utf16 \"{s16}\"";
            if (s8.Length >= 3) return $"utf8 \"{s8}\"";
            var owner = _mem.FindOwner(ptr, 0x400);
            if (owner.cls != null) return $"внутри {owner.cls} @0x{owner.obj:X}+0x{owner.offset:X}";
            return $"данные {BitConverter.ToString(data, 0, 16).Replace("-", " ")}";
        }

        private static string Printable(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s)
            {
                if (c == '\0') break;
                if (char.IsControl(c) || c == '�') break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        private void Obj(ulong addr, int len, StringBuilder sb)
        {
            var owner = _mem.FindOwner(addr, 0x800);
            if (owner.cls != null) sb.AppendLine($"Владелец: {owner.cls} @0x{owner.obj:X} (+0x{owner.offset:X})");
            sb.Append(_mem.Dump(addr, len, $"obj 0x{addr:X}"));
            var data = MemoryScanner.ReadBytes(addr, len);
            if (data == null) return;
            sb.AppendLine("Указатели:");
            for (int i = 0; i + 8 <= data.Length; i += 8)
            {
                ulong q = BitConverter.ToUInt64(data, i);
                var d = Describe(q);
                if (d != null && !d.StartsWith("данные")) sb.AppendLine($"  +{i:X3} → 0x{q:X}  {d}");
            }
        }

        private void Str(ulong addr, int len, StringBuilder sb)
        {
            var data = MemoryScanner.ReadBytes(addr, len);
            if (data == null) { sb.AppendLine("(не читается)"); return; }
            sb.AppendLine("utf8:  " + Printable(Encoding.UTF8.GetString(data)));
            sb.AppendLine("utf16: " + Printable(Encoding.Unicode.GetString(data)));
        }

        private static List<(string, byte[])> Variants(string text) => new List<(string, byte[])>
        {
            ("utf8", Encoding.UTF8.GetBytes(text)),
            ("utf16", Encoding.Unicode.GetBytes(text))
        };

        private void FindBytes(List<(string kind, byte[] pat)> pats, int max, StringBuilder sb)
        {
            var hits = new List<(string kind, ulong addr)>();
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                var span = new ReadOnlySpan<byte>((void*)buf, len);
                foreach (var (kind, pat) in pats)
                {
                    int start = 0;
                    while (start < len)
                    {
                        int idx = span.Slice(start).IndexOf(pat);
                        if (idx < 0) break;
                        ulong a = baseAddr + (ulong)(start + idx);
                        if (!hits.Any(h => h.addr == a)) hits.Add((kind, a));
                        start += idx + pat.Length;
                        if (hits.Count >= max) return false;
                    }
                }
                return true;
            }, overlap: 256);
            sb.AppendLine($"Найдено: {hits.Count}{(hits.Count >= max ? "+" : "")}");
            foreach (var (kind, a) in hits)
            {
                var owner = _mem.FindOwner(a, 0x800);
                var ctx = MemoryScanner.ReadBytes(a >= 16 ? a - 16 : a, 48);
                sb.AppendLine($"  {kind} 0x{a:X}  " +
                              (owner.cls != null ? $"в {owner.cls} @0x{owner.obj:X}+0x{owner.offset:X}" : "владелец не найден") +
                              (ctx != null ? $"  | {BitConverter.ToString(ctx).Replace("-", " ")}" : ""));
            }
        }

        private void FindPtr(ulong target, int window, int max, StringBuilder sb)
        {
            ulong lo = target, hi = target + (ulong)Math.Max(1, window);
            var hits = new List<(ulong at, ulong val)>();
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                ulong* q = (ulong*)buf;
                int n = len / 8;
                for (int i = 0; i < n; i++)
                {
                    ulong v = q[i];
                    if (v < lo || v >= hi) continue;
                    ulong at = baseAddr + (ulong)(i * 8);
                    if (!hits.Any(h => h.at == at)) hits.Add((at, v));
                    if (hits.Count >= max) return false;
                }
                return true;
            }, overlap: 8);
            sb.AppendLine($"Ссылок на [0x{lo:X}, 0x{hi:X}): {hits.Count}{(hits.Count >= max ? "+" : "")}");
            foreach (var (at, val) in hits)
            {
                var owner = _mem.FindOwner(at, 0x2000);
                sb.AppendLine($"  0x{at:X} → 0x{val:X}  " +
                              (owner.cls != null ? $"поле {owner.cls} @0x{owner.obj:X}+0x{owner.offset:X}" : "владелец не найден"));
            }
        }

        private bool IsObj(ulong p)
        {
            if (p < 0x10000 || p > 0x7FFF_FFFF_FFFF || (p & 7) != 0) return false;
            return MemoryScanner.ReadQword(p, out var vt) && _mem.FindVtable(vt) >= 0;
        }

        // Ссылки на объект + разбор массивов указателей, в которых он лежит: начало/длина массива и кто на него указывает.
        private void Refs(ulong target, int max, StringBuilder sb)
        {
            var hits = new List<ulong>();
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                ulong* q = (ulong*)buf;
                int n = len / 8;
                for (int i = 0; i < n; i++)
                    if (q[i] == target)
                    {
                        ulong at = baseAddr + (ulong)(i * 8);
                        if (!hits.Contains(at)) hits.Add(at);
                        if (hits.Count >= max) return false;
                    }
                return true;
            }, overlap: 8);

            var arrays = new List<(ulong at, ulong start, ulong end, string owner)>();
            foreach (var at in hits)
            {
                var owner = _mem.FindOwner(at, 0x2000);
                if (owner.cls != null) { arrays.Add((at, 0, 0, $"поле {owner.cls} @0x{owner.obj:X}+0x{owner.offset:X}")); continue; }
                // массив: соседние qword тоже указывают на объекты (шаг 8) — ищем границы
                ulong start = at, end = at + 8;
                for (int k = 0; k < 20000 && MemoryScanner.ReadQword(start - 8, out var pv) && IsObj(pv); k++) start -= 8;
                for (int k = 0; k < 20000 && MemoryScanner.ReadQword(end, out var nv) && IsObj(nv); k++) end += 8;
                arrays.Add((at, start, end, null));
            }

            // один проход по памяти: кто указывает на начало каждого массива
            var starts = new HashSet<ulong>(arrays.Where(a => a.owner == null).Select(a => a.start));
            var who = new Dictionary<ulong, List<ulong>>();
            if (starts.Count > 0)
                _mem.ForEachHeapChunk((baseAddr, buf, len) =>
                {
                    ulong* q = (ulong*)buf;
                    int n = len / 8;
                    for (int i = 0; i < n; i++)
                        if (starts.Contains(q[i]))
                        {
                            if (!who.TryGetValue(q[i], out var l)) who[q[i]] = l = new List<ulong>();
                            ulong at = baseAddr + (ulong)(i * 8);
                            if (l.Count < 4 && !l.Contains(at)) l.Add(at);
                        }
                    return true;
                }, overlap: 8);

            sb.AppendLine($"Ссылок на 0x{target:X}: {hits.Count}{(hits.Count >= max ? "+" : "")}");
            foreach (var a in arrays)
            {
                if (a.owner != null) { sb.AppendLine($"  0x{a.at:X}  {a.owner}"); continue; }
                int count = (int)((a.end - a.start) / 8), idx = (int)((a.at - a.start) / 8);
                var cls = MemoryScanner.ReadQword(a.start, out var f) && MemoryScanner.ReadQword(f, out var vt) && _mem.FindVtable(vt) is int c && c >= 0 ? _mem.ClassNames[c] : "?";
                sb.Append($"  0x{a.at:X}  массив 0x{a.start:X} [{idx}/{count}] из {cls}");
                if (who.TryGetValue(a.start, out var refs))
                    foreach (var r in refs)
                    {
                        var o = _mem.FindOwner(r, 0x4000);
                        bool vec = MemoryScanner.ReadQword(r + 8, out var e) && e == a.end;
                        sb.Append(o.cls != null ? $" ← {o.cls}+0x{o.offset:X}{(vec ? " (vector)" : "")}" : $" ← 0x{r:X}{(vec ? " (vector)" : "")}");
                    }
                else sb.Append(" ← (нет ссылок на начало)");
                sb.AppendLine();
            }
        }

        private void FindVal(List<string> t, StringBuilder sb)
        {
            ulong value = Num(t[1]);
            int size = Int(t, 2, 4);
            string cls = t.Count > 3 && !t[3].All(char.IsDigit) ? t[3] : null;
            int max = Int(t, cls != null ? 4 : 3, 30);
            int clsIdx = cls != null ? _mem.ClassIndexOf(cls) : -1;
            if (cls != null && clsIdx < 0) { sb.AppendLine("Нет такого класса: " + cls); return; }

            // С фильтром по классу: заранее собираем адреса всех объектов класса и проверяем попадание
            // бинарным поиском (объект считаем не длиннее 0x1000 байт).
            ulong[] inst = clsIdx >= 0 ? Instances(cls, 3_000_000).OrderBy(x => x).ToArray() : null;
            var hits = new List<(ulong addr, string owner)>();
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                byte* p = (byte*)buf;
                for (int i = 0; i + size <= len; i += size)
                {
                    ulong v = size switch
                    {
                        1 => p[i],
                        2 => *(ushort*)(p + i),
                        4 => *(uint*)(p + i),
                        _ => *(ulong*)(p + i)
                    };
                    if (v != value) continue;
                    ulong a = baseAddr + (ulong)i;
                    if (inst != null)
                    {
                        int k = Array.BinarySearch(inst, a);
                        if (k < 0) k = ~k - 1;
                        if (k < 0 || a - inst[k] >= 0x1000) continue;
                        if (hits.Any(h => h.addr == a)) continue;
                        hits.Add((a, $"{cls} @0x{inst[k]:X}+0x{a - inst[k]:X}"));
                    }
                    else
                    {
                        if (hits.Any(h => h.addr == a)) continue;
                        var o = _mem.FindOwner(a, 0x1000);
                        hits.Add((a, o.cls != null ? $"{o.cls} @0x{o.obj:X}+0x{o.offset:X}" : "?"));
                    }
                    if (hits.Count >= max) return false;
                }
                return true;
            }, overlap: 8);
            sb.AppendLine($"Найдено: {hits.Count}{(hits.Count >= max ? "+" : "")}");
            foreach (var h in hits) sb.AppendLine($"  0x{h.addr:X}  {h.owner}");
        }

        private List<ulong> Instances(string cls, int max)
        {
            int idx = _mem.ClassIndexOf(cls);
            var list = new List<ulong>();
            var seen = new HashSet<ulong>();
            if (idx < 0) return list;
            _mem.ForEachHeapChunk((baseAddr, buf, len) =>
            {
                ulong* q = (ulong*)buf;
                int n = len / 8;
                for (int i = 0; i < n; i++)
                {
                    if (_mem.FindVtable(q[i]) != idx) continue;
                    ulong a = baseAddr + (ulong)(i * 8);
                    if (seen.Add(a)) list.Add(a);
                    if (list.Count >= max) return false;
                }
                return true;
            }, overlap: 8);
            return list;
        }

        private void Inst(string cls, int max, StringBuilder sb)
        {
            if (_mem.ClassIndexOf(cls) < 0) { sb.AppendLine("Нет такого класса: " + cls); return; }
            var list = Instances(cls, max);
            sb.AppendLine($"{cls}: {list.Count}");
            foreach (var a in list) sb.AppendLine($"  0x{a:X}");
        }

        private ulong FindPlayer(string q, StringBuilder sb)
        {
            var res = Players.Search(q, 5, false);
            if (res.Players.Count == 0) { sb.AppendLine("Игрок не найден: " + q); return 0; }
            if (res.Players.Count > 1)
                sb.AppendLine("Найдено несколько, беру первого: " + string.Join("; ", res.Players.Select(p => $"{p.Name} ({p.Club})")));
            return ulong.Parse(res.Players[0].Id, NumberStyles.HexNumber);
        }

        private void StaffCmd(string q, StringBuilder sb)
        {
            var res = Players.Search(q, 10, false, "staff");
            sb.AppendLine($"Найдено персонала: {res.Total} (в базе персонала: {Players.StaffIndexed})");
            foreach (var p in res.Players)
            {
                ulong a = ulong.Parse(p.Id, NumberStyles.HexNumber);
                var attrs = MemoryScanner.ReadBytes(a + Layout.StaffHiddenStart, 0x34);
                var d = Players.Get(p.Id);
                sb.AppendLine($"  0x{p.Id}  {p.Name} | {p.Club} | род. {p.BirthDate} | CA {p.Ca} PA {p.Pa} | реп {d?.RepCurrent}/{d?.RepHome}/{d?.RepWorld} | з/п {d?.WageWeekly} до {d?.ContractEnd}");
                sb.AppendLine("    скрытые 1–20: " + (attrs == null ? "?" : string.Join(" ", attrs.Take(Layout.StaffAttributeCount))));
                sb.AppendLine("    атрибуты 1–100: " + (attrs == null ? "?" : string.Join(" ", attrs.Skip(Layout.StaffAttributeCount))));
            }
        }

        // Сопоставление атрибутов персонала: раунд k выставляет байт i = 100, если бит k индекса i равен 1, иначе 5.
        // Оригинал сохраняется в research/staff_backup_<адрес>.bin при первом вызове.
        private void StaffPattern(List<string> t, StringBuilder sb)
        {
            if (t.Count < 3) { sb.AppendLine("staffpattern АДРЕС РАУНД(0–4)"); return; }
            ulong a = Num(t[1]);
            int k = Int(t, 2, 0);
            if (!Players.IsStaff(a)) { sb.AppendLine("Это не блок персонала (NON_PLAYING_DATA)."); return; }
            var orig = MemoryScanner.ReadBytes(a + Layout.StaffAttributesStart, Layout.StaffAttributeCount);
            if (orig == null) { sb.AppendLine("Не удалось прочитать."); return; }
            var bak = Path.Combine(_out, $"staff_backup2_{a:X}.bin");
            if (!File.Exists(bak)) File.WriteAllBytes(bak, orig);
            var data = (byte[])orig.Clone();
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)(((i >> k) & 1) == 1 ? 100 : 5);
            bool ok = MemoryScanner.WriteBytes(a + Layout.StaffAttributesStart, data);
            sb.AppendLine($"Раунд {k}: {(ok ? "записано" : "ОШИБКА записи")}: {string.Join(" ", data)}");
        }

        private void StaffRestore(List<string> t, StringBuilder sb)
        {
            if (t.Count < 2) { sb.AppendLine("staffrestore АДРЕС"); return; }
            ulong a = Num(t[1]);
            if (!Players.IsStaff(a)) { sb.AppendLine("Это не блок персонала (NON_PLAYING_DATA)."); return; }
            var bak = Path.Combine(_out, $"staff_backup2_{a:X}.bin");
            if (!File.Exists(bak)) { sb.AppendLine("Нет сохранённого оригинала."); return; }
            var data = File.ReadAllBytes(bak);
            bool ok = MemoryScanner.WriteBytes(a + Layout.StaffAttributesStart, data);
            if (ok) File.Delete(bak);
            sb.AppendLine((ok ? "Восстановлено: " : "ОШИБКА записи: ") + string.Join(" ", data));
        }

        private void PlayerCmd(string q, StringBuilder sb)
        {
            var res = Players.Search(q, 10, false);
            sb.AppendLine($"Найдено: {res.Total}");
            foreach (var p in res.Players)
            {
                ulong a = ulong.Parse(p.Id, NumberStyles.HexNumber);
                var pos = MemoryScanner.ReadBytes(a + Layout.PlayingData + Layout.Positions, 15);
                sb.AppendLine($"  0x{p.Id}  {p.Name} | {p.Club} | CA {p.Ca} PA {p.Pa} | позиции: {(pos == null ? "?" : string.Join(" ", pos))}");
            }
        }

        private void Snap(List<string> t, StringBuilder sb)
        {
            int len = 0x400;
            var words = t.Skip(1).ToList();
            if (words.Count > 1 && words[^1].StartsWith("0x")) { len = (int)Num(words[^1]); words.RemoveAt(words.Count - 1); }
            var q = string.Join(" ", words);
            ulong a = FindPlayer(q, sb);
            if (a == 0) return;
            var data = MemoryScanner.ReadBytes(a, len);
            ulong c = PlayerReader.Ptr(a + Layout.ContractPtr);
            var cdata = c != 0 ? MemoryScanner.ReadBytes(c, 0xC8) : null;
            _snaps[PlayerReader.Normalize(q)] = (a, data, c, cdata);
            sb.AppendLine($"Запомнил 0x{a:X} ({len} байт) и контракт 0x{c:X}. Продвиньте игру (день/матч) и выполните diff {q}");
        }

        private void Diff(string q, StringBuilder sb)
        {
            if (!_snaps.TryGetValue(PlayerReader.Normalize(q), out var s)) { sb.AppendLine("Сначала snap " + q); return; }
            void Cmp(string title, ulong addr, byte[] before)
            {
                if (before == null) return;
                var now = MemoryScanner.ReadBytes(addr, before.Length);
                if (now == null) { sb.AppendLine(title + ": не читается"); return; }
                int n = 0;
                for (int i = 0; i < before.Length; i++)
                {
                    if (before[i] == now[i]) continue;
                    n++;
                    int al = i & ~1;
                    string w = al + 2 <= before.Length
                        ? $"  u16@+{al:X}: {BitConverter.ToUInt16(before, al)} → {BitConverter.ToUInt16(now, al)}" : "";
                    int a4 = i & ~3;
                    string d = a4 + 4 <= before.Length
                        ? $"  u32@+{a4:X}: {BitConverter.ToUInt32(before, a4)} → {BitConverter.ToUInt32(now, a4)}" : "";
                    sb.AppendLine($"  {title} +{i:X3}: {before[i],3} → {now[i],3}{w}{d}");
                }
                sb.AppendLine($"{title}: изменилось байт {n}");
            }
            Cmp("игрок", s.addr, s.data);
            Cmp("контракт", s.contract, s.cdata);
        }

        private readonly Dictionary<string, List<(string label, ulong addr, byte[] data)>> _deep =
            new Dictionary<string, List<(string, ulong, byte[])>>();

        private void SnapDeep(string q, StringBuilder sb)
        {
            ulong p = FindPlayer(q, sb);
            if (p == 0) return;
            var list = new List<(string, ulong, byte[])>();
            var seen = new HashSet<ulong>();
            var self = MemoryScanner.ReadBytes(p, 0x3C8);
            if (self == null) { sb.AppendLine("Не читается"); return; }
            list.Add(("игрок", p, self));
            seen.Add(p);

            bool IsHeap(ulong v) => v >= 0x10000000000 && v <= 0x7FFF_FFFF_FFFF
                                    && !(v >= _mem.ModuleBase && v < _mem.ModuleBase + _mem.ModuleSize);

            // Уровень 1: всё, на что ссылается игрок; уровень 2: всё, на что ссылаются они (кроме больших общих объектов).
            var level1 = new List<(string label, ulong addr, byte[] data)>();
            for (int off = 0; off + 8 <= self.Length; off += 8)
            {
                ulong v = BitConverter.ToUInt64(self, off);
                if (!IsHeap(v) || (v >= p && v < p + 0x3C8) || !seen.Add(v)) continue;
                var d = MemoryScanner.ReadBytes(v, 0x300) ?? MemoryScanner.ReadBytes(v, 0x80);
                if (d == null) continue;
                MemoryScanner.ReadQword(v, out var vt);
                int c = _mem.FindVtable(vt);
                if (c >= 0 && (_mem.ClassNames[c].Contains("TEAM") || _mem.ClassNames[c].Contains("CLUB") || _mem.ClassNames[c].Contains("NATION")))
                    continue; // общие для многих игроков — шум
                var lbl = $"[+{off:X3}] {(c >= 0 ? _mem.ClassNames[c] : "данные")}";
                list.Add((lbl, v, d));
                level1.Add((lbl, v, d));
            }
            foreach (var (lbl, v, d) in level1)
            {
                for (int off = 0; off + 8 <= Math.Min(d.Length, 0x200); off += 8)
                {
                    ulong w = BitConverter.ToUInt64(d, off);
                    if (!IsHeap(w) || !seen.Add(w)) continue;
                    var d2 = MemoryScanner.ReadBytes(w, 0x100) ?? MemoryScanner.ReadBytes(w, 0x40);
                    if (d2 == null) continue;
                    list.Add(($"{lbl} → [+{off:X3}]", w, d2));
                    if (list.Count > 600) break;
                }
            }
            _deep[PlayerReader.Normalize(q)] = list;
            sb.AppendLine($"Глубокий снимок (2 уровня) 0x{p:X}: объектов {list.Count}. Измените что-то в игре и выполните diffdeep {q}");
        }

        private void DiffDeep(string q, StringBuilder sb)
        {
            if (!_deep.TryGetValue(PlayerReader.Normalize(q), out var list)) { sb.AppendLine("Сначала snapdeep " + q); return; }
            foreach (var (label, addr, before) in list)
            {
                var now = MemoryScanner.ReadBytes(addr, before.Length);
                if (now == null) { sb.AppendLine($"{label} 0x{addr:X}: не читается"); continue; }
                var lines = new List<string>();
                for (int i = 0; i < before.Length; i++)
                {
                    if (before[i] == now[i]) continue;
                    int al = i & ~1, a4 = i & ~3;
                    lines.Add($"    +{i:X3}: {before[i],3} → {now[i],3}" +
                              (al + 2 <= before.Length ? $"  u16 {BitConverter.ToUInt16(before, al)} → {BitConverter.ToUInt16(now, al)}" : "") +
                              (a4 + 4 <= before.Length ? $"  i32 {BitConverter.ToInt32(before, a4)} → {BitConverter.ToInt32(now, a4)}" : ""));
                }
                if (lines.Count == 0) continue;
                sb.AppendLine($"{label} 0x{addr:X}: изменилось байт {lines.Count}");
                foreach (var l in lines.Take(60)) sb.AppendLine(l);
                if (lines.Count > 60) sb.AppendLine("    …");
            }
        }

        private void ScanFields(List<string> t, StringBuilder sb)
        {
            var cls = t[1];
            int len = (int)Num(t[2]);
            int size = Int(t, 3, 2);
            int n = Int(t, 4, 3000);
            var inst = Instances(cls, n);
            if (inst.Count == 0) { sb.AppendLine("Нет объектов " + cls); return; }
            var rows = new List<byte[]>();
            foreach (var a in inst) { var d = MemoryScanner.ReadBytes(a, len); if (d != null) rows.Add(d); }
            sb.AppendLine($"{cls}: объектов {rows.Count}, поле по {size} байт. смещение: мин / макс / среднее / различных / доля нулей");
            for (int off = 0; off + size <= len; off += size)
            {
                var vals = rows.Select(r => size == 1 ? r[off] : size == 2 ? BitConverter.ToUInt16(r, off) : (long)BitConverter.ToUInt32(r, off)).ToList();
                long min = vals.Min(), max = vals.Max();
                double avg = vals.Average();
                int distinct = vals.Distinct().Count();
                double zeros = vals.Count(v => v == 0) / (double)vals.Count;
                if (distinct <= 1) continue;
                sb.AppendLine($"  +{off:X3}: {min} / {max} / {avg:0.#} / {distinct} / {zeros:P0}");
            }
        }

        private void Field(List<string> t, StringBuilder sb)
        {
            var cls = t[1];
            int off = (int)Num(t[2]);
            int size = Int(t, 3, 4);
            int max = Int(t, 4, 20);
            if (_mem.ClassIndexOf(cls) < 0) { sb.AppendLine("Нет такого класса: " + cls); return; }
            foreach (var a in Instances(cls, max))
            {
                var d = MemoryScanner.ReadBytes(a + (ulong)off, Math.Max(size, 1));
                if (d == null) { sb.AppendLine($"  0x{a:X}: ?"); continue; }
                string v = size switch
                {
                    1 => d[0].ToString(),
                    2 => BitConverter.ToUInt16(d, 0).ToString(),
                    4 => BitConverter.ToUInt32(d, 0).ToString(),
                    8 => $"0x{BitConverter.ToUInt64(d, 0):X}  {Describe(BitConverter.ToUInt64(d, 0))}",
                    _ => BitConverter.ToString(d).Replace("-", " ")
                };
                sb.AppendLine($"  0x{a:X} +0x{off:X}: {v}");
            }
        }
    }
}
