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
  findval ЧИСЛО РАЗМЕР [КЛАСС] [МАКС] — найти число (1/2/4/8 байт), можно только внутри объектов класса
  inst КЛАСС [МАКС]           — адреса объектов класса
  classes ФИЛЬТР              — классы движка, в имени которых есть фильтр
  field КЛАСС СМЕЩЕНИЕ РАЗМЕР [МАКС] — значения поля у первых объектов класса";

        private readonly MemoryScanner _mem;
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
                case "inst": Inst(t[1], Int(t, 2, 10), sb); break;
                case "classes":
                    var f = t.Count > 1 ? t[1] : "";
                    foreach (var n in _mem.ClassNames.Where(n => n.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(n => n).Take(500))
                        sb.AppendLine("  " + n);
                    break;
                case "field": Field(t, sb); break;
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
