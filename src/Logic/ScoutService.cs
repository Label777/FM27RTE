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
    /// «Скаут» в духе Genie Scout: вся база игроков одним запросом.
    /// На игрока — одно чтение блока ACTUAL_PLAYER (0x340 байт, внутри него PLAYING_DATA) и одно чтение контракта;
    /// названия клубов кешируются по команде.
    /// </summary>
    internal class ScoutService
    {
        private readonly PlayerReader _reader;
        private readonly TransferService _transfers;
        internal ShortlistService Shortlists { get; set; }

        public ScoutService(PlayerReader reader, TransferService transfers) { _reader = reader; _transfers = transfers; }

        // Порядок как в Layout.PositionNames: GK SW DL DC DR DM ML MC MR AML AMC AMR ST WBL WBR
        private static readonly string[] Role = { "В", "СВ", "З", "З", "З", "ОП", "П", "П", "П", "АП", "АП", "АП", "НП", "КЗ", "КЗ" };
        private static readonly string[] Side = { "", "", "Л", "Ц", "П", "", "Л", "Ц", "П", "Л", "Ц", "П", "", "Л", "П" };
        // Порядок вывода ролей, как в FM: от вратаря к нападающему
        private static readonly string[] RoleOrder = { "В", "СВ", "З", "КЗ", "ОП", "П", "АП", "НП" };

        internal static string FormatPositions(byte[] pos, out int mask)
        {
            mask = 0;
            var sides = new Dictionary<string, StringBuilder>();
            for (int i = 0; i < 15 && i < pos.Length; i++)
            {
                if (pos[i] < 15) continue;
                mask |= 1 << i;
                if (!sides.TryGetValue(Role[i], out var sb)) sides[Role[i]] = sb = new StringBuilder();
                sb.Append(Side[i]);
            }
            var parts = new List<string>();
            foreach (var r in RoleOrder)
                if (sides.TryGetValue(r, out var sb))
                {
                    // стороны в порядке Л Ц П
                    var s = string.Concat("ЛЦП".Where(c => sb.ToString().IndexOf(c) >= 0));
                    parts.Add(s.Length == 0 ? r : $"{r}({s})");
                }
            return string.Join(", ", parts);
        }

        private static string Date(int day, int year) =>
            year < 1900 || year > 2200 || day < 1 || day > 366 ? "" :
            new DateTime(year, 1, 1).AddDays(day - 1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

        public ScoutResultDto Load(bool rebuild)
        {
            var sw = Stopwatch.StartNew();
            var players = _reader.IndexedPlayers(rebuild);
            var res = new ScoutResultDto();
            foreach (var a in AttributeMap.All)
            {
                res.AttributeKeys.Add(a.key);
                res.AttributeNames.Add(a.name);
                res.AttributeGroups.Add(a.group);
            }

            var clubs = new Dictionary<ulong, (string name, bool women)>();
            int gameKey = 0;
            var births = new List<(ScoutRowDto row, int day, int year)>(players.Count);
            const int Block = 0x340;

            foreach (var (p, name) in players)
            {
                var b = MemoryScanner.ReadBytes(p, Block);
                if (b == null) continue;

                ulong team = BitConverter.ToUInt64(b, Layout.TeamPtr);
                if (!clubs.TryGetValue(team, out var club))
                {
                    club = team == 0 ? ("", false) : (_transfers.ClubName(team), TransferService.IsWomen(team));
                    clubs[team] = club;
                }

                int bd = BitConverter.ToUInt16(b, Layout.BirthDate), by = BitConverter.ToUInt16(b, Layout.BirthDate + 2);
                int ud = BitConverter.ToUInt16(b, 0x200), uy = BitConverter.ToUInt16(b, 0x202);
                if (uy >= 2000 && uy < 2200 && ud >= 1 && ud <= 366) gameKey = Math.Max(gameKey, uy * 1000 + ud);

                int pd = Layout.PlayingData;
                var pos = new byte[15];
                Array.Copy(b, pd + Layout.Positions, pos, 0, 15);
                var attrs = new byte[AttributeMap.All.Length];
                for (int i = 0; i < attrs.Length; i++) attrs[i] = b[pd + AttributeMap.All[i].off];

                var row = new ScoutRowDto
                {
                    Id = $"{p:X}",
                    Uid = BitConverter.ToUInt32(b, Layout.Uid),
                    Name = name,
                    Club = club.name,
                    Women = club.women,
                    Born = Date(bd, by),
                    Pos = FormatPositions(pos, out var mask),
                    PosMask = mask,
                    Ca = BitConverter.ToUInt16(b, Layout.CurrentAbility),
                    Pa = BitConverter.ToInt16(b, Layout.PotentialAbility),
                    Cond = BitConverter.ToUInt16(b, Layout.Condition) / 100,
                    Rep = BitConverter.ToUInt16(b, Layout.RepWorld),
                    Attrs = Convert.ToBase64String(attrs)
                };

                ulong contract = BitConverter.ToUInt64(b, Layout.ContractPtr);
                if (contract != 0)
                {
                    var c = MemoryScanner.ReadBytes(contract, 0x50);
                    if (c != null)
                    {
                        row.Wage = (int)BitConverter.ToUInt32(c, Layout.ContractWage);
                        row.Until = Date(BitConverter.ToUInt16(c, Layout.ContractEnd), BitConverter.ToUInt16(c, Layout.ContractEnd + 2));
                    }
                }
                res.Players.Add(row);
                births.Add((row, bd, by));
            }

            // Возраст — на текущую дату игры (самая поздняя дата обновления игрока)
            if (gameKey > 0)
            {
                var today = new DateTime(gameKey / 1000, 1, 1).AddDays(gameKey % 1000 - 1);
                res.GameDate = today.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                foreach (var (row, d, y) in births)
                {
                    if (y < 1900 || d < 1 || d > 366) continue;
                    var born = new DateTime(y, 1, 1).AddDays(d - 1);
                    int age = today.Year - born.Year;
                    if (born > today.AddYears(-age)) age--;
                    row.Age = age;
                }
            }
            try { if (Shortlists != null) res.Lists = Shortlists.Load().Lists; } catch { /* списки — не обязательны */ }
            res.ElapsedMs = (int)sw.ElapsedMilliseconds;
            return res;
        }
    }
}
