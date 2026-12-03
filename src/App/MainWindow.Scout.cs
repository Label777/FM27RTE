using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FM27RTE.Core;
using FM27RTE.Shared;

namespace FM27RTE.App;

/// <summary>
/// Экран «Скаут» в духе FM Genie Scout: вся база игроков одной кнопкой, фильтры, сортировка по любому столбцу,
/// быстрая карточка справа и переход в редактор.
/// </summary>
public partial class MainWindow
{
    private List<ScoutRow>? _scoutAll;
    private ListCollectionView? _scoutView;
    private string[] _attrKeys = Array.Empty<string>();
    private string[] _attrNames = Array.Empty<string>();
    private string[] _attrGroups = Array.Empty<string>();
    private readonly List<DataGridColumn> _attrColumns = new();
    private readonly List<DataGridColumn> _infoColumns = new();
    private DataGridColumn? _clubCol;   // зарплата, контракт, форма — только в «Основном»
    private readonly DispatcherTimer _scoutFilterTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private string _scoutGroup = "Основное";
    private string _scoutLoadedAt = "";
    private bool _scoutLoading;

    // Роль → биты позиций (порядок плагина: GK SW DL DC DR DM ML MC MR AML AMC AMR ST WBL WBR)
    private static readonly Dictionary<string, int> RoleBits = new()
    {
        ["В"] = 1 << 0,
        ["З"] = (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4),
        ["КЗ"] = (1 << 13) | (1 << 14),
        ["ОП"] = 1 << 5,
        ["П"] = (1 << 6) | (1 << 7) | (1 << 8),
        ["АП"] = (1 << 9) | (1 << 10) | (1 << 11),
        ["НП"] = 1 << 12,
    };

    // Короткие подписи столбцов атрибутов (полное название — во всплывающей подсказке)
    private static readonly Dictionary<string, string> AttrShort = new()
    {
        ["corners"] = "Угл", ["crossing"] = "Нав", ["dribbling"] = "Дрб", ["finishing"] = "Зав", ["first_touch"] = "Кас",
        ["free_kicks"] = "Штр", ["heading"] = "Гол", ["long_shots"] = "ДУд", ["long_throws"] = "Аут", ["marking"] = "Опк",
        ["passing"] = "Пас", ["penalty"] = "Пен", ["tackling"] = "Отб", ["technique"] = "Тех",
        ["aggression"] = "Агр", ["anticipation"] = "Инт", ["bravery"] = "Хрб", ["composure"] = "Хлд", ["concentration"] = "Кнц",
        ["decisions"] = "Реш", ["determination"] = "Цел", ["flair"] = "Имп", ["leadership"] = "Лид", ["off_the_ball"] = "БзМ",
        ["positioning"] = "Поз", ["teamwork"] = "Ком", ["vision"] = "Вид", ["work_rate"] = "Раб",
        ["acceleration"] = "Уск", ["agility"] = "Лов", ["balance"] = "Коо", ["jumping"] = "Прж", ["natural_fitness"] = "Прд",
        ["pace"] = "Скр", ["stamina"] = "Вын", ["strength"] = "Сил",
        ["aerial_reach"] = "Взд", ["command_of_area"] = "Штрф", ["communication"] = "Взм", ["eccentricity"] = "Экс",
        ["handling"] = "Рук", ["kicking"] = "Выб", ["one_on_ones"] = "1н1", ["reflexes"] = "Реак", ["rushing_out"] = "Вых",
        ["punching"] = "Кул", ["throwing"] = "Ввд",
        ["consistency"] = "Стб", ["dirtiness"] = "Грз", ["important_matches"] = "ВжМ", ["injury_proneness"] = "Трв",
        ["versatility"] = "Унв", ["left_foot"] = "ЛН", ["right_foot"] = "ПН",
    };

    private static readonly string[] ScoutGroups = { "Основное", "Техника", "Психология", "Физика", "Вратарские", "Скрытые" };

    private void InitScout()
    {
        _scoutFilterTimer.Tick += (_, _) => { _scoutFilterTimer.Stop(); ApplyScoutFilter(); };
        foreach (var role in RoleBits.Keys)
        {
            var chip = new ToggleButton { Content = role, Style = (Style)FindResource("Chip"), Tag = role, ToolTip = RoleTitle(role) };
            chip.Click += (_, _) => QueueScoutFilter();
            ScoutRoles.Children.Add(chip);
        }
        foreach (var g in ScoutGroups)
        {
            var chip = new ToggleButton { Content = g, Style = (Style)FindResource("Chip"), Tag = g, IsChecked = g == _scoutGroup };
            chip.Click += (s, _) =>
            {
                _scoutGroup = g;
                foreach (var c in ScoutColGroups.Children.OfType<ToggleButton>()) c.IsChecked = (string)c.Tag == g;
                ShowAttrGroup();
            };
            ScoutColGroups.Children.Add(chip);
        }
        ScoutGrid.Sorting += ScoutGrid_Sorting;
        ScoutGrid.SelectionChanged += (_, _) => ShowScoutCard(ScoutGrid.SelectedItem as ScoutRow);
        ScoutGrid.MouseDoubleClick += async (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is ScoutRow r) await OpenInEditorAsync(r.Id);
        };
        ScoutGrid.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && ScoutGrid.SelectedItem is ScoutRow r) { e.Handled = true; await OpenInEditorAsync(r.Id); }
        };
        SizeChanged += (_, _) => UpdateScoutSide();
        ScoutMyClub.ToolTip = string.IsNullOrEmpty(_settings.MyClub) ? "Сначала укажите свой клуб в редакторе (блок «Трансфер»)" : "Мой клуб: " + _settings.MyClub;
        ShowScoutCard(null);
        UpdateScoutSide();
    }

    /// <summary>Быстрая карточка справа — только когда база загружена и окно достаточно широкое.</summary>
    private void UpdateScoutSide() =>
        ScoutSideCol.Width = new GridLength(_scoutAll == null || ActualWidth < 1250 ? 0 : 312);

    private static string RoleTitle(string r) => r switch
    {
        "В" => "Вратарь", "З" => "Защитник", "КЗ" => "Крайний защитник", "ОП" => "Опорный полузащитник",
        "П" => "Полузащитник", "АП" => "Атакующий полузащитник", "НП" => "Нападающий", _ => r
    };

    private void QueueScoutFilter()
    {
        _scoutFilterTimer.Stop();
        _scoutFilterTimer.Start();
    }

    private void ScoutFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is TextBlock hint) hint.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueScoutFilter();
    }

    private void ScoutReset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var tb in new[] { ScoutQuery, ScoutClub, ScoutAgeMin, ScoutAgeMax, ScoutCaMin, ScoutPaMin }) tb.Text = "";
        foreach (var c in ScoutRoles.Children.OfType<ToggleButton>()) c.IsChecked = false;
        ScoutMyClub.IsChecked = false;
        ScoutWomen.IsChecked = false;
        if (ScoutList.Items.Count > 0) { _fillingLists = true; ScoutList.SelectedIndex = 0; _fillingLists = false; }
        ApplyScoutFilter();
    }

    // ---------- списки из игры ----------

    private List<ShortlistDto> _lists = new();
    private HashSet<string>? _listIds;
    private string _listName = "";
    private bool _fillingLists;

    private void FillScoutLists(List<ShortlistDto> lists)
    {
        var prev = (ScoutList.SelectedItem as ComboBoxItem)?.Tag as string;
        _lists = lists;
        _fillingLists = true;
        ScoutList.Items.Clear();
        ScoutList.Items.Add(new ComboBoxItem { Content = "Все игроки", Tag = "" });
        for (int i = 0; i < lists.Count; i++)
        {
            var l = lists[i];
            ScoutList.Items.Add(new ComboBoxItem { Content = $"{l.Name}  ·  {l.Ids.Count}", Tag = ListKey(l, i) });
        }
        int sel = 0;
        for (int i = 1; i < ScoutList.Items.Count; i++)
            if (prev != null && prev.Length > 0 && (string)((ComboBoxItem)ScoutList.Items[i]).Tag == prev) sel = i;
        ScoutList.SelectedIndex = sel;
        ScoutList.IsEnabled = true;
        ScoutListRefresh.IsEnabled = true;
        ScoutList.ToolTip = lists.Count == 0
            ? "В игре не найдено ни одного списка игроков (Селекция → Списки)"
            : "Игроки из ваших списков в игре (Селекция → Списки)";
        _fillingLists = false;
    }

    private static string ListKey(ShortlistDto l, int i) => $"{l.Kind}|{l.Name}|{i}";

    private ShortlistDto? SelectedList()
    {
        int i = ScoutList.SelectedIndex - 1;
        return i >= 0 && i < _lists.Count ? _lists[i] : null;
    }

    private void ScoutList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingLists) return;
        ApplyScoutFilter();
    }

    private async void ScoutListRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        ScoutListRefresh.IsEnabled = false;
        try
        {
            var res = await _client.GetShortlistsAsync(conn);
            if (res != null) { FillScoutLists(res.Lists); ApplyScoutFilter(); }
        }
        catch (Exception ex)
        {
            Updater.Log("Скаут: списки — " + ex.Message);
            ScoutCount.Text = "Не удалось перечитать списки: " + ex.Message;
        }
        finally { ScoutListRefresh.IsEnabled = true; }
    }

    private void ScoutGoToGame_Click(object sender, RoutedEventArgs e) => ShowPage("PageGame");

    private async void ScoutLoad_Click(object sender, RoutedEventArgs e) => await LoadScoutAsync();

    private async Task LoadScoutAsync()
    {
        if (_scoutLoading) return;
        Updater.Log($"Скаут: загрузка базы (плагин {(_status != null ? "на связи" : "не ответил на последнюю проверку")})");
        // Не ждём фоновую проверку связи: она идёт раз в 2 с и сразу после запуска может ещё не ответить.
        // Сам запрос базы скажет, если игры нет.
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn)
        {
            ScoutSummary.Text = "Нет связи с игрой. Запустите FM27, загрузите сейв и подождите, пока внизу загорится «Плагин: на связи».";
            ScoutEmpty.Visibility = Visibility.Visible;
            return;
        }
        _scoutLoading = true;
        ScoutLoadBtn.IsEnabled = false;
        ScoutProgress.Visibility = Visibility.Visible;
        ScoutSummary.Text = "Читаю базу из памяти игры… Первый раз это занимает до минуты.";
        try
        {
            var res = await _client.LoadScoutAsync(conn) ?? throw new InvalidOperationException("пустой ответ");
            _attrKeys = res.AttributeKeys.ToArray();
            _attrNames = res.AttributeNames.ToArray();
            _attrGroups = res.AttributeGroups.ToArray();
            var rows = await Task.Run(() => res.Players.Select(ScoutRow.From).ToList());
            _scoutAll = rows;
            _scoutLoadedAt = DateTime.Now.ToString("HH:mm");
            BuildScoutColumns();
            _scoutView = new ListCollectionView(rows) { Filter = ScoutPredicate };
            _scoutView.CustomSort = new ScoutComparer((a, b) => a.Ca.CompareTo(b.Ca), desc: true);
            ScoutGrid.ItemsSource = _scoutView;
            ScoutGrid.SelectedIndex = -1;
            FillScoutLists(res.Lists);
            ApplyScoutFilter();
            foreach (var c in ScoutGrid.Columns) c.SortDirection = (string)c.Header == "CA" ? ListSortDirection.Descending : null;
            ScoutEmpty.Visibility = Visibility.Collapsed;
            UpdateScoutSide();
            ScoutLoadBtnText.Text = "Обновить базу";
            ScoutSummary.Text = $"{rows.Count:N0} игроков · дата в игре {res.GameDate} · прочитано за {res.ElapsedMs / 1000.0:0.0} с в {_scoutLoadedAt}";
            DotSave.Fill = Green;
            StSave.Text = $"База: {rows.Count:N0} игроков ({_scoutLoadedAt})";
            UpdateScoutCount();
        }
        catch (Exception ex)
        {
            Updater.Log("Скаут: ошибка загрузки — " + ex.Message);
            ScoutSummary.Text = ex is System.Net.Http.HttpRequestException or TaskCanceledException
                ? "Игра не отвечает. Убедитесь, что FM27 запущена и сейв загружен, и нажмите ещё раз."
                : "Не удалось прочитать базу: " + ex.Message;
        }
        finally
        {
            _scoutLoading = false;
            ScoutLoadBtn.IsEnabled = true;
            ScoutProgress.Visibility = Visibility.Collapsed;
        }
    }

    // ---------- столбцы ----------

    private DataGridTextColumn TextCol(string header, string path, double width, string sortKey, bool right = false, Brush? fg = null, IValueConverter? conv = null, string? tip = null)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(System.Windows.Documents.Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular));
        if (right) style.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Right));
        if (fg != null) style.Setters.Add(new Setter(TextBlock.ForegroundProperty, fg));
        if (conv != null) style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding(path) { Converter = conv }));
        var col = new DataGridTextColumn
        {
            Header = header, Binding = new Binding(path), Width = new DataGridLength(width), MinWidth = width, SortMemberPath = sortKey,
            ElementStyle = style, CanUserSort = true
        };
        if (tip != null)
        {
            var hs = new Style(typeof(DataGridColumnHeader), (Style)FindResource("ScoutHeader"));
            hs.Setters.Add(new Setter(ToolTipProperty, tip));
            col.HeaderStyle = hs;
        }
        return col;
    }

    private void BuildScoutColumns()
    {
        ScoutGrid.Columns.Clear();
        _attrColumns.Clear();
        var muted = (Brush)FindResource("Muted");
        var nameCol = TextCol("Игрок", "Name", 190, "Name");
        ((Style)nameCol.ElementStyle).Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
        ScoutGrid.Columns.Add(nameCol);
        ScoutGrid.Columns.Add(TextCol("Возр.", "Age", 56, "Age", right: true));
        _clubCol = TextCol("Клуб", "Club", 140, "Club", fg: muted);
        _clubCol.MinWidth = 110;
        ScoutGrid.Columns.Add(_clubCol);
        ScoutGrid.Columns.Add(TextCol("Позиции", "Pos", 120, "Pos"));
        ScoutGrid.Columns.Add(TextCol("CA", "Ca", 52, "Ca", right: true, conv: new AbilityBrushConverter(), tip: "Текущие способности"));
        ScoutGrid.Columns.Add(TextCol("PA", "Pa", 52, "Pa", right: true, conv: new AbilityBrushConverter(), tip: "Потенциал"));
        _infoColumns.Clear();
        _infoColumns.Add(TextCol("Зарплата", "WageText", 80, "Wage", right: true, fg: muted, tip: "£ в неделю"));
        _infoColumns.Add(TextCol("Контракт", "Until", 90, "Until", fg: muted, tip: "Контракт до"));
        _infoColumns.Add(TextCol("Форма", "Cond", 62, "Cond", right: true, tip: "Физическая форма, %"));
        foreach (var c in _infoColumns) ScoutGrid.Columns.Add(c);
        for (int i = 0; i < _attrKeys.Length; i++)
        {
            var key = _attrKeys[i];
            var col = TextCol(AttrShort.TryGetValue(key, out var s) ? s : _attrNames[i], $"D[{i}]", 46, "A" + i, right: true,
                conv: new AttrBrushConverter(), tip: _attrNames[i]);
            col.Visibility = Visibility.Collapsed;
            _attrColumns.Add(col);
            ScoutGrid.Columns.Add(col);
        }
        ShowAttrGroup();
    }

    private void ShowAttrGroup()
    {
        // В группах атрибутов прячем зарплату/контракт/форму, чтобы атрибуты стояли рядом с CA/PA без прокрутки вбок
        bool basic = _scoutGroup == "Основное";
        foreach (var c in _infoColumns) c.Visibility = basic ? Visibility.Visible : Visibility.Collapsed;
        // «Клуб» растягивается только в «Основном»; с атрибутами — фиксированный, а лишнее уходит в прокрутку вбок
        if (_clubCol != null) _clubCol.Width = basic ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(140);
        for (int i = 0; i < _attrColumns.Count; i++)
        {
            var g = _attrGroups[i];
            bool show = _scoutGroup == g || (_scoutGroup == "Скрытые" && g == "Ноги");
            _attrColumns[i].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ScoutGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_scoutView == null) return;
        var col = e.Column;
        // Числа — по умолчанию по убыванию (лучшие сверху), текст — по возрастанию
        bool numeric = col.SortMemberPath is not ("Name" or "Club" or "Pos" or "Until");
        var dir = col.SortDirection switch
        {
            null => numeric ? ListSortDirection.Descending : ListSortDirection.Ascending,
            ListSortDirection.Ascending => ListSortDirection.Descending,
            _ => ListSortDirection.Ascending
        };
        Func<ScoutRow, ScoutRow, int> cmp = col.SortMemberPath switch
        {
            "Name" => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
            "Club" => (a, b) => string.Compare(a.Club, b.Club, StringComparison.CurrentCultureIgnoreCase),
            "Pos" => (a, b) => string.CompareOrdinal(a.Pos, b.Pos),
            "Age" => (a, b) => a.Age.CompareTo(b.Age),
            "Ca" => (a, b) => a.Ca.CompareTo(b.Ca),
            "Pa" => (a, b) => a.Pa.CompareTo(b.Pa),
            "Wage" => (a, b) => a.Wage.CompareTo(b.Wage),
            "Until" => (a, b) => a.UntilKey.CompareTo(b.UntilKey),
            "Cond" => (a, b) => a.Cond.CompareTo(b.Cond),
            var p when p.StartsWith("A") && int.TryParse(p[1..], out var i) => (a, b) => Raw(a, i).CompareTo(Raw(b, i)),
            _ => (a, b) => 0
        };
        foreach (var c in ScoutGrid.Columns) if (c != col) c.SortDirection = null;
        col.SortDirection = dir;
        using (_scoutView.DeferRefresh())
            _scoutView.CustomSort = new ScoutComparer(cmp, dir == ListSortDirection.Descending);
    }

    private static int Raw(ScoutRow r, int i) => i < r.Raw.Length ? r.Raw[i] : 0;

    // ---------- фильтр ----------

    private static int ParseInt(TextBox tb, int def) => int.TryParse(tb.Text.Trim(), out var v) ? v : def;

    private string[] _qVariants = Array.Empty<string>();
    private string[] _clubVariants = Array.Empty<string>();
    private int _ageMin, _ageMax = 99, _caMin, _paMin, _roleMask;
    private bool _onlyMine, _women;
    private string _myClubNorm = "";

    private void ApplyScoutFilter()
    {
        if (_scoutView == null) return;
        _qVariants = ScoutRow.QueryVariants(ScoutQuery.Text);
        _clubVariants = ScoutRow.QueryVariants(ScoutClub.Text);
        _ageMin = ParseInt(ScoutAgeMin, 0);
        _ageMax = ParseInt(ScoutAgeMax, 99);
        _caMin = ParseInt(ScoutCaMin, 0);
        _paMin = ParseInt(ScoutPaMin, 0);
        _roleMask = 0;
        foreach (var c in ScoutRoles.Children.OfType<ToggleButton>())
            if (c.IsChecked == true) _roleMask |= RoleBits[(string)c.Tag];
        _onlyMine = ScoutMyClub.IsChecked == true;
        _women = ScoutWomen.IsChecked == true;
        var list = SelectedList();
        _listIds = list == null ? null : new HashSet<string>(list.Ids, StringComparer.OrdinalIgnoreCase);
        _listName = list?.Name ?? "";
        _myClubNorm = ScoutRow.Normalize((_settings.MyClub ?? "").Replace(" (жен.)", ""));
        _scoutView.Refresh();
        UpdateScoutCount();
        SelectFirstIfHidden();
    }

    /// <summary>Если выделенный игрок скрыт фильтром (или ещё никто не выделен) — выделяем первую строку.</summary>
    private void SelectFirstIfHidden()
    {
        if (_scoutView == null) return;
        if (ScoutGrid.SelectedItem is ScoutRow r && ScoutPredicate(r)) return;
        if (_scoutView.Count > 0)
        {
            ScoutGrid.SelectedIndex = 0;
            ScoutGrid.ScrollIntoView(ScoutGrid.SelectedItem);
        }
        else ShowScoutCard(null);
    }

    private bool ScoutPredicate(object o)
    {
        if (o is not ScoutRow r) return false;
        if (_listIds != null) { if (!_listIds.Contains(r.Id)) return false; }
        else if (r.Women != _women) return false;
        if (r.Age < _ageMin || r.Age > _ageMax) return false;
        if (r.Ca < _caMin) return false;
        if (_paMin > 0 && (r.Pa > 0 ? r.Pa : 0) < _paMin) return false;
        if (_roleMask != 0 && (r.PosMask & _roleMask) == 0) return false;
        if (_onlyMine && (_myClubNorm.Length == 0 || r.ClubNorm != _myClubNorm)) return false;
        if (_qVariants.Length > 0 && !_qVariants.Any(q => r.NameNorm.Contains(q))) return false;
        if (_clubVariants.Length > 0 && !_clubVariants.Any(q => r.ClubNorm.Contains(q))) return false;
        return true;
    }

    private void UpdateScoutCount()
    {
        if (_scoutView == null || _scoutAll == null) { ScoutCount.Text = ""; return; }
        var scope = _listIds == null ? $"из {_scoutAll.Count:N0}" : $"из списка «{_listName}» ({_listIds.Count:N0})";
        ScoutCount.Text = $"Показано {_scoutView.Count:N0} {scope}. Клик по заголовку — сортировка, двойной клик или Enter — открыть в редакторе.";
    }

    // ---------- быстрая карточка справа ----------

    private void ShowScoutCard(ScoutRow? r)
    {
        ScoutCard.Children.Clear();
        var muted = (Brush)FindResource("Muted");
        if (r == null)
        {
            ScoutCard.Children.Add(new TextBlock { Text = "Выберите игрока в таблице", Style = (Style)FindResource("H2") });
            ScoutCard.Children.Add(new TextBlock { Text = "Здесь появятся его атрибуты и быстрые действия.", Foreground = muted });
            return;
        }
        ScoutCard.Children.Add(new TextBlock { Text = r.Name, FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 20, FontWeight = FontWeights.SemiBold });
        ScoutCard.Children.Add(new TextBlock { Text = $"{(string.IsNullOrEmpty(r.Club) ? "Свободный агент" : r.Club)}  ·  {r.Age} лет", Foreground = muted, Margin = new Thickness(0, 2, 0, 2) });
        ScoutCard.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(r.Pos) ? "—" : r.Pos, Margin = new Thickness(0, 0, 0, 12) });

        var stats = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 14) };
        stats.Children.Add(Stat("CA", r.Ca.ToString(), AbilityBrushConverter.For(r.Ca)));
        stats.Children.Add(Stat("PA", r.Pa.ToString(), AbilityBrushConverter.For(r.Pa)));
        stats.Children.Add(Stat("Форма", r.Cond + "%", (Brush)FindResource("Text")));
        ScoutCard.Children.Add(stats);

        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var open = new Button { Style = (Style)FindResource("PrimaryBtn"), Content = IconText("", "Открыть в редакторе") };
        open.Click += async (_, _) => await OpenInEditorAsync(r.Id);
        var mine = new Button { Style = (Style)FindResource("Btn"), Content = IconText("", "В мой клуб") };
        mine.Click += async (_, _) => await ScoutTransferToMineAsync(r);
        actions.Children.Add(open);
        actions.Children.Add(mine);
        ScoutCard.Children.Add(actions);
        ScoutCardStatus = new TextBlock { Foreground = muted, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        ScoutCard.Children.Add(ScoutCardStatus);

        // Атрибуты: вратарю — вратарские, остальным — техника; плюс психология и физика
        bool gk = (r.PosMask & 1) != 0;
        foreach (var g in new[] { gk ? "Вратарские" : "Техника", "Психология", "Физика" })
        {
            ScoutCard.Children.Add(new TextBlock { Text = g, Style = (Style)FindResource("Overline"), Margin = new Thickness(0, 6, 0, 4) });
            for (int i = 0; i < _attrGroups.Length && i < r.D.Length; i++)
            {
                if (_attrGroups[i] != g) continue;
                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                row.Children.Add(new TextBlock { Text = _attrNames[i], Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
                var brush = AttrBrushConverter.For(r.D[i]);
                var track = new Border { Background = (Brush)FindResource("Line"), CornerRadius = new CornerRadius(2), Height = 4, VerticalAlignment = VerticalAlignment.Center };
                var fill = new Border { Background = brush, CornerRadius = new CornerRadius(2), Height = 4, HorizontalAlignment = HorizontalAlignment.Left, Width = 70.0 * r.D[i] / 20 };
                var bar = new Grid(); bar.Children.Add(track); bar.Children.Add(fill);
                Grid.SetColumn(bar, 1);
                row.Children.Add(bar);
                var num = new TextBlock { Text = r.D[i].ToString(), Foreground = brush, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
                System.Windows.Documents.Typography.SetNumeralAlignment(num, FontNumeralAlignment.Tabular);
                Grid.SetColumn(num, 2);
                row.Children.Add(num);
                ScoutCard.Children.Add(row);
            }
        }
    }

    private TextBlock? ScoutCardStatus;

    private UIElement Stat(string label, string value, Brush color)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Overline"), Margin = new Thickness(0) });
        var v = new TextBlock { Text = value, Foreground = color, FontSize = 22, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont") };
        System.Windows.Documents.Typography.SetNumeralAlignment(v, FontNumeralAlignment.Tabular);
        sp.Children.Add(v);
        return sp;
    }

    /// <summary>Кнопка «иконка + текст» из шрифта Segoe Fluent Icons.</summary>
    internal StackPanel IconText(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 13, Margin = new Thickness(0, 0, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap });
        return sp;
    }

    private async Task OpenInEditorAsync(string id)
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        try
        {
            var p = await _client.GetPlayerAsync(conn, id);
            if (p == null) return;
            ShowPage("PagePlayers");
            var brief = new PlayerBriefDto { Id = p.Id, Name = $"{p.FirstName} {p.LastName}".Trim(), Club = p.Club, Ca = p.Ca, Pa = p.Pa,
                                             BirthDate = p.BirthDate, IsStaff = p.IsStaff, Kind = p.IsStaff ? "Персонал" : "Игрок" };
            PlayerSearchBox.Text = brief.Name;
            PlayersList.SelectionChanged -= PlayersList_SelectionChanged;
            PlayersList.ItemsSource = new List<PlayerBriefDto> { brief };
            PlayersList.SelectedIndex = 0;
            PlayersList.SelectionChanged += PlayersList_SelectionChanged;
            ShowPlayerCard(p);
        }
        catch (Exception ex)
        {
            if (ScoutCardStatus != null) ScoutCardStatus.Text = "Не удалось открыть: " + ex.Message;
        }
    }

    private async Task ScoutTransferToMineAsync(ScoutRow r)
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        void Report(string s) { if (ScoutCardStatus != null) ScoutCardStatus.Text = s; }
        try
        {
            var p = await _client.GetPlayerAsync(conn, r.Id);
            if (p == null) { Report("Игрок не найден в памяти — обновите базу."); return; }
            var newClub = await TransferToMyClubAsync(p, Report);
            if (newClub != null)
            {
                r.Club = newClub;
                r.ClubNorm = ScoutRow.Normalize(newClub);
                _scoutView?.Refresh();
            }
        }
        catch (Exception ex) { Report("Ошибка: " + ex.Message); }
    }
}
