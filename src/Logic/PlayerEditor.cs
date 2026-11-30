using System;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    /// <summary>
    /// Этап 3: изменение данных игрока в памяти движка с журналом и откатом.
    /// Каждое изменение: проверяем, что объект всё ещё тот же игрок, запоминаем старые байты,
    /// пишем, читаем обратно для проверки. Журнал сохраняется в research/edits.json.
    /// В сейв изменения попадут, когда пользователь сохранит игру в FM.
    /// </summary>
    internal class PlayerEditor
    {
        private readonly PlayerReader _reader;
        private readonly string _journalPath;
        private readonly object _lock = new object();
        private readonly List<EditRecordDto> _journal;

        public PlayerEditor(PlayerReader reader, string researchFolder)
        {
            _reader = reader;
            _journalPath = Path.Combine(researchFolder, "edits.json");
            _journal = Load(_journalPath);
        }

        private static List<EditRecordDto> Load(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<List<EditRecordDto>>(File.ReadAllText(path), RteProtocol.Json) ?? new List<EditRecordDto>();
            }
            catch { }
            return new List<EditRecordDto>();
        }

        private void Save()
        {
            try
            {
                File.WriteAllText(_journalPath, JsonSerializer.Serialize(_journal, new JsonSerializerOptions(RteProtocol.Json) { WriteIndented = true }));
            }
            catch { }
        }

        public List<EditRecordDto> Journal()
        {
            lock (_lock) return _journal.AsEnumerable().Reverse().Take(500).ToList();
        }

        // ---------- описание полей ----------

        private class FieldTarget
        {
            public ulong Address;
            public int Size;
            public string Name;
            public Func<byte[], string> Format;
            public Func<string, byte[], byte[]> Parse; // (ввод, старые байты) → новые байты
        }

        private static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", " ");
        private static byte[] FromHex(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToByte(x, 16)).ToArray();

        private static int ParseInt(string s, int min, int max, string what)
        {
            if (!int.TryParse((s ?? "").Trim().Replace(" ", "").Replace(" ", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                throw new ArgumentException($"{what}: нужно целое число");
            if (v < min || v > max) throw new ArgumentException($"{what}: допустимо от {min} до {max}");
            return v;
        }

        internal static byte[] EncodeDate(string s)
        {
            if (!DateTime.TryParseExact((s ?? "").Trim(), new[] { "dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                throw new ArgumentException("Дата: формат ДД.ММ.ГГГГ");
            if (d.Year < 2000 || d.Year > 2100) throw new ArgumentException("Дата: год от 2000 до 2100");
            var b = new byte[4];
            BitConverter.GetBytes((ushort)d.DayOfYear).CopyTo(b, 0);
            BitConverter.GetBytes((ushort)d.Year).CopyTo(b, 2);
            return b;
        }

        private static readonly string[] PlayerOnly = { "attr:", "pos:", "ca", "pa", "condition", "sharpness", "common_name" };

        // Строки движка: [u32 счётчик ссылок][u32 длина][utf8], указатель — на поле длины.
        // Свои строки держим до конца работы игры и даём огромный счётчик, чтобы игра их не освобождала.
        private static readonly List<IntPtr> _ownStrings = new List<IntPtr>();

        private static ulong AllocEngineString(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var mem = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes.Length + 16);
            var buf = new byte[bytes.Length + 16];
            BitConverter.GetBytes(0x3FFFFFFF).CopyTo(buf, 0);
            BitConverter.GetBytes(bytes.Length).CopyTo(buf, 4);
            bytes.CopyTo(buf, 8);
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, mem, buf.Length);
            lock (_ownStrings) _ownStrings.Add(mem);
            return (ulong)mem.ToInt64() + 4;
        }

        private static string CleanName(string s, string what)
        {
            s = (s ?? "").Trim();
            if (s.Length > 60) throw new ArgumentException($"{what}: не длиннее 60 символов");
            if (s.Any(char.IsControl)) throw new ArgumentException($"{what}: недопустимые символы");
            return s;
        }

        private FieldTarget NameField(ulong p, bool st, bool last)
        {
            string what = last ? "Фамилия" : "Имя";
            return new FieldTarget
            {
                Address = PlayerReader.NameEntryAddr(p, st, last), Size = 8, Name = what,
                Format = b => PlayerReader.NameOfEntry(BitConverter.ToUInt64(b, 0)),
                Parse = (s, old) =>
                {
                    s = CleanName(s, what);
                    if (s.Length == 0) throw new ArgumentException($"{what}: не может быть пустым");
                    if (PlayerReader.NameOfEntry(BitConverter.ToUInt64(old, 0)) == s) return old;
                    ulong e = _reader.FindNameEntry(s, last);
                    if (e == 0)
                        throw new ArgumentException($"{what} «{s}» нет в базе имён игры. Впишите любой текст в поле «Известен как» — " +
                                                    "игра показывает его вместо имени и фамилии.");
                    return BitConverter.GetBytes(e);
                }
            };
        }

        private FieldTarget Resolve(ulong p, string field, bool st)
        {
            if (st && PlayerOnly.Any(x => field == x || (x.EndsWith(":") && field.StartsWith(x))))
                throw new ArgumentException("Это поле есть только у игроков");

            if (field.StartsWith("staff:"))
            {
                if (!st) throw new ArgumentException("Атрибуты персонала есть только у персонала");
                var key = field.Substring(6);
                var a = StaffAttributeMap.All.FirstOrDefault(x => x.key == key);
                if (a.key == null) throw new ArgumentException("Неизвестный атрибут персонала: " + key);
                return new FieldTarget
                {
                    Address = p + Layout.StaffAttributesStart + (ulong)a.idx,
                    Size = 1,
                    Name = a.name,
                    Format = b => $"{AttributeMap.Display(b[0])} ({b[0]})",
                    Parse = (s, old) =>
                    {
                        s = (s ?? "").Trim();
                        if (s.StartsWith("i:")) return new[] { (byte)ParseInt(s.Substring(2), 1, 100, a.name) };
                        int disp = ParseInt(s, 1, 20, a.name);
                        if (AttributeMap.Display(old[0]) == disp) return old;
                        return new[] { (byte)Math.Min(100, disp * 5) };
                    }
                };
            }

            switch (field)
            {
                case "first_name": return NameField(p, st, false);
                case "last_name": return NameField(p, st, true);
                case "common_name":
                    return new FieldTarget
                    {
                        Address = p + Layout.CommonNamePtr, Size = 8, Name = "Известен как",
                        Format = b => PlayerReader.Str(BitConverter.ToUInt64(b, 0)),
                        Parse = (s, old) =>
                        {
                            s = CleanName(s, "Известен как");
                            if (PlayerReader.Str(BitConverter.ToUInt64(old, 0)) == s) return old;
                            return BitConverter.GetBytes(s.Length == 0 ? 0UL : AllocEngineString(s));
                        }
                    };
                case "birth":
                    return new FieldTarget
                    {
                        Address = p + (ulong)(st ? Layout.StaffBirthDate : Layout.BirthDate), Size = 4, Name = "Дата рождения",
                        Format = b =>
                        {
                            int day = BitConverter.ToUInt16(b, 0), year = BitConverter.ToUInt16(b, 2);
                            return year < 1900 || day < 1 || day > 366 ? Hex(b)
                                : new DateTime(year, 1, 1).AddDays(day - 1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                        },
                        Parse = (s, _) =>
                        {
                            if (!DateTime.TryParseExact((s ?? "").Trim(), new[] { "dd.MM.yyyy", "d.M.yyyy" },
                                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                                throw new ArgumentException("Дата рождения: формат ДД.ММ.ГГГГ");
                            if (d.Year < 1930 || d.Year > 2025) throw new ArgumentException("Дата рождения: год от 1930 до 2025");
                            var b = new byte[4];
                            BitConverter.GetBytes((ushort)d.DayOfYear).CopyTo(b, 0);
                            BitConverter.GetBytes((ushort)d.Year).CopyTo(b, 2);
                            return b;
                        }
                    };
                case "rep_current": return U16Field(PlayerReader.RepAddr(p, 0, st), "Репутация текущая", 0, 10000);
                case "rep_home": return U16Field(PlayerReader.RepAddr(p, 1, st), "Репутация домашняя", 0, 10000);
                case "rep_world": return U16Field(PlayerReader.RepAddr(p, 2, st), "Репутация мировая", 0, 10000);
                case "staff_ca":
                    if (!st) throw new ArgumentException("Только для персонала");
                    return U16Field(p + Layout.StaffCurrentAbility, "Способности персонала (CA)", 1, 200);
                case "staff_pa":
                    if (!st) throw new ArgumentException("Только для персонала");
                    return U16Field(p + Layout.StaffPotentialAbility, "Потенциал персонала (PA)", 1, 200);
            }

            if (field.StartsWith("attr:"))
            {
                var key = field.Substring(5);
                var a = AttributeMap.All.FirstOrDefault(x => x.key == key);
                if (a.key == null) throw new ArgumentException("Неизвестный атрибут: " + key);
                return new FieldTarget
                {
                    Address = p + Layout.PlayingData + (ulong)a.off,
                    Size = 1,
                    Name = a.name,
                    Format = b => $"{AttributeMap.Display(b[0])} ({b[0]})",
                    Parse = (s, old) =>
                    {
                        // «15» — экранное значение 1–20; «i:73» — точное внутреннее 1–100.
                        s = (s ?? "").Trim();
                        if (s.StartsWith("i:")) return new[] { (byte)ParseInt(s.Substring(2), 1, 100, a.name) };
                        int disp = ParseInt(s, 1, 20, a.name);
                        if (AttributeMap.Display(old[0]) == disp) return old; // то же значение на экране — не трогаем
                        return new[] { (byte)Math.Min(100, disp * 5) };
                    }
                };
            }

            if (field.StartsWith("pos:"))
            {
                int idx = ParseInt(field.Substring(4), 0, 14, "Позиция");
                var pname = AttributeMap.PositionNames[idx];
                return new FieldTarget
                {
                    Address = p + Layout.PlayingData + Layout.Positions + (ulong)idx,
                    Size = 1,
                    Name = "Позиция: " + pname,
                    Format = b => b[0].ToString(),
                    Parse = (s, _) => new[] { (byte)ParseInt(s, 1, 20, pname) }
                };
            }

            switch (field)
            {
                case "ca":
                    return U16Field(p + Layout.CurrentAbility, "Текущие способности (CA)", 1, 200);
                case "pa":
                    return U16Field(p + Layout.PotentialAbility, "Потенциал (PA)", 1, 200);
                case "condition":
                    return PercentField(p + Layout.Condition, "Физическая форма, %");
                case "sharpness":
                    return PercentField(p + Layout.Sharpness, "Игровая практика, %");
                case "wage":
                {
                    ulong c = PlayerReader.ContractOf(p, st);
                    if (c == 0) throw new ArgumentException("Нет контракта");
                    return new FieldTarget
                    {
                        Address = c + Layout.ContractWage, Size = 4, Name = "Зарплата (£/нед)",
                        Format = b => BitConverter.ToUInt32(b, 0).ToString("N0", CultureInfo.GetCultureInfo("ru-RU")),
                        Parse = (s, _) => BitConverter.GetBytes((uint)ParseInt(s, 0, 50_000_000, "Зарплата"))
                    };
                }
                case "contract_end":
                {
                    ulong c = PlayerReader.ContractOf(p, st);
                    if (c == 0) throw new ArgumentException("Нет контракта");
                    return new FieldTarget
                    {
                        Address = c + Layout.ContractEnd, Size = 4, Name = "Контракт до",
                        Format = b =>
                        {
                            int day = BitConverter.ToUInt16(b, 0), year = BitConverter.ToUInt16(b, 2);
                            return year < 1900 || day < 1 || day > 366 ? Hex(b)
                                : new DateTime(year, 1, 1).AddDays(day - 1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                        },
                        Parse = (s, _) => EncodeDate(s)
                    };
                }
                default:
                    throw new ArgumentException("Это поле пока нельзя менять: " + field);
            }
        }

        /// <summary>Поле 0–10000, на экране — проценты 0–100.</summary>
        private static FieldTarget PercentField(ulong addr, string name) => new FieldTarget
        {
            Address = addr, Size = 2, Name = name,
            Format = b => (BitConverter.ToUInt16(b, 0) / 100.0).ToString("0.##", CultureInfo.InvariantCulture),
            Parse = (s, _) =>
            {
                var txt = (s ?? "").Trim().Replace(',', '.').TrimEnd('%');
                if (!double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || v > 100)
                    throw new ArgumentException($"{name}: число от 0 до 100");
                return BitConverter.GetBytes((ushort)Math.Round(v * 100));
            }
        };

        private static FieldTarget U16Field(ulong addr, string name, int min, int max) => new FieldTarget
        {
            Address = addr, Size = 2, Name = name,
            Format = b => max > short.MaxValue ? BitConverter.ToUInt16(b, 0).ToString() : BitConverter.ToInt16(b, 0).ToString(),
            Parse = (s, _) => BitConverter.GetBytes((ushort)ParseInt(s, min, max, name))
        };

        // ---------- изменение и откат ----------

        public EditResultDto Edit(EditRequestDto req)
        {
            lock (_lock)
            {
                if (!ulong.TryParse(req.Id ?? "", NumberStyles.HexNumber, null, out var p) || !_reader.IsPerson(p))
                    throw new ArgumentException("Человек не найден в памяти — повторите поиск.");

                var t = Resolve(p, req.Field ?? "", _reader.IsStaff(p));
                var old = MemoryScanner.ReadBytes(t.Address, t.Size) ?? throw new InvalidOperationException("Не удалось прочитать текущее значение");
                var neu = t.Parse(req.Value, old);
                if (neu.SequenceEqual(old))
                    return new EditResultDto { Record = null, Player = _reader.Get(req.Id) };

                if (!MemoryScanner.WriteBytes(t.Address, neu))
                    throw new InvalidOperationException("Игра не дала записать значение (память недоступна)");
                var check = MemoryScanner.ReadBytes(t.Address, t.Size);
                if (check == null || !check.SequenceEqual(neu))
                    throw new InvalidOperationException("Записанное значение не подтвердилось при проверке");

                var rec = new EditRecordDto
                {
                    Seq = (_journal.Count == 0 ? 0 : _journal.Max(x => x.Seq)) + 1,
                    Time = DateTime.Now.ToString("dd.MM HH:mm:ss"),
                    PlayerId = $"{p:X}",
                    PlayerName = _reader.DisplayName(p),
                    Field = req.Field,
                    FieldName = t.Name,
                    OldValue = t.Format(old),
                    NewValue = t.Format(neu),
                    Address = $"{t.Address:X}",
                    OldBytes = Hex(old),
                    NewBytes = Hex(neu)
                };
                _journal.Add(rec);
                Save();
                return new EditResultDto { Record = rec, Player = _reader.Get(req.Id) };
            }
        }

        internal TransferService Transfers { get; set; }

        /// <summary>Перевод игрока в команду (teamId пусто — команда пользователя). Пишется в журнал, откат — перевод обратно.</summary>
        public EditResultDto Transfer(TransferRequestDto req)
        {
            lock (_lock)
            {
                if (Transfers == null) throw new InvalidOperationException("Переводы недоступны");
                if (!ulong.TryParse(req?.PlayerId ?? "", NumberStyles.HexNumber, null, out var p) || !_reader.IsPlayer(p))
                    throw new ArgumentException("Игрок не найден в памяти — повторите поиск.");
                ulong to;
                if (string.IsNullOrWhiteSpace(req.TeamId))
                {
                    var my = Transfers.MyTeam() ?? throw new InvalidOperationException("Не удалось определить ваш клуб. Выберите клуб вручную.");
                    to = ulong.Parse(my.Id, NumberStyles.HexNumber);
                }
                else if (!ulong.TryParse(req.TeamId, NumberStyles.HexNumber, null, out to))
                    throw new ArgumentException("Неверный идентификатор клуба");

                var (from, dest, how) = Transfers.Transfer(p, to);
                var rec = new EditRecordDto
                {
                    Seq = (_journal.Count == 0 ? 0 : _journal.Max(x => x.Seq)) + 1,
                    Time = DateTime.Now.ToString("dd.MM HH:mm:ss"),
                    PlayerId = $"{p:X}",
                    PlayerName = _reader.DisplayName(p),
                    Field = "transfer",
                    FieldName = "Клуб (перевод)",
                    OldValue = Transfers.ClubName(from),
                    NewValue = Transfers.ClubName(dest),
                    Address = $"{from:X}",
                    OldBytes = $"{from:X}",
                    NewBytes = $"{dest:X}"
                };
                _journal.Add(rec);
                Save();
                return new EditResultDto { Record = rec, Player = _reader.Get($"{p:X}") };
            }
        }

        /// <summary>Сделать игрока свободным агентом (с записью в журнал; откат возвращает контракт и место в составе).</summary>
        public EditResultDto Release(string playerId)
        {
            lock (_lock)
            {
                if (Transfers == null) throw new InvalidOperationException("Операция недоступна");
                if (!ulong.TryParse(playerId ?? "", NumberStyles.HexNumber, null, out var p) || !_reader.IsPlayer(p))
                    throw new ArgumentException("Игрок не найден в памяти — повторите поиск.");
                var (from, contract, team2) = Transfers.Release(p);
                var rec = new EditRecordDto
                {
                    Seq = (_journal.Count == 0 ? 0 : _journal.Max(x => x.Seq)) + 1,
                    Time = DateTime.Now.ToString("dd.MM HH:mm:ss"),
                    PlayerId = $"{p:X}",
                    PlayerName = _reader.DisplayName(p),
                    Field = "release",
                    FieldName = "Клуб (свободный агент)",
                    OldValue = Transfers.ClubName(from),
                    NewValue = "свободный агент",
                    Address = $"{contract:X}",
                    OldBytes = $"{from:X}",
                    NewBytes = team2 ? "1" : "0"   // было ли заполнено второе поле команды (+0x138)
                };
                _journal.Add(rec);
                Save();
                return new EditResultDto { Record = rec, Player = _reader.Get($"{p:X}") };
            }
        }

        public EditRecordDto Undo(int seq)
        {
            lock (_lock)
            {
                var rec = _journal.FirstOrDefault(x => x.Seq == seq) ?? throw new ArgumentException("Нет такой записи в журнале");
                if (rec.Undone) throw new ArgumentException("Это изменение уже отменено");
                if (!ulong.TryParse(rec.PlayerId, NumberStyles.HexNumber, null, out var p) || !_reader.IsPerson(p)
                    || _reader.DisplayName(p) != rec.PlayerName)
                    throw new InvalidOperationException("Игрок в памяти уже не тот (игра перезапускалась?) — откатить нельзя.");

                if (rec.Field == "release")
                {
                    Transfers.Restore(p, ulong.Parse(rec.OldBytes, NumberStyles.HexNumber), ulong.Parse(rec.Address, NumberStyles.HexNumber), rec.NewBytes == "1");
                    rec.Undone = true;
                    Save();
                    return rec;
                }
                if (rec.Field == "transfer")
                {
                    ulong fromTeam = ulong.Parse(rec.OldBytes, NumberStyles.HexNumber), toTeam = ulong.Parse(rec.NewBytes, NumberStyles.HexNumber);
                    if (PlayerReader.Ptr(p + TransferService.PlayerTeam) != toTeam)
                        throw new InvalidOperationException("Игрок уже не в той команде, куда его перевели — откат не выполнен.");
                    Transfers.Transfer(p, fromTeam);
                    rec.Undone = true;
                    Save();
                    return rec;
                }

                ulong addr = ulong.Parse(rec.Address, NumberStyles.HexNumber);
                var oldBytes = FromHex(rec.OldBytes);
                var cur = MemoryScanner.ReadBytes(addr, oldBytes.Length);
                if (cur == null || Hex(cur) != rec.NewBytes)
                    throw new InvalidOperationException("Значение уже изменилось в игре после правки — откат не выполнен, чтобы ничего не испортить.");
                if (!MemoryScanner.WriteBytes(addr, oldBytes))
                    throw new InvalidOperationException("Игра не дала записать значение");
                rec.Undone = true;
                Save();
                return rec;
            }
        }
    }
}
