using System.Collections;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using FM27RTE.Shared;

namespace FM27RTE.App;

/// <summary>Строка таблицы «Скаут». Атрибуты — массив D (1–20, как в игре) в порядке AttributeKeys с сервера.</summary>
public sealed class ScoutRow
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string NameNorm { get; init; } = "";
    public int Age { get; init; }
    public string Club { get; set; } = "";
    public string ClubNorm { get; set; } = "";
    public bool Women { get; init; }
    public string Pos { get; init; } = "";
    public int PosMask { get; init; }
    public int Ca { get; init; }
    public int Pa { get; init; }
    public int Wage { get; init; }
    public string WageText => Wage <= 0 ? "" : Wage >= 1000 ? $"£{Wage / 1000.0:0.#}K" : $"£{Wage}";
    public string Until { get; init; } = "";
    public int UntilKey { get; init; }   // ггггммдд — для сортировки
    public int Cond { get; init; }
    public int Rep { get; init; }
    public byte[] D { get; init; } = System.Array.Empty<byte>();   // атрибуты 1–20
    public byte[] Raw { get; init; } = System.Array.Empty<byte>(); // атрибуты 1–100

    public static ScoutRow From(ScoutRowDto r)
    {
        var raw = string.IsNullOrEmpty(r.Attrs) ? System.Array.Empty<byte>() : System.Convert.FromBase64String(r.Attrs);
        var d = new byte[raw.Length];
        for (int i = 0; i < raw.Length; i++) d[i] = (byte)System.Math.Clamp((raw[i] + 2) / 5, 1, 20);
        int untilKey = 0;
        if (System.DateTime.TryParseExact(r.Until, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var u))
            untilKey = u.Year * 10000 + u.Month * 100 + u.Day;
        return new ScoutRow
        {
            Id = r.Id, Name = r.Name, NameNorm = Normalize(r.Name), Age = r.Age, Club = r.Club, ClubNorm = Normalize(r.Club),
            Women = r.Women, Pos = r.Pos, PosMask = r.PosMask, Ca = r.Ca, Pa = r.Pa, Wage = r.Wage,
            Until = r.Until, UntilKey = untilKey, Cond = r.Cond, Rep = r.Rep, D = d, Raw = raw
        };
    }

    /// <summary>Нижний регистр без диакритики + русская транслитерация, как в поиске плагина.</summary>
    public static string Normalize(string s)
    {
        var d = (s ?? "").Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static readonly Dictionary<char, string> Translit = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e", ['ж'] = "zh", ['з'] = "z",
        ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r",
        ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "sch",
        ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya"
    };

    /// <summary>Варианты запроса: как есть и транслитом (для «Лунин» → «lunin»).</summary>
    public static string[] QueryVariants(string q)
    {
        var n = Normalize(q.Trim());
        if (n.Length == 0) return System.Array.Empty<string>();
        var sb = new System.Text.StringBuilder();
        foreach (var c in n) sb.Append(Translit.TryGetValue(c, out var t) ? t : c.ToString());
        var tr = sb.ToString();
        return tr == n ? new[] { n } : new[] { n, tr };
    }
}

/// <summary>Сортировка без отражения: 50 000 строк сортируются мгновенно.</summary>
public sealed class ScoutComparer : IComparer
{
    private readonly System.Func<ScoutRow, ScoutRow, int> _cmp;
    private readonly bool _desc;
    public ScoutComparer(System.Func<ScoutRow, ScoutRow, int> cmp, bool desc) { _cmp = cmp; _desc = desc; }
    public int Compare(object? x, object? y)
    {
        if (x is not ScoutRow a || y is not ScoutRow b) return 0;
        int c = _cmp(a, b);
        if (c == 0) c = string.CompareOrdinal(a.Name, b.Name);
        return _desc ? -c : c;
    }
}

/// <summary>Цвет числа по шкале 1–20 (атрибуты) — как в FM.</summary>
public sealed class AttrBrushConverter : IValueConverter
{
    public static readonly Brush Low = Frozen("#E5484D"), Mid = Frozen("#E0A93B"), Ok = Frozen("#E8ECF1"), High = Frozen("#46C38B"), Top = Frozen("#5CC8FF");
    internal static Brush Frozen(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    public static Brush For(int v) => v >= 18 ? Top : v >= 15 ? High : v >= 10 ? Ok : v >= 6 ? Mid : Low;
    public object Convert(object value, System.Type t, object p, CultureInfo c) => value is byte b ? For(b) : value is int i ? For(i) : Ok;
    public object ConvertBack(object value, System.Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Цвет CA/PA (1–200).</summary>
public sealed class AbilityBrushConverter : IValueConverter
{
    public static Brush For(int v) => v <= 0 ? AttrBrushConverter.Ok : AttrBrushConverter.For(v / 10);
    public object Convert(object value, System.Type t, object p, CultureInfo c) => value is int i ? For(i) : AttrBrushConverter.Ok;
    public object ConvertBack(object value, System.Type t, object p, CultureInfo c) => Binding.DoNothing;
}
