using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Списки игроков из игры (Селекция → Списки).
    ///
    /// Найдено разбором памяти (см. docs/RESEARCH.md, «Списки»):
    ///  - NON_PLAYING_DATA менеджера-человека +0x228 — std::vector&lt;LIST*&gt; (begin/end/cap);
    ///  - LIST +0x80 — std::vector&lt;ENTRY*&gt; (игроки списка), +0xB0 — фильтр (PLAYER_FILTER — игроки,
    ///    NON_PLAYER_FILTER — персонал), +0xD0 — владелец (объект HUMAN_NON_PLAYER), u16 +0xF6 = 0xFFFF у «Не интересующих»;
    ///  - ENTRY +0x00 — PERSON (игрок + 0x288), +0x20 — дата добавления, +0x24 — до какой даты держать (1900 — постоянно).
    /// Только чтение.
    /// </summary>
    internal class ShortlistService
    {
        private const int NpdLists = 0x228;
        private const int ListEntries = 0x80;
        private const int ListFilter = 0xB0;
        private const int ListOwner = 0xD0;
        private const int ListKindMark = 0xF6;
        private const int MaxLists = 64;
        private const int MaxEntries = 5000;

        private readonly MemoryScanner _mem;
        private readonly TransferService _transfers;

        public ShortlistService(MemoryScanner mem, TransferService transfers) { _mem = mem; _transfers = transfers; }

        private static ulong Ptr(ulong a) => MemoryScanner.ReadQword(a, out var v) ? v : 0;

        private string ClassOf(ulong obj)
        {
            if (obj < 0x10000) return null;
            int c = _mem.FindVtable(Ptr(obj));
            return c >= 0 ? _mem.ClassNames[c] : null;
        }

        public ShortlistsDto Load()
        {
            var res = new ShortlistsDto();
            int playerIdx = _mem.ClassIndexOf(Layout.PlayerClass);
            foreach (var (human, npd) in _transfers.HumanNpds())
            {
                ulong b = Ptr(npd + NpdLists), e = Ptr(npd + NpdLists + 8);
                if (b == 0 || e < b || (e - b) % 8 != 0 || (e - b) / 8 > MaxLists) continue;
                int custom = 0;
                bool sawDefault = false;
                for (ulong a = b; a < e; a += 8)
                {
                    ulong list = Ptr(a);
                    if (list == 0) continue;
                    ulong owner = Ptr(list + ListOwner);
                    if (owner != human && owner != npd - 8) continue;
                    string filter = ClassOf(Ptr(list + ListFilter));
                    if (filter == null || !filter.EndsWith("PLAYER_FILTER") || filter.EndsWith("NON_PLAYER_FILTER")) continue;

                    var dto = new ShortlistDto();
                    var kindBytes = MemoryScanner.ReadBytes(list + ListKindMark, 2);
                    bool notInterested = kindBytes != null && BitConverter.ToUInt16(kindBytes, 0) == 0xFFFF;
                    string name = ListName(list);
                    if (notInterested) { dto.Kind = "not_interested"; dto.Name = string.IsNullOrEmpty(name) ? "Список не интересующих" : name; }
                    else if (!sawDefault && string.IsNullOrEmpty(name)) { sawDefault = true; dto.Kind = "default"; dto.Name = "(По умолчанию)"; }
                    else { custom++; dto.Kind = "custom"; dto.Name = string.IsNullOrEmpty(name) ? $"Список {custom + 1}" : name; }

                    ulong eb = Ptr(list + ListEntries), ee = Ptr(list + ListEntries + 8);
                    if (eb != 0 && ee >= eb && (ee - eb) % 8 == 0 && (ee - eb) / 8 <= MaxEntries)
                    {
                        int n = (int)((ee - eb) / 8);
                        var raw = n > 0 ? MemoryScanner.ReadBytes(eb, n * 8) : Array.Empty<byte>();
                        if (raw != null)
                            for (int i = 0; i < n; i++)
                            {
                                ulong entry = BitConverter.ToUInt64(raw, i * 8);
                                ulong person = Ptr(entry);
                                if (person < TransferService.PersonBase) continue;
                                ulong player = person - TransferService.PersonBase;
                                if (_mem.FindVtable(Ptr(player)) != playerIdx) continue;
                                dto.Ids.Add($"{player:X}");
                            }
                    }
                    res.Lists.Add(dto);
                }
                if (res.Lists.Count > 0) break;   // один человек-менеджер — обычная одиночная игра
            }
            // «Не интересующие» — в конец, как в игре
            res.Lists = res.Lists.OrderBy(l => l.Kind == "not_interested" ? 1 : 0).ToList();
            return res;
        }

        /// <summary>Своё название списка, если оно есть: строка движка где-то в заголовке объекта списка.</summary>
        private static string ListName(ulong list)
        {
            var head = MemoryScanner.ReadBytes(list + 0x18, 0x48);
            if (head == null) return "";
            for (int off = 0; off + 8 <= head.Length; off += 8)
            {
                ulong q = BitConverter.ToUInt64(head, off);
                if (q < 0x10000 || q > 0x7FFF_FFFF_FFFF || (q & 3) != 0) continue;
                var lenBytes = MemoryScanner.ReadBytes(q, 4);
                if (lenBytes == null) continue;
                int len = BitConverter.ToInt32(lenBytes, 0);
                if (len < 1 || len > 80) continue;
                var data = MemoryScanner.ReadBytes(q + 4, len);
                if (data == null) continue;
                string s;
                try { s = new UTF8Encoding(false, true).GetString(data); } catch { continue; }
                if (s.Any(char.IsControl) || s.Trim().Length == 0) continue;
                return s.Trim();
            }
            return "";
        }
    }
}
