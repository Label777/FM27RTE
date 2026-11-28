using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Этап 2а. Только чтение памяти движка (game_plugin.dll), как это делает FMRTE.
    /// 1) RTTI: находим C++-классы движка и адреса их vtable.
    /// 2) Сканируем память процесса: считаем объекты каждого класса по указателю на vtable.
    /// 3) Ищем атрибуты конкретного игрока (окно памяти, где лежат все введённые значения)
    ///    и/или его имя; определяем, какому объекту это принадлежит и на каком смещении.
    /// Память читается через ReadProcessMemory: если страницу освободили, получаем ошибку, а не падение игры.
    /// Все рабочие буферы — в собственной нативной памяти, которую сканер пропускает,
    /// чтобы не находить копии собственных данных.
    /// </summary>
    internal unsafe class MemoryScanner : IDisposable
    {
        private const string EngineModuleName = "game_plugin.dll";
        private const int Chunk = 4 * 1024 * 1024;
        private const int Window = 96;
        private const int MaxValueHits = 40;
        private const int MaxNameHits = 40;

        private readonly ManualLogSource _log;
        private readonly string _out;
        private int _running;

        public bool IsRunning => Volatile.Read(ref _running) == 1;
        public bool Done { get; private set; }
        public string Message { get; private set; } = "";

        public MemoryScanner(ManualLogSource log, string outFolder)
        {
            _log = log;
            _out = outFolder;
        }

        public bool RunInBackground(string values, string name)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
            Message = "Идёт поиск в памяти…";
            Task.Run(() =>
            {
                try { Run(values ?? "", name ?? ""); }
                catch (Exception ex)
                {
                    Message = "Поиск в памяти упал: " + ex.Message;
                    _log.LogError("[FM27 RTE] " + Message + "\n" + ex);
                    try { File.WriteAllText(Path.Combine(_out, "mem_error.txt"), ex.ToString()); } catch { }
                }
                finally { Volatile.Write(ref _running, 0); }
            });
            return true;
        }

        // ---------------- WinAPI ----------------

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, IntPtr buffer, IntPtr size, out IntPtr read);
        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualQuery(IntPtr address, out MEMORY_BASIC_INFORMATION info, IntPtr length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr address, IntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFree(IntPtr address, IntPtr size, uint type);

        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000;
        private const uint MEM_PRIVATE = 0x20000;
        private const uint PAGE_READWRITE = 0x04;

        private static readonly IntPtr Self = GetCurrentProcess();

        private static IntPtr Alloc(long size)
        {
            var p = VirtualAlloc(IntPtr.Zero, (IntPtr)size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (p == IntPtr.Zero) throw new OutOfMemoryException($"VirtualAlloc {size:N0} байт: ошибка {Marshal.GetLastWin32Error()}");
            return p;
        }

        private static void Free(IntPtr p) { if (p != IntPtr.Zero) VirtualFree(p, IntPtr.Zero, MEM_RELEASE); }

        /// <summary>Пользовательская часть адресного пространства x64 Windows.</summary>
        internal static bool IsUserAddress(ulong a) => a >= 0x10000 && a < 0x7FFF_FFFF_0000;

        private static bool Read(ulong address, IntPtr dst, int size, out int read)
        {
            read = 0;
            if (size <= 0 || !IsUserAddress(address) || !IsUserAddress(address + (ulong)size - 1)) return false;
            bool ok = ReadProcessMemory(Self, (IntPtr)(long)address, dst, (IntPtr)size, out var r);
            // Без проверяемого приведения (int)IntPtr: при сбое Windows может вернуть мусор в счётчике.
            long n = r.ToInt64();
            read = n < 0 || n > size ? (ok ? size : 0) : (int)n;
            return ok || read > 0;
        }

        internal static byte[] ReadBytes(ulong address, int size)
        {
            var buf = new byte[size];
            fixed (byte* p = buf)
                if (!Read(address, (IntPtr)p, size, out var n) || n < size) return null;
            return buf;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr baseAddress, byte[] buffer, IntPtr size, out IntPtr written);

        /// <summary>Запись в память игры. WriteProcessMemory не роняет игру при неверном адресе — просто вернёт false.</summary>
        internal static bool WriteBytes(ulong address, byte[] data)
        {
            if (data.Length == 0 || !IsUserAddress(address) || !IsUserAddress(address + (ulong)data.Length - 1)) return false;
            return WriteProcessMemory(Self, (IntPtr)(long)address, data, (IntPtr)data.Length, out var w) && (long)w == data.Length;
        }

        internal static bool ReadQword(ulong address, out ulong value)
        {
            ulong v = 0;
            if (!IsUserAddress(address) || !IsUserAddress(address + 7)) { value = 0; return false; }
            bool ok = ReadProcessMemory(Self, (IntPtr)(long)address, (IntPtr)(&v), (IntPtr)8, out var r) && (long)r == 8;
            value = v;
            return ok;
        }

        private static bool IsReadable(uint protect) =>
            (protect & 0x100) == 0 && (protect & 0x01) == 0 && (protect & (0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80)) != 0;

        // ---------------- состояние одного прогона ----------------

        private ulong _modBase, _modSize;
        private readonly List<string> _classNames = new List<string>();
        // Отсортированные vtable и индексы классов — в нативной памяти (не в куче .NET).
        private IntPtr _vtBlock, _vtClassBlock;
        private int _vtCount;
        private ulong _vtMin = ulong.MaxValue, _vtMax;
        private readonly HashSet<long> _ownBlocks = new HashSet<long>();

        private void Run(string valuesText, string name)
        {
            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(_out);
            var report = new StringBuilder();
            report.AppendLine("# FM27 RTE — исследование памяти движка (только чтение)");
            report.AppendLine();

            Message = "Читаю RTTI движка…";
            EnsureRtti();
            report.AppendLine($"- Модуль: {EngineModuleName}, base 0x{_modBase:X}, размер 0x{_modSize:X}");

            var values = ParseValues(valuesText);
            report.AppendLine($"- Атрибуты для поиска: {(values.Count > 0 ? string.Join(" ", values) : "не заданы")}");
            report.AppendLine($"- Имя для поиска: {(string.IsNullOrWhiteSpace(name) ? "не задано" : name)}");

            {
                report.AppendLine($"- RTTI: классов {_classNames.Count}, vtable {_vtCount} ({sw.Elapsed.TotalSeconds:0.0} с)");

                Message = "Сканирую память игры…";
                var scan = ScanHeap(values, name);
                report.AppendLine($"- Просканировано: {scan.bytes / (1024 * 1024):N0} МБ в {scan.regions:N0} регионах ({sw.Elapsed.TotalSeconds:0.0} с)");
                report.AppendLine();

                WriteClassList(scan.counts);
                report.Append(BuildInstancesSection(scan.counts, scan.samples));
                Message = "Ищу игрока по атрибутам…";
                report.Append(BuildPlayerMatchSection(values));
                report.Append(BuildValueSection(values, scan.rawHits, scan.x5Hits));
                report.Append(BuildNameSection(name, scan.nameHits));
            }

            report.AppendLine();
            report.AppendLine($"Готово за {sw.Elapsed.TotalSeconds:0.0} с.");
            File.WriteAllText(Path.Combine(_out, "mem_report.md"), report.ToString());
            Done = true;
            Message = $"Поиск в памяти готов за {sw.Elapsed.TotalSeconds:0} с.";
            _log.LogInfo("[FM27 RTE] " + Message);
        }

        private static List<int> ParseValues(string text) =>
            text.Split(new[] { ' ', ',', ';', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var v) ? v : -1)
                .Where(v => v >= 1 && v <= 20)
                .ToList();

        // ---------------- RTTI ----------------

        private readonly object _rttiLock = new object();

        /// <summary>Разбирает RTTI один раз и держит таблицу vtable до конца сессии игры (её используют поиск и консоль).</summary>
        internal void EnsureRtti()
        {
            lock (_rttiLock)
            {
                if (_vtBlock != IntPtr.Zero) return;
                var mod = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                    .FirstOrDefault(m => string.Equals(m.ModuleName, EngineModuleName, StringComparison.OrdinalIgnoreCase));
                if (mod == null) throw new InvalidOperationException("Модуль движка " + EngineModuleName + " не найден в процессе.");
                _modBase = (ulong)mod.BaseAddress.ToInt64();
                _modSize = (ulong)mod.ModuleMemorySize;
                ParseRtti();
            }
        }

        public void Dispose()
        {
            lock (_rttiLock)
            {
                Free(_vtBlock); Free(_vtClassBlock);
                _vtBlock = _vtClassBlock = IntPtr.Zero;
                _vtCount = 0;
            }
        }

        internal ulong ModuleBase => _modBase;
        internal ulong ModuleSize => _modSize;
        internal IReadOnlyList<string> ClassNames => _classNames;
        internal int ClassIndexOf(string name) => _classIndex.TryGetValue(name, out var i) ? i : -1;

        /// <summary>
        /// Обходит всю читаемую приватную память процесса кусками (с перекрытием overlap байт),
        /// пропуская собственные буферы. visitor(адрес куска, указатель, длина) → false, чтобы остановиться.
        /// </summary>
        internal long ForEachHeapChunk(Func<ulong, IntPtr, int, bool> visitor, int overlap = Window)
        {
            var buf = Alloc(Chunk);
            _ownBlocks.Add(buf.ToInt64());
            long total = 0;
            try
            {
                ulong addr = 0x10000;
                const ulong maxAddr = 0x7FFF_FFFF_0000;
                while (addr < maxAddr)
                {
                    if (VirtualQuery((IntPtr)(long)addr, out var mbi, (IntPtr)sizeof(MEMORY_BASIC_INFORMATION)) == IntPtr.Zero) break;
                    ulong rBase = (ulong)mbi.BaseAddress.ToInt64();
                    ulong rSize = (ulong)mbi.RegionSize.ToInt64();
                    ulong next = rBase + rSize;
                    if (next <= addr) break;
                    addr = next;
                    if (mbi.State != MEM_COMMIT || mbi.Type != MEM_PRIVATE || !IsReadable(mbi.Protect)) continue;
                    if (_ownBlocks.Contains(mbi.AllocationBase.ToInt64())) continue;
                    for (ulong off = 0; off < rSize; off += (ulong)(Chunk - overlap))
                    {
                        int want = (int)Math.Min((ulong)Chunk, rSize - off);
                        if (!Read(rBase + off, buf, want, out int got) || got < 16) break;
                        total += got;
                        if (!visitor(rBase + off, buf, got)) return total;
                        if (got < want) break;
                    }
                }
            }
            finally
            {
                Free(buf);
                _ownBlocks.Remove(buf.ToInt64());
            }
            return total;
        }

        private (int types, int cols) ParseRtti()
        {
            // Копия образа модуля в собственный нативный блок.
            var img = Alloc((long)_modSize);
            _ownBlocks.Add(img.ToInt64());
            try
            {
                byte* b = (byte*)img;
                for (ulong off = 0; off < _modSize; off += Chunk)
                {
                    int len = (int)Math.Min((ulong)Chunk, _modSize - off);
                    Read(_modBase + off, img + (int)off, len, out _); // нечитаемые страницы останутся нулями
                }
                long n = (long)_modSize;

                // 1) TypeDescriptor: ".?AV<имя>@@" / ".?AU…", сам дескриптор начинается на 16 байт раньше имени.
                var tdRvaToClass = new Dictionary<uint, int>();
                for (long i = 16; i < n - 8; i++)
                {
                    if (b[i] != '.' || b[i + 1] != '?' || b[i + 2] != 'A' || (b[i + 3] != 'V' && b[i + 3] != 'U')) continue;
                    long end = i + 4;
                    while (end < n && end - i < 512 && b[end] != 0) end++;
                    if (end >= n || b[end] != 0) continue;
                    var raw = Encoding.ASCII.GetString(b + i, (int)(end - i));
                    if (!raw.EndsWith("@@")) continue;
                    tdRvaToClass[(uint)(i - 16)] = AddClass(Demangle(raw));
                    i = end;
                }

                // 2) CompleteObjectLocator (x64): signature=1, offset, cdOffset, pTypeDescriptor(RVA), pClassDescriptor(RVA), pSelf(RVA).
                var colToClass = new Dictionary<ulong, int>();
                for (long i = 0; i + 24 <= n; i += 4)
                {
                    uint* d = (uint*)(b + i);
                    if (d[0] != 1 || d[1] != 0) continue;           // только основная vtable (offset 0)
                    if (d[5] != (uint)i) continue;                   // pSelf указывает сам на себя
                    if (!tdRvaToClass.TryGetValue(d[3], out var cls)) continue;
                    colToClass[_modBase + (ulong)i] = cls;
                }

                // 3) vtable: перед ней лежит указатель на COL. Сразу пишем в нативный блок —
                //    в куче .NET адресов vtable быть не должно, иначе сканер найдёт их копии.
                const int Capacity = 2_000_000;
                _vtBlock = Alloc(Capacity * 8L);
                _vtClassBlock = Alloc(Capacity * 4L);
                _ownBlocks.Add(_vtBlock.ToInt64());
                _ownBlocks.Add(_vtClassBlock.ToInt64());
                ulong* vtp = (ulong*)_vtBlock;
                int* clp = (int*)_vtClassBlock;
                _vtCount = 0;
                for (long i = 0; i + 16 <= n && _vtCount < Capacity; i += 8)
                {
                    ulong q = *(ulong*)(b + i);
                    if (q < _modBase || q >= _modBase + _modSize) continue;
                    if (!colToClass.TryGetValue(q, out var cls)) continue;
                    vtp[_vtCount] = _modBase + (ulong)i + 8;
                    clp[_vtCount] = cls;
                    _vtCount++;
                }
                // Сортировка на месте, без выделений в управляемой куче.
                new Span<ulong>(vtp, _vtCount).Sort(new Span<int>(clp, _vtCount));
                if (_vtCount > 0) { _vtMin = vtp[0]; _vtMax = vtp[_vtCount - 1]; }
                return (tdRvaToClass.Count, colToClass.Count);
            }
            finally
            {
                Free(img);
                _ownBlocks.Remove(img.ToInt64());
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private readonly Dictionary<string, int> _classIndex = new Dictionary<string, int>();

        private int AddClass(string name)
        {
            if (_classIndex.TryGetValue(name, out var i)) return i;
            i = _classNames.Count;
            _classNames.Add(name);
            _classIndex[name] = i;
            return i;
        }

        internal static string Demangle(string raw)
        {
            // ".?AVPLAYER@@" → "PLAYER"; ".?AVFOO@BAR@@" → "BAR::FOO"
            var s = raw.Substring(4, raw.Length - 6);
            var parts = s.Split('@').Where(p => p.Length > 0).Reverse();
            return string.Join("::", parts);
        }

        internal int FindVtable(ulong q)
        {
            if (q < _vtMin || q > _vtMax) return -1;
            ulong* vtp = (ulong*)_vtBlock;
            int lo = 0, hi = _vtCount - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                ulong v = vtp[mid];
                if (v == q) return ((int*)_vtClassBlock)[mid];
                if (v < q) lo = mid + 1; else hi = mid - 1;
            }
            return -1;
        }

        // ---------------- сканирование памяти ----------------

        internal class ValueHit
        {
            public ulong Address;
            public int Span;
        }

        /// <summary>Адреса всех объектов db::PLAYING_DATA (игровые данные игрока: позиции и атрибуты 1–100).</summary>
        private readonly List<ulong> _playingData = new List<ulong>();
        private int _playingIdx = -1;

        private (long bytes, int regions, int[] counts, List<ulong>[] samples, List<ValueHit> rawHits, List<ValueHit> x5Hits, List<ulong> nameHits)
            ScanHeap(List<int> values, string name)
        {
            _playingIdx = _classIndex.TryGetValue("db::PLAYING_DATA", out var pdi) ? pdi : -1;
            _playingData.Clear();
            int classes = _classNames.Count;
            var counts = new int[classes];
            var samples = new List<ulong>[classes];
            var rawHits = new List<ValueHit>();
            var x5Hits = new List<ValueHit>();
            var nameHits = new List<ulong>();

            // Цели поиска атрибутов: мультимножество значений (как есть и ×5 — FM часто хранит 1–20 как 1–100).
            var needRaw = new int[256];
            var needX5 = new int[256];
            foreach (var v in values) { needRaw[v]++; needX5[v * 5]++; }
            int distinctRaw = needRaw.Count(c => c > 0), distinctX5 = needX5.Count(c => c > 0);
            bool searchValues = values.Count >= 4;

            var patterns = new List<byte[]>();
            if (!string.IsNullOrWhiteSpace(name))
            {
                patterns.Add(Encoding.UTF8.GetBytes(name.Trim()));
                patterns.Add(Encoding.Unicode.GetBytes(name.Trim()));
            }

            var buf = Alloc(Chunk);
            _ownBlocks.Add(buf.ToInt64());
            long total = 0;
            int regions = 0;
            try
            {
                ulong addr = 0x10000;
                const ulong maxAddr = 0x7FFF_FFFF_0000;
                var hist = stackalloc int[256];
                var hist5 = stackalloc int[256];
                while (addr < maxAddr)
                {
                    if (VirtualQuery((IntPtr)(long)addr, out var mbi, (IntPtr)sizeof(MEMORY_BASIC_INFORMATION)) == IntPtr.Zero) break;
                    ulong rBase = (ulong)mbi.BaseAddress.ToInt64();
                    ulong rSize = (ulong)mbi.RegionSize.ToInt64();
                    ulong next = rBase + rSize;
                    if (next <= addr) break;
                    addr = next;

                    if (mbi.State != MEM_COMMIT || mbi.Type != MEM_PRIVATE || !IsReadable(mbi.Protect)) continue;
                    if (_ownBlocks.Contains(mbi.AllocationBase.ToInt64())) continue;
                    regions++;

                    for (ulong off = 0; off < rSize; off += (ulong)(Chunk - Window))
                    {
                        int want = (int)Math.Min((ulong)Chunk, rSize - off);
                        if (!Read(rBase + off, buf, want, out int got) || got < 16) break;
                        total += got;
                        byte* p = (byte*)buf;
                        ulong chunkAddr = rBase + off;

                        // 1) объекты по указателю на vtable
                        int qn = got / 8;
                        ulong* qp = (ulong*)p;
                        for (int i = 0; i < qn; i++)
                        {
                            ulong q = qp[i];
                            if (q < _vtMin || q > _vtMax) continue;
                            int cls = FindVtable(q);
                            if (cls < 0) continue;
                            // перекрытие чанков: не считаем повторно хвост предыдущего
                            if (off > 0 && i * 8 < Window) continue;
                            counts[cls]++;
                            if (cls == _playingIdx && _playingData.Count < 400_000) _playingData.Add(chunkAddr + (ulong)(i * 8));
                            var s = samples[cls] ??= new List<ulong>(4);
                            if (s.Count < 4) s.Add(chunkAddr + (ulong)(i * 8));
                        }

                        // 2) окно с атрибутами
                        if (searchValues && (rawHits.Count < MaxValueHits || x5Hits.Count < MaxValueHits))
                        {
                            ScanWindows(p, got, chunkAddr, needRaw, distinctRaw, hist, rawHits);
                            ScanWindows(p, got, chunkAddr, needX5, distinctX5, hist5, x5Hits);
                        }

                        // 3) имя
                        if (patterns.Count > 0 && nameHits.Count < MaxNameHits)
                        {
                            var span = new ReadOnlySpan<byte>(p, got);
                            foreach (var pat in patterns)
                            {
                                int start = 0;
                                while (start < got && nameHits.Count < MaxNameHits)
                                {
                                    int idx = span.Slice(start).IndexOf(pat);
                                    if (idx < 0) break;
                                    ulong hit = chunkAddr + (ulong)(start + idx);
                                    if (!nameHits.Contains(hit)) nameHits.Add(hit);
                                    start += idx + pat.Length;
                                }
                            }
                        }

                        if (got < want) break;
                    }
                }
            }
            finally
            {
                Free(buf);
                _ownBlocks.Remove(buf.ToInt64());
            }
            return (total, regions, counts, samples, rawHits, x5Hits, nameHits);
        }

        internal static void ScanWindows(byte* p, int len, ulong baseAddr, int[] need, int distinct, int* hist, List<ValueHit> hits)
        {
            if (hits.Count >= MaxValueHits || distinct == 0) return;
            for (int k = 0; k < 256; k++) hist[k] = 0;
            int satisfied = 0;
            int ws = 0; // начало текущего окна подсчёта (после находки начинаем заново)
            for (int i = 0; i < len; i++)
            {
                int v = p[i];
                if (need[v] > 0 && ++hist[v] == need[v]) satisfied++;
                if (i - Window >= ws)
                {
                    int o = p[i - Window];
                    if (need[o] > 0 && hist[o]-- == need[o]) satisfied--;
                }
                if (satisfied != distinct) continue;

                // Минимальное окно: идём назад от i, пока не наберём все нужные значения.
                int lowLimit = Math.Max(ws, i - Window + 1);
                int start = i, left = distinct;
                var tmp = stackalloc int[256];
                for (int k = 0; k < 256; k++) tmp[k] = 0;
                for (int j = i; j >= lowLimit && left > 0; j--)
                {
                    int w = p[j];
                    if (need[w] > 0 && ++tmp[w] == need[w]) left--;
                    start = j;
                }
                hits.Add(new ValueHit { Address = baseAddr + (ulong)start, Span = i - start + 1 });
                if (hits.Count >= MaxValueHits) return;
                for (int k = 0; k < 256; k++) hist[k] = 0;
                satisfied = 0;
                ws = i + 1;
            }
        }

        // ---------------- кто владелец адреса ----------------

        internal (string cls, ulong obj, long offset) FindOwner(ulong address, int maxBack = 0x2000)
        {
            ulong a = address & ~7UL;
            for (ulong back = 0; back <= (ulong)maxBack; back += 8)
            {
                if (a < back) break;
                if (!ReadQword(a - back, out var q)) break;
                int cls = FindVtable(q);
                if (cls >= 0) return (_classNames[cls], a - back, (long)(address - (a - back)));
            }
            return (null, 0, 0);
        }

        // ---------------- отчёты ----------------

        private void WriteClassList(int[] counts)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Классы движка (RTTI) и число объектов в памяти, по убыванию:");
            foreach (var i in Enumerable.Range(0, _classNames.Count).OrderByDescending(i => counts[i]).ThenBy(i => _classNames[i]))
                sb.AppendLine($"{counts[i],10:N0}  {_classNames[i]}");
            File.WriteAllText(Path.Combine(_out, "mem_classes.txt"), sb.ToString());
        }

        private static readonly string[] Interesting =
        {
            "PERSON", "PLAYER", "PLAYING_DATA", "STAFF", "NON_PLAYER", "HUMAN", "MANAGER", "CLUB", "TEAM", "CONTRACT",
            "INJUR", "NATION", "FINANC", "ATTRIBUT", "MORALE", "HAPPINESS", "DATABASE", "WORLD", "GAME"
        };

        private string BuildInstancesSection(int[] counts, List<ulong>[] samples)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## Классы людей, клубов, контрактов — примеры объектов");
            var picked = Enumerable.Range(0, _classNames.Count)
                .Where(i => counts[i] > 0 && Interesting.Any(k => _classNames[i].ToUpperInvariant().Contains(k)))
                .OrderByDescending(i => counts[i])
                .Take(40)
                .ToList();
            foreach (var i in picked)
            {
                sb.AppendLine();
                sb.AppendLine($"### {_classNames[i]} — объектов: {counts[i]:N0}");
                foreach (var a in (samples[i] ?? new List<ulong>()).Take(i == picked[0] ? 3 : 2))
                    sb.Append(Dump(a, 0x300, $"объект 0x{a:X}"));
            }
            sb.AppendLine();
            return sb.ToString();
        }

        // ---------------- поиск игрока среди PLAYING_DATA ----------------

        private const int PdOffset = 8;      // данные начинаются сразу после vtable
        private const int PdLength = 0x58;   // позиции (~15 байт) + атрибуты (1–100)

        /// <summary>Экранное значение атрибута 1–20 из внутреннего 1–100.</summary>
        internal static int Display(int internalValue) => Math.Max(1, Math.Min(20, (internalValue + 2) / 5));

        /// <summary>Сколько введённых значений нашлось среди байтов (каждый байт используется один раз, допуск ±1 по экрану).</summary>
        internal static int MatchScore(byte[] data, List<int> values, out int exact)
        {
            var used = new bool[data.Length];
            int score = 0;
            exact = 0;
            // сначала точные совпадения по экранному значению, затем ±1 (на случай другого округления)
            var left = new List<int>();
            foreach (var v in values)
            {
                int found = -1;
                for (int k = 0; k < data.Length; k++)
                    if (!used[k] && data[k] >= 1 && data[k] <= 100 && Display(data[k]) == v) { found = k; break; }
                if (found >= 0) { used[found] = true; score++; exact++; }
                else left.Add(v);
            }
            foreach (var v in left)
                for (int k = 0; k < data.Length; k++)
                    if (!used[k] && data[k] >= 1 && data[k] <= 100 && Math.Abs(Display(data[k]) - v) <= 1) { used[k] = true; score++; break; }
            return score;
        }

        private string BuildPlayerMatchSection(List<int> values)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## Поиск игрока среди db::PLAYING_DATA");
            sb.AppendLine($"Объектов PLAYING_DATA: {_playingData.Count:N0}. Атрибутов введено: {values.Count}.");
            if (values.Count < 4) { sb.AppendLine("Атрибуты не заданы — поиск пропущен."); sb.AppendLine(); return sb.ToString(); }

            var scored = new List<(ulong addr, int score, int exact, byte[] data)>();
            foreach (var a in _playingData)
            {
                var data = ReadBytes(a + PdOffset, PdLength);
                if (data == null) continue;
                int sc = MatchScore(data, values, out var ex);
                scored.Add((a, sc, ex, data));
            }
            var top = scored.OrderByDescending(x => x.exact).ThenByDescending(x => x.score).Take(12).ToList();
            sb.AppendLine();
            sb.AppendLine("| # | PLAYING_DATA | точных | с допуском ±1 | владелец |");
            sb.AppendLine("|---|---|---|---|---|");
            int n = 1;
            foreach (var t in top)
            {
                var owner = FindOwner(t.addr - 8, 0x800);
                sb.AppendLine($"| {n++} | 0x{t.addr:X} | {t.exact}/{values.Count} | {t.score}/{values.Count} | " +
                              (owner.cls != null ? $"{owner.cls} @0x{owner.obj:X}, PLAYING_DATA на +0x{t.addr - owner.obj:X}" : "?") + " |");
            }

            // Распределение очков: насколько лучший кандидат выделяется на фоне остальных.
            var hist = scored.GroupBy(x => x.exact).OrderByDescending(g => g.Key).Take(8)
                .Select(g => $"{g.Key}: {g.Count()}");
            sb.AppendLine();
            sb.AppendLine("Сколько объектов набрали N точных совпадений: " + string.Join(", ", hist));

            foreach (var t in top.Take(3))
            {
                sb.AppendLine();
                sb.AppendLine($"### Кандидат 0x{t.addr:X} — байты данных (смещение от PLAYING_DATA → внутреннее → экранное)");
                sb.AppendLine("```");
                for (int k = 0; k < t.data.Length; k++)
                {
                    sb.Append($"+{k + PdOffset:X2}={t.data[k],3}→{(t.data[k] >= 1 && t.data[k] <= 100 ? Display(t.data[k]).ToString() : "-"),2}  ");
                    if (k % 8 == 7) sb.AppendLine();
                }
                sb.AppendLine();
                sb.AppendLine("```");
                // Подсказка к раскладке: какие смещения подходят для каждого введённого атрибута по порядку экрана.
                sb.AppendLine("Атрибут № (как введён) = значение → подходящие смещения:");
                for (int i = 0; i < values.Count; i++)
                {
                    var offs = Enumerable.Range(0, t.data.Length)
                        .Where(k => t.data[k] >= 1 && t.data[k] <= 100 && Display(t.data[k]) == values[i])
                        .Select(k => $"+{k + PdOffset:X2}");
                    sb.AppendLine($"- №{i + 1} = {values[i]} → {string.Join(" ", offs)}");
                }
                var owner = FindOwner(t.addr - 8, 0x800);
                if (owner.cls != null) sb.Append(Dump(owner.obj, 0x400, $"{owner.cls} @0x{owner.obj:X} целиком"));
            }
            sb.AppendLine();
            return sb.ToString();
        }

        private string BuildValueSection(List<int> values, List<ValueHit> raw, List<ValueHit> x5)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## Поиск атрибутов игрока");
            if (values.Count < 4)
            {
                sb.AppendLine("Атрибуты не заданы (нужно минимум 4 числа от 1 до 20).");
                return sb.ToString();
            }
            void Section(string title, List<ValueHit> hits)
            {
                sb.AppendLine();
                sb.AppendLine($"### {title}: найдено {hits.Count}{(hits.Count >= MaxValueHits ? "+" : "")}");
                foreach (var h in hits.OrderBy(h => h.Span).Take(15))
                {
                    var owner = FindOwner(h.Address);
                    sb.AppendLine($"- 0x{h.Address:X}, длина окна {h.Span} байт, владелец: " +
                                  (owner.cls != null ? $"{owner.cls} @0x{owner.obj:X} +0x{owner.offset:X}" : "не найден"));
                }
                foreach (var h in hits.OrderBy(h => h.Span).Take(4))
                {
                    var owner = FindOwner(h.Address);
                    if (owner.cls != null)
                        sb.Append(Dump(owner.obj, (int)Math.Min(0x800, owner.offset + h.Span + 0x80), $"{owner.cls} @0x{owner.obj:X}"));
                    else
                        sb.Append(Dump(h.Address - 0x40, h.Span + 0x80, $"окно 0x{h.Address:X}"));
                }
            }
            Section("Значения как есть (1–20)", raw);
            Section("Значения ×5 (1–100)", x5);
            sb.AppendLine();
            return sb.ToString();
        }

        private string BuildNameSection(string name, List<ulong> hits)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## Поиск имени");
            if (string.IsNullOrWhiteSpace(name)) { sb.AppendLine("Имя не задано."); return sb.ToString(); }
            sb.AppendLine($"Найдено вхождений: {hits.Count}{(hits.Count >= MaxNameHits ? "+" : "")}");
            foreach (var h in hits.Take(12))
            {
                var owner = FindOwner(h, 0x400);
                sb.AppendLine($"- 0x{h:X}, владелец: " +
                              (owner.cls != null ? $"{owner.cls} @0x{owner.obj:X} +0x{owner.offset:X}" : "не найден"));
                sb.Append(Dump(h - 0x20, 0x80, $"имя 0x{h:X}"));
            }
            sb.AppendLine();
            return sb.ToString();
        }

        /// <summary>Hex-дамп с пометками: указатели на vtable (имя класса) и в модуль движка.</summary>
        internal string Dump(ulong address, int size, string title)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"```");
            sb.AppendLine($"{title}, {size} байт");
            var data = ReadBytes(address, size);
            if (data == null) { sb.AppendLine("(не читается)"); sb.AppendLine("```"); return sb.ToString(); }
            for (int row = 0; row < data.Length; row += 16)
            {
                sb.Append($"+{row:X4}  ");
                for (int j = 0; j < 16; j++)
                    sb.Append(row + j < data.Length ? data[row + j].ToString("X2") + " " : "   ");
                sb.Append(" ");
                for (int j = 0; j < 16 && row + j < data.Length; j++)
                {
                    byte c = data[row + j];
                    sb.Append(c >= 32 && c < 127 ? (char)c : '.');
                }
                // пометки по двум qword строки
                for (int j = 0; j < 16; j += 8)
                {
                    if (row + j + 8 > data.Length) break;
                    ulong q = BitConverter.ToUInt64(data, row + j);
                    int cls = FindVtable(q);
                    if (cls >= 0) sb.Append($"  [+{row + j:X}: vtable {_classNames[cls]}]");
                    else if (q >= _modBase && q < _modBase + _modSize) sb.Append($"  [+{row + j:X}: engine+0x{q - _modBase:X}]");
                }
                sb.AppendLine();
            }
            sb.AppendLine("```");
            return sb.ToString();
        }
    }
}
