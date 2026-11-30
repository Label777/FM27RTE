using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FM27RTE.Core;
using FM27RTE.Shared;
using Microsoft.Win32;

namespace FM27RTE.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly RteClient _client = new();
    private readonly Installer _installer = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(15) };
    private StatusDto? _status;
    private UpdateInfo? _update;
    private bool _busy;

    private static readonly Brush Green = AttrBrushConverter.Frozen("#46C38B");
    private static readonly Brush Yellow = AttrBrushConverter.Frozen("#E0A93B");
    private static readonly Brush Red = AttrBrushConverter.Frozen("#E5484D");

    public MainWindow()
    {
        InitializeComponent();
        // Окно не больше рабочей области экрана: иначе строка статуса уходит под панель задач
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, work.Width - 24);
        Height = Math.Min(Height, work.Height - 24);
        VersionText.Text = "версия " + UpdateChecker.Current.ToString(3);
        InitScout();

        if (string.IsNullOrEmpty(_settings.GamePath))
        {
            var found = GameLocator.FindAll().FirstOrDefault();
            if (found != null) SetGamePath(found.Path, found.Source);
        }
        UpdateGameText();

        var args = Environment.GetCommandLineArgs();
        bool updateFailed = false;
        int updIdx = Array.IndexOf(args, "--updated"), failIdx = Array.IndexOf(args, "--update-failed");
        string? wanted = updIdx >= 0 && updIdx + 1 < args.Length ? args[updIdx + 1]
                       : failIdx >= 0 && failIdx + 1 < args.Length ? args[failIdx + 1] : null;
        if (wanted != null)
        {
            // Защита от цикла: если после «обновления» версия не выросла, второй раз сами не ставим.
            updateFailed = failIdx >= 0 || (Version.TryParse(wanted, out var w) && UpdateChecker.Current < UpdateChecker.Normalize(w));
            if (updateFailed)
            {
                UpdateText.Text = $"Не удалось обновиться до {wanted}: файлы программы заняты. Закройте все окна FM27RTE и нажмите «Обновить сейчас». Подробности — update.log в папке программы.";
                Updater.Log($"Обновление до {wanted} не применилось — автоустановка в этой сессии отключена");
            }
            else
            {
                VersionText.Text += " — обновлено ✓";
                UpdateText.Text = $"Программа обновлена до версии {UpdateChecker.Current.ToString(3)}.";
            }
        }
        AutoUpdateBox.IsChecked = _settings.AutoUpdate;

        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        _timer.Start();
        _ = RefreshStatusAsync();
        if (_settings.AutoUpdate) _ = CheckAndUpdateAsync(manual: false, autoInstall: !updateFailed);
        // Пока программа открыта, раз в 15 минут проверяем, не вышла ли новая версия, и показываем кнопку.
        _updateTimer.Tick += async (_, _) => await CheckAndUpdateAsync(manual: false);
        _updateTimer.Start();
    }

    private string? Game => _settings.GamePath;

    // ---------- навигация ----------
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string target) ShowPage(target);
    }

    /// <summary>Показать страницу: подсветить пункт меню и плавно проявить содержимое (если система не просит меньше анимаций).</summary>
    private void ShowPage(string target)
    {
        FrameworkElement? shown = null;
        foreach (var page in new FrameworkElement[] { PageScout, PageGame, PageInstall, PageResearch, PagePlayers, PageJournal, PageConsole, PageUpdates })
        {
            bool on = page.Name == target;
            if (on && page.Visibility != Visibility.Visible) shown = page;
            page.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var nav in new RadioButton[] { NavScout, NavPlayers, NavJournal, NavGame, NavInstall, NavUpdates, NavResearch, NavConsole })
            nav.IsChecked = (string)nav.Tag == target;
        if (shown != null && SystemParameters.ClientAreaAnimation)
        {
            var move = new TranslateTransform(0, 8);
            shown.RenderTransform = move;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(180);
            shown.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(8, 0, dur) { EasingFunction = ease });
        }
        if (target == "PageResearch") _ = LoadResearchAsync(quiet: true);
        if (target == "PageJournal") _ = LoadJournalAsync();
    }

    // ---------- статус ----------
    private bool _refreshing;
    private string _lastPlugMsg = "";

    private async Task RefreshStatusAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try { await RefreshStatusCoreAsync(); }
        finally { _refreshing = false; }
    }

    private async Task RefreshStatusCoreAsync()
    {
        bool running = RteClient.IsGameRunning(Game);

        // Пытаемся достучаться до плагина всегда, когда есть его конфиг:
        // определение процесса игры может ошибаться, а ответ плагина — нет.
        _status = null;
        if (Game != null && RteClient.ReadConnection(Game) is { } conn)
            _status = await _client.GetStatusAsync(conn);
        if (_status != null) running = true;

        DotGame.Fill = running ? Green : Red;
        StGame.Text = Game == null ? "Игра: папка не выбрана" : running ? "Игра: запущена" : "Игра: не запущена";

        if (_status != null)
        {
            DotPlugin.Fill = Green;
            StPlugin.Text = $"Плагин: на связи (v{_status.PluginVersion})";
        }
        else
        {
            DotPlugin.Fill = running ? Yellow : Red;
            StPlugin.Text = "Плагин: нет связи";
        }

        // Плагин в игре обновляем сами: логику — сразу (игра подхватит её без перезапуска),
        // загрузчик — когда игра закрыта.
        if (Game != null && !_busy)
        {
            if ((Updater.TryUpdatePlugin(Game, running, out var plugMsg) || plugMsg.Length > 0) && plugMsg != _lastPlugMsg)
            {
                PluginUpdateText.Text = plugMsg;
                Updater.Log(plugMsg);
                _lastPlugMsg = plugMsg;
            }
            else if (running && Updater.HostUpdatePending(Game))
                PluginUpdateText.Text = "Новый загрузчик плагина установится, когда вы закроете игру (функции уже обновлены).";
        }

        InstallBtn.IsEnabled = UninstallBtn.IsEnabled = !_busy && Game != null && !running;
        RunResearchBtn.IsEnabled = _status == null || !_status.ResearchRunning;
        ConnectionHint.Text = _status != null ? "" : "Нет связи с плагином: " + Diagnose(running);
        UpdateGameDetails(running);
    }

    /// <summary>Объясняет простыми словами, почему нет связи с плагином.</summary>
    private string Diagnose(bool running)
    {
        if (Game == null) return "не выбрана папка игры (раздел «Игра»).";
        if (!Installer.IsBepInExInstalled(Game)) return "BepInEx не установлен — нажмите «Установка» → «Установить в игру».";
        if (!Installer.IsPluginInstalled(Game)) return "плагин не установлен — нажмите «Установка» → «Установить в игру».";
        if (!running) return "игра не запущена (или не опознана). Запустите игру и дождитесь главного меню.";
        if (!Installer.IsInteropGenerated(Game))
            return "BepInEx ещё готовит interop-сборки (первый запуск долгий) или не смог запуститься в этой версии игры. " +
                   "Подождите пару минут; если не помогло — нажмите «Собрать архив для отправки» и пришлите его.";
        if (RteClient.ReadConnection(Game) == null)
            return "BepInEx запустился, но плагин FM27 RTE не загрузился (нет его конфига). " +
                   "Нажмите «Собрать архив для отправки» и пришлите архив — в логе будет причина.";
        return "плагин загрузился, но не отвечает (возможно, занят порт). " +
               "Нажмите «Собрать архив для отправки» и пришлите архив.";
    }

    private void UpdateGameDetails(bool running)
    {
        if (Game == null) { GameDetails.Text = ""; return; }
        var sb = new StringBuilder();
        sb.AppendLine($"BepInEx установлен:        {YesNo(Installer.IsBepInExInstalled(Game))}");
        sb.AppendLine($"Interop-сборки созданы:    {YesNo(Installer.IsInteropGenerated(Game))}");
        sb.AppendLine($"Плагин FM27 RTE:           {YesNo(Installer.IsPluginInstalled(Game))}");
        sb.AppendLine($"Игра запущена:             {YesNo(running)}");
        if (_status != null)
        {
            sb.AppendLine($"Версия игры:               {_status.GameVersion} ({_status.GameExe})");
            sb.AppendLine($"BepInEx:                   {_status.BepInExVersion}");
            sb.AppendLine($"Сообщение плагина:         {_status.Message}");
        }
        GameDetails.Text = sb.ToString();
    }

    private static string YesNo(bool b) => b ? "да" : "нет";

    // ---------- папка игры ----------
    private void SetGamePath(string path, string source)
    {
        _settings.GamePath = path;
        _settings.Save();
        GameCheckText.Text = $"{GameLocator.Validate(path).Message} ({source})";
        UpdateGameText();
    }

    private void UpdateGameText() => GamePathText.Text = Game ?? "Не выбрана";

    private void FindGame_Click(object sender, RoutedEventArgs e)
    {
        var all = GameLocator.FindAll();
        if (all.Count == 0)
        {
            GameCheckText.Text = "Автоматически не нашёл. Нажмите «Выбрать папку вручную».";
            return;
        }
        SetGamePath(all[0].Path, all[0].Source);
        if (all.Count > 1)
            GameCheckText.Text += $" Найдено установок: {all.Count}, выбрана первая.";
    }

    private void PickGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Папка Football Manager 2027 (где лежит exe игры)" };
        if (dlg.ShowDialog(this) != true) return;
        var v = GameLocator.Validate(dlg.FolderName);
        if (!v.Ok)
        {
            GameCheckText.Text = v.Message;
            return;
        }
        SetGamePath(dlg.FolderName, "вручную");
    }

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(Game);

    // ---------- установка ----------
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null) return;
        _busy = true;
        InstallLog.Clear();
        var log = new Progress<string>(Log);
        try
        {
            var pluginSrc = Path.Combine(AppContext.BaseDirectory, "plugin");
            await _installer.InstallAsync(Game, pluginSrc, _settings.BepInExUrl, log);
            Log("Готово.");
        }
        catch (Exception ex)
        {
            Log("ОШИБКА: " + ex.Message);
        }
        finally
        {
            _busy = false;
            await RefreshStatusAsync();
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null) return;
        if (MessageBox.Show(this, "Удалить FM27 RTE из игры?", "FM27 RTE", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        InstallLog.Clear();
        try { _installer.Uninstall(Game, new Progress<string>(Log)); Log("Готово."); }
        catch (Exception ex) { Log("ОШИБКА: " + ex.Message); }
        await RefreshStatusAsync();
    }

    private void OpenBepLog_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null) return;
        var p = Path.Combine(Game, "BepInEx", "LogOutput.log");
        if (File.Exists(p)) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
        else Log("Лога пока нет — он появится после запуска игры с BepInEx.");
    }

    private void Log(string line) => InstallLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");

    // ---------- исследование ----------
    private async void RunResearch_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null || _status == null || RteClient.ReadConnection(Game) is not { } conn)
        {
            ResearchInfo.Text = "Не могу запустить: нет связи с плагином. " + Diagnose(RteClient.IsGameRunning(Game));
            return;
        }
        string? err;
        try { err = await _client.RunResearchAsync(conn); }
        catch (Exception ex) { err = "плагин не ответил: " + ex.Message; }
        ResearchInfo.Text = err ?? "Исследование запущено: классы игры и схема данных. Обычно это занимает до минуты…";
        if (err != null) return;
        for (int i = 0; i < 120; i++)
        {
            await Task.Delay(1000);
            var st = await _client.GetStatusAsync(conn);
            if (st is { ResearchRunning: false }) break;
        }
        await LoadResearchAsync(quiet: false);
    }

    private async void LoadResearch_Click(object sender, RoutedEventArgs e) => await LoadResearchAsync(quiet: false);

    // ---------- игроки ----------
    private bool _searching;

    private async void PlayerSearch_Click(object sender, RoutedEventArgs e) => await SearchPlayersAsync(rebuild: false);
    private async void PlayerRebuild_Click(object sender, RoutedEventArgs e) => await SearchPlayersAsync(rebuild: true);

    private string SearchKind => KindStaff.IsChecked == true ? "staff" : KindPlayers.IsChecked == true ? "players" : "all";

    private async void Kind_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (PlayerSearchBox.Text.Trim().Length >= 2) await SearchPlayersAsync(rebuild: false);
    }

    private async void PlayerSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) await SearchPlayersAsync(rebuild: false);
    }

    private async Task SearchPlayersAsync(bool rebuild)
    {
        if (_searching) return;
        if (Game == null || _status == null || RteClient.ReadConnection(Game) is not { } conn)
        {
            PlayerSearchInfo.Text = "Нет связи с плагином. " + Diagnose(RteClient.IsGameRunning(Game));
            return;
        }
        var q = PlayerSearchBox.Text.Trim();
        if (q.Length < 2 && !rebuild)
        {
            PlayerSearchInfo.Text = "Введите хотя бы 2 буквы.";
            return;
        }
        _searching = true;
        PlayerSearchInfo.Text = rebuild ? "Обновляю список игроков из памяти игры…" : "Ищу… (первый поиск строит список игроков — пару секунд)";
        try
        {
            var res = await _client.SearchPlayersAsync(conn, q, rebuild, SearchKind);
            if (res == null) { PlayerSearchInfo.Text = "Плагин не ответил."; return; }
            PlayersList.ItemsSource = res.Players;
            // Один результат — сразу открываем карточку; иначе перечитываем открытого игрока, если он есть в списке.
            var again = _card != null ? res.Players.FirstOrDefault(x => x.Id == _card.Id) : null;
            if (res.Players.Count == 1) PlayersList.SelectedIndex = 0;
            else if (again != null) PlayersList.SelectedItem = again;
            PlayerSearchInfo.Text = q.Length == 0
                ? $"Список обновлён: {res.Indexed:N0} человек ({res.IndexSeconds} с)."
                : $"Найдено: {res.Total:N0}{(res.Total > res.Players.Count ? $", показаны первые {res.Players.Count}" : "")}. Людей в базе: {res.Indexed:N0}.";
        }
        catch (Exception ex)
        {
            PlayerSearchInfo.Text = "Ошибка поиска: " + ex.Message;
        }
        finally
        {
            _searching = false;
        }
    }

    private async void PlayersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlayersList.SelectedItem is not PlayerBriefDto brief) return;
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        try
        {
            var p = await _client.GetPlayerAsync(conn, brief.Id);
            if (p != null) ShowPlayerCard(p);
        }
        catch (Exception ex)
        {
            PlayerCard.Children.Clear();
            PlayerCard.Children.Add(new TextBlock { Text = "Не удалось прочитать игрока: " + ex.Message, Foreground = Red });
        }
    }

    // ---------- карточка с редактированием ----------
    private PlayerDto? _card;
    private readonly Dictionary<string, (TextBox box, string original)> _fields = new();
    private TextBlock? _cardStatus;
    private bool _backupAsked;

    private TextBox FieldBox(string field, string value, double width)
    {
        var tb = new TextBox
        {
            Text = value, Width = width, Padding = new Thickness(6, 3, 6, 3), HorizontalContentAlignment = HorizontalAlignment.Right
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.TextChanged += (_, _) =>
        {
            bool changed = _fields.TryGetValue(field, out var f) && tb.Text.Trim() != f.original;
            // изменённое поле — янтарная рамка, как у главных действий
            tb.BorderBrush = changed ? (Brush)FindResource("Accent") : (Brush)FindResource("LineStrong");
        };
        _fields[field] = (tb, value);
        return tb;
    }

    private void ShowPlayerCard(PlayerDto p, string? status = null)
    {
        _card = p;
        _fields.Clear();
        PlayerCard.Children.Clear();
        var muted = (Brush)FindResource("Muted");
        PlayerCard.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(p.CommonName) ? $"{p.FirstName} {p.LastName}".Trim() : p.CommonName, FontSize = 24, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrEmpty(p.FullName))
            PlayerCard.Children.Add(new TextBlock { Text = p.FullName, Foreground = muted });
        PlayerCard.Children.Add(new TextBlock { Text = p.Club, FontSize = 16, Margin = new Thickness(0, 4, 0, 8) });

        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var apply = new Button { Content = IconText("\uE74E", "Применить изменения"), Style = (Style)FindResource("PrimaryBtn") };
        apply.Click += async (_, _) => await ApplyCardAsync();
        var reset = new Button { Content = IconText("\uE7A7", "Сбросить ввод"), Style = (Style)FindResource("Btn") };
        reset.Click += (_, _) => { if (_card != null) ShowPlayerCard(_card); };
        buttons.Children.Add(apply);
        buttons.Children.Add(reset);
        PlayerCard.Children.Add(buttons);
        _cardStatus = new TextBlock { Text = status ?? "Измените значения (поле подсветится) и нажмите «Применить изменения».", Foreground = muted, Margin = new Thickness(0, 0, 0, 10) };
        PlayerCard.Children.Add(_cardStatus);

        void Row(string label, UIElement value)
        {
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Foreground = muted, VerticalAlignment = VerticalAlignment.Center });
            if (value is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(value, 1);
            g.Children.Add(value);
            PlayerCard.Children.Add(g);
        }
        void Info(string label, string value) { if (!string.IsNullOrEmpty(value)) Row(label, new TextBlock { Text = value }); }

        Info("Тип", p.IsStaff ? "Персонал" : "Игрок");

        TextBox NameBox(string field, string value)
        {
            var tb = FieldBox(field, value, 240);
            tb.HorizontalContentAlignment = HorizontalAlignment.Left;
            return tb;
        }
        Row("Имя", NameBox("first_name", p.FirstName));
        Row("Фамилия", NameBox("last_name", p.LastName));
        if (!p.IsStaff)
        {
            var common = NameBox("common_name", p.CommonName ?? "");
            common.ToolTip = "Любой текст. Игра показывает его вместо имени и фамилии. Пусто — показывать имя и фамилию.";
            Row("Известен как", common);
        }
        if (!string.IsNullOrEmpty(p.BirthDate))
            Row("Дата рождения", FieldBox("birth", p.BirthDate, 110));

        // Репутация — у игроков и у персонала
        var repC = FieldBox("rep_current", p.RepCurrent.ToString(), 70);
        var repH = FieldBox("rep_home", p.RepHome.ToString(), 70);
        var repW = FieldBox("rep_world", p.RepWorld.ToString(), 70);
        var repRow = new StackPanel { Orientation = Orientation.Horizontal };
        repRow.Children.Add(repC);
        var maxRep = new Button { Content = IconText("\uE734", "Репутация на максимум"), Style = (Style)FindResource("Btn"), Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        maxRep.Click += async (_, _) => { repC.Text = "10000"; repH.Text = "10000"; repW.Text = "10000"; await ApplyCardAsync(); };
        repRow.Children.Add(maxRep);
        Row("Репутация текущая (0–10000)", repRow);
        Row("Репутация домашняя", repH);
        Row("Репутация мировая", repW);

        if (p.IsStaff)
        {
            Row("Способности персонала (CA)", FieldBox("staff_ca", p.Ca.ToString(), 70));
            Row("Потенциал персонала (PA)", FieldBox("staff_pa", p.Pa.ToString(), 70));
            if (!string.IsNullOrEmpty(p.ContractEnd))
            {
                Row("Зарплата в неделю", FieldBox("wage", p.WageWeekly.ToString(), 110));
                Row("Контракт до", FieldBox("contract_end", p.ContractEnd, 110));
            }
            Info("В клубе с", p.ContractStart);

            var swrap = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            foreach (var grp in p.StaffAttributes.GroupBy(a => a.Group))
            {
                var box = new StackPanel { Width = 300, Margin = new Thickness(0, 0, 18, 16) };
                box.Children.Add(new TextBlock { Text = grp.Key, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
                foreach (var a in grp)
                {
                    var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                    g.ColumnDefinitions.Add(new ColumnDefinition());
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                    g.Children.Add(new TextBlock { Text = a.Name, VerticalAlignment = VerticalAlignment.Center, Foreground = AttrBrush(a.Display) });
                    var tb = FieldBox("staff:" + a.Key, a.Display.ToString(), 40);
                    tb.FontWeight = FontWeights.SemiBold;
                    Grid.SetColumn(tb, 1);
                    g.Children.Add(tb);
                    box.Children.Add(g);
                }
                swrap.Children.Add(box);
            }
            var allMax = new Button { Content = IconText("\uE7C3", "Все атрибуты персонала на 20"), Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            allMax.Click += async (_, _) =>
            {
                // только сопоставленные атрибуты; «Байт N» (ещё не определённые) не трогаем
                foreach (var kv in _fields.Where(f => f.Key.StartsWith("staff:") && !f.Key.StartsWith("staff:b")).ToList()) kv.Value.box.Text = "20";
                await ApplyCardAsync();
            };
            PlayerCard.Children.Add(allMax);
            PlayerCard.Children.Add(swrap);
            PlayerCard.Children.Add(new TextBlock
            {
                Text = "Атрибуты персонала 1–20. В игре они показаны словами: ≤3 «Неподходящие», 4–6 «Приемлемые», 7–9 «Опытные», 10–11 «Средние», 12–14 «Хорошие», 15–17 «Очень хорошие», 18–19 «Превосходные», 20 «Особые». В памяти игры изменение действует сразу, но экран профиля в FM кеширует слова и обновит их позже (обычно после следующего игрового дня). В сейв попадёт, когда вы сохраните игру в FM. Группа «Не сопоставлено» — байты, назначение которых ещё уточняется (среди них «Работа с молодыми», «Авторитет», «Адаптивность», «Решительность»); кнопка «на 20» их не меняет.",
                Foreground = muted, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        AddTransferBlock(p, muted);

        var cond = FieldBox("condition", (p.Condition / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), 70);
        var sharp = FieldBox("sharpness", (p.Sharpness / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), 70);
        var fitRow = new StackPanel { Orientation = Orientation.Horizontal };
        fitRow.Children.Add(cond);
        var fullFit = new Button { Content = IconText("\uE95E", "Полная форма"), Style = (Style)FindResource("Btn"), Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2) };
        fullFit.Click += async (_, _) => { cond.Text = "100"; sharp.Text = "100"; await ApplyCardAsync(); };
        fitRow.Children.Add(fullFit);
        Row("Физическая форма, %", fitRow);
        Row("Игровая практика, %", sharp);
        Row("Текущие способности (CA)", FieldBox("ca", p.Ca.ToString(), 70));
        Row("Потенциал (PA)", FieldBox("pa", p.Pa.ToString(), 70));
        if (!string.IsNullOrEmpty(p.ContractEnd))
        {
            Row("Зарплата, £ в неделю", FieldBox("wage", p.WageWeekly.ToString(), 110));
            Row("Контракт до", FieldBox("contract_end", p.ContractEnd, 110));
        }
        Info("В клубе с", p.ContractStart);
        Info("UID", p.Uid.ToString());

        var wrap = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        if (p.PositionsRaw.Count == 15)
        {
            var box = new StackPanel { Width = 270, Margin = new Thickness(0, 0, 18, 16) };
            box.Children.Add(new TextBlock { Text = "Позиции (20 — родная)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            for (int i = 0; i < 15; i++)
            {
                var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                g.Children.Add(new TextBlock { Text = PositionNames[i], VerticalAlignment = VerticalAlignment.Center, Foreground = AttrBrush(p.PositionsRaw[i]) });
                var tb = FieldBox("pos:" + i, p.PositionsRaw[i].ToString(), 40);
                tb.FontWeight = FontWeights.SemiBold;
                Grid.SetColumn(tb, 1);
                g.Children.Add(tb);
                box.Children.Add(g);
            }
            wrap.Children.Add(box);
        }
        foreach (var grp in p.Attributes.GroupBy(a => a.Group))
        {
            var box = new StackPanel { Width = 270, Margin = new Thickness(0, 0, 18, 16) };
            box.Children.Add(new TextBlock { Text = grp.Key, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var a in grp)
            {
                var g = new Grid { ToolTip = $"Внутреннее значение: {a.Internal} из 100. Можно ввести точное: i:73", Margin = new Thickness(0, 1, 0, 1) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                g.Children.Add(new TextBlock { Text = a.Name, VerticalAlignment = VerticalAlignment.Center, Foreground = AttrBrush(a.Display) });
                var tb = FieldBox("attr:" + a.Key, a.Display.ToString(), 40);
                tb.FontWeight = FontWeights.SemiBold;
                Grid.SetColumn(tb, 1);
                g.Children.Add(tb);
                box.Children.Add(g);
            }
            wrap.Children.Add(box);
        }
        PlayerCard.Children.Add(wrap);
        PlayerCard.Children.Add(new TextBlock
        {
            Text = "Атрибуты 1–20 как в игре (цвет имени — уровень). Изменения действуют сразу в запущенной игре; в сейв они попадут, когда вы сохраните игру в FM.",
            Foreground = muted, Margin = new Thickness(0, 4, 0, 0)
        });
    }

    /// <summary>Перед первым изменением за сеанс — предложить резервную копию сейва. false — пользователь нажал «Отмена».</summary>
    private bool AskBackup()
    {
        if (_backupAsked) return true;
        var r = MessageBox.Show(this,
            "Перед первым изменением сделать резервную копию последнего сейва?\n\n" +
            "Изменения сначала действуют только в памяти игры. В сейв они попадут, когда вы сохраните игру — копия позволит вернуться назад.",
            "FM27 RTE", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        _backupAsked = true;
        if (r == MessageBoxResult.Yes)
        {
            try
            {
                var path = SaveBackup.BackupLatest();
                Updater.Log(path != null ? "Резервная копия сейва: " + path : "Сейвы FM27 не найдены для резервной копии");
                if (path == null)
                    MessageBox.Show(this, "Сейвы FM27 не найдены в папке «Документы\\Sports Interactive». Изменения всё равно можно сделать.", "FM27 RTE");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Не удалось сделать копию: " + ex.Message, "FM27 RTE");
            }
        }
        return true;
    }

    // ---------- перевод в другой клуб ----------
    private void AddTransferBlock(PlayerDto p, Brush muted)
    {
        var box = new Border
        {
            Background = (Brush)FindResource("Raised"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 4, 0, 14)
        };
        var stack = new StackPanel();
        box.Child = stack;
        stack.Children.Add(new TextBlock { Text = "Трансфер", Style = (Style)FindResource("H2") });

        var mineRow = new StackPanel { Orientation = Orientation.Horizontal };
        var mine = new Button { Content = IconText("\uE80F", "Трансфер в мой клуб"), Style = (Style)FindResource("PrimaryBtn") };
        var mineInfo = new TextBlock { Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
            Text = string.IsNullOrEmpty(_settings.MyClub) ? "мой клуб ещё не выбран" : "мой клуб: " + _settings.MyClub };
        mineRow.Children.Add(mine); mineRow.Children.Add(mineInfo);
        stack.Children.Add(mineRow);

        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var q = new TextBox { Width = 200, Margin = new Thickness(0, 0, 8, 8), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Название клуба (можно часть: «Барс», «Liverpool»)" };
        var find = new Button { Content = IconText("\uE721", "Найти клуб"), Style = (Style)FindResource("Btn") };
        var combo = new ComboBox { Width = 270, Margin = new Thickness(0, 0, 8, 8), IsEnabled = false };
        var go = new Button { Content = IconText("\uE72A", "Перевести"), Style = (Style)FindResource("Btn"), IsEnabled = false };
        var release = new Button { Content = IconText("\uE8F8", "Сделать свободным агентом"), Style = (Style)FindResource("GhostBtn"), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var setMine = new Button { Content = IconText("\uE734", "Это мой клуб"), Style = (Style)FindResource("Btn"), IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
        row.Children.Add(q); row.Children.Add(find); row.Children.Add(combo); row.Children.Add(go); row.Children.Add(setMine);
        stack.Children.Add(row);
        var hint = new TextBlock { Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Text = "Контракт (зарплата, срок) сохраняется, деньги клубам не переводятся. Делайте перевод, когда игра стоит на паузе (не во время обработки дня). Отменить можно в «Журнале»." };
        stack.Children.Add(hint);
        stack.Children.Add(release);
        release.Click += async (_, _) =>
        {
            if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
            var name = $"{p.FirstName} {p.LastName}".Trim();
            if (MessageBox.Show(this, $"Сделать {name} свободным агентом? Он уйдёт из «{p.Club}», контракт расторгается.\n\nОтменить можно в «Журнале».",
                    "FM27 RTE", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!AskBackup()) return;
            try
            {
                var res = await _client.ReleaseAsync(conn, p.Id);
                var msg = $"Готово: {name} — свободный агент. Откройте состав в FM заново. Не забудьте сохранить игру.";
                if (res?.Player != null) ShowPlayerCard(res.Player, msg); else hint.Text = msg;
            }
            catch (Exception ex) { hint.Text = "Не выполнено: " + ex.Message; }
        };

        async Task Search()
        {
            if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
            if (q.Text.Trim().Length < 2) { hint.Text = "Введите хотя бы 2 буквы названия клуба."; return; }
            find.IsEnabled = false; hint.Text = "Ищу клубы… (первый поиск может занять до минуты)";
            try
            {
                var teams = await _client.FindTeamsAsync(conn, q.Text.Trim()) ?? new List<TeamBriefDto>();
                combo.ItemsSource = teams.Select(t => new ComboBoxItem { Content = $"{t.Club}  ·  игроков {t.Players}", Tag = t }).ToList();
                combo.IsEnabled = go.IsEnabled = setMine.IsEnabled = teams.Count > 0;
                if (teams.Count > 0) combo.SelectedIndex = 0;
                hint.Text = teams.Count == 0 ? "Клубы не найдены." : $"Найдено клубов: {teams.Count}. Выберите и нажмите «Перевести».";
            }
            catch (Exception ex) { hint.Text = "Ошибка: " + ex.Message; }
            finally { find.IsEnabled = true; }
        }
        find.Click += async (_, _) => await Search();
        q.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) await Search(); };
        setMine.Click += (_, _) =>
        {
            if ((combo.SelectedItem as ComboBoxItem)?.Tag is not TeamBriefDto t) return;
            _settings.MyClub = t.Club;
            _settings.Save();
            mineInfo.Text = "мой клуб: " + t.Club;
            hint.Text = $"Запомнил: ваш клуб — «{t.Club}». Теперь работает кнопка «Трансфер в мой клуб».";
            ScoutMyClub.ToolTip = "Мой клуб: " + t.Club;
        };
        mine.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(_settings.MyClub)) q.Focus();
            mine.IsEnabled = false;
            try { await TransferToMyClubAsync(p, s => hint.Text = s); }
            finally { mine.IsEnabled = true; }
        };
        go.Click += async (_, _) =>
        {
            if ((combo.SelectedItem as ComboBoxItem)?.Tag is TeamBriefDto t) await DoTransferAsync(p, t.Id, t.Club, s => hint.Text = s);
        };
        PlayerCard.Children.Add(box);
    }

    /// <summary>«Трансфер в мой клуб»: находит сохранённый клуб пользователя и переводит. Возвращает новый клуб или null.</summary>
    internal async Task<string?> TransferToMyClubAsync(PlayerDto p, Action<string> report)
    {
        if (string.IsNullOrEmpty(_settings.MyClub))
        {
            report("Сначала один раз укажите свой клуб: в редакторе, в блоке «Трансфер», найдите клуб, выберите его и нажмите «Это мой клуб».");
            return null;
        }
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return null;
        report("Ищу ваш клуб… (первый поиск может занять до минуты)");
        try
        {
            var teams = await _client.FindTeamsAsync(conn, _settings.MyClub.Replace(" (жен.)", "")) ?? new List<TeamBriefDto>();
            var my = teams.FirstOrDefault(t => t.Club == _settings.MyClub);
            if (my == null) { report($"Клуб «{_settings.MyClub}» не найден в памяти игры. Выберите свой клуб заново."); return null; }
            return await DoTransferAsync(p, my.Id, my.Club, report) ? my.Club : null;
        }
        catch (Exception ex) { report("Ошибка: " + ex.Message); return null; }
    }

    private async Task<bool> DoTransferAsync(PlayerDto p, string teamId, string? clubName, Action<string> report)
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return false;
        try
        {
            var name = $"{p.FirstName} {p.LastName}".Trim();
            if (MessageBox.Show(this, $"Перевести {name} из «{p.Club}» в «{clubName}»?\n\nКонтракт сохранится, деньги не списываются. Отменить можно в «Журнале».",
                    "FM27 RTE — трансфер", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { report("Перевод отменён."); return false; }
            if (!AskBackup()) return false;
            var res = await _client.TransferAsync(conn, p.Id, teamId);
            var msg = $"Готово: {name} → «{res?.Record?.NewValue ?? clubName}». Откройте состав в FM заново, чтобы увидеть изменения. Не забудьте сохранить игру.";
            report(msg);
            if (res?.Player != null && _card?.Id == p.Id) ShowPlayerCard(res.Player, msg);
            return true;
        }
        catch (Exception ex) { report("Перевод не выполнен: " + ex.Message); return false; }
    }

    private async Task ApplyCardAsync()
    {
        if (_card == null || Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        var changes = _fields.Where(f => f.Value.box.Text.Trim() != f.Value.original)
            .Select(f => (field: f.Key, value: f.Value.box.Text.Trim())).ToList();
        if (changes.Count == 0) { _cardStatus!.Text = "Нечего применять — вы ничего не изменили."; return; }

        if (!AskBackup()) return;

        int ok = 0;

        var errors = new List<string>();
        var notes = new List<string>();
        bool missingName = false;
        PlayerDto? latest = null;
        foreach (var (field, value) in changes)
        {
            try
            {
                var res = await _client.EditAsync(conn, _card.Id, field, value);
                if (res?.Player != null) latest = res.Player;
                if (res?.Record != null) ok++;
            }
            catch (Exception ex)
            {
                if ((field == "first_name" || field == "last_name") && ex.Message.Contains("нет в базе имён")) missingName = true;
                var name = field == "first_name" ? "Имя" : field == "last_name" ? "Фамилия" : field == "common_name" ? "Известен как"
                         : field == "birth" ? "Дата рождения"
                         : field.StartsWith("attr:") ? _card.Attributes.FirstOrDefault(a => "attr:" + a.Key == field)?.Name ?? field
                         : field.StartsWith("staff:") ? _card.StaffAttributes.FirstOrDefault(a => "staff:" + a.Key == field)?.Name ?? field
                         : field.StartsWith("pos:") && int.TryParse(field[4..], out var pi) && pi < PositionNames.Length ? PositionNames[pi] : field;
                errors.Add($"{name}: {ex.Message}");
            }
        }
        // Имени/фамилии нет в таблице имён игры → показываем новое имя через «Известен как» (это поле принимает любой текст)
        if (missingName && !_card.IsStaff && !changes.Any(c => c.field == "common_name"))
        {
            string first = _fields.TryGetValue("first_name", out var fb) ? fb.box.Text.Trim() : _card.FirstName;
            string last = _fields.TryGetValue("last_name", out var lb) ? lb.box.Text.Trim() : _card.LastName;
            var full = $"{first} {last}".Trim();
            try
            {
                var res = await _client.EditAsync(conn, _card.Id, "common_name", full);
                if (res?.Player != null) latest = res.Player;
                if (res?.Record != null)
                {
                    ok++;
                    errors.RemoveAll(e => e.Contains("нет в базе имён"));
                    notes.Add($"такого имени нет в базе игры, поэтому «{full}» записано в «Известен как» — в игре игрок будет показан так");
                }
            }
            catch (Exception ex) { errors.Add("Известен как: " + ex.Message); }
        }
        var msg = $"Применено изменений: {ok}." + (notes.Count > 0 ? " " + string.Join("; ", notes) + "." : "") +
                  (errors.Count > 0 ? " Ошибки: " + string.Join("; ", errors) : "") +
                  (ok > 0 ? " Не забудьте сохранить игру в FM. Отменить можно в «Журнале»." : "");
        if (latest != null) ShowPlayerCard(latest, msg);
        else _cardStatus!.Text = msg;
    }

    // ---------- журнал ----------
    private record JournalRow(int Seq, string Time, string PlayerName, string FieldName, string OldValue, string NewValue, string Status);

    private async Task LoadJournalAsync()
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        try
        {
            var list = await _client.GetJournalAsync(conn);
            if (list == null) { JournalInfo.Text = "Нет связи с плагином."; return; }
            JournalList.ItemsSource = list.Select(r => new JournalRow(r.Seq, r.Time, r.PlayerName, r.FieldName, r.OldValue, r.NewValue,
                r.Undone ? "отменено" : "")).ToList();
            JournalInfo.Text = list.Count == 0 ? "Изменений пока нет." : $"Записей: {list.Count}.";
        }
        catch (Exception ex) { JournalInfo.Text = "Ошибка: " + ex.Message; }
    }

    private async void JournalRefresh_Click(object sender, RoutedEventArgs e) => await LoadJournalAsync();

    private async void JournalUndo_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        var rows = JournalList.SelectedItems.Cast<JournalRow>().Where(r => r.Status == "").OrderByDescending(r => r.Seq).ToList();
        if (rows.Count == 0) { JournalInfo.Text = "Выберите изменения, которые ещё не отменены."; return; }
        var errors = new List<string>();
        int ok = 0;
        foreach (var r in rows)
        {
            try { await _client.UndoAsync(conn, r.Seq); ok++; }
            catch (Exception ex) { errors.Add($"№{r.Seq}: {ex.Message}"); }
        }
        await LoadJournalAsync();
        JournalInfo.Text = $"Отменено: {ok}." + (errors.Count > 0 ? " Не удалось: " + string.Join("; ", errors) : "");
    }

    private void OpenBackups_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SaveBackup.BackupDir);
        OpenFolder(SaveBackup.BackupDir);
    }

    private static readonly string[] PositionNames =
    {
        "Вратарь", "Либеро", "Защитник слева", "Защитник в центре", "Защитник справа",
        "Опорный полузащитник", "Полузащитник слева", "Полузащитник в центре", "Полузащитник справа",
        "Атакующий слева", "Атакующий в центре", "Атакующий справа", "Нападающий",
        "Латераль слева", "Латераль справа"
    };

    private static Brush AttrBrush(int v) => v >= 16 ? Green : v >= 11 ? Brushes.WhiteSmoke : v >= 6 ? Yellow : Red;

    private async void DevRun_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null || _status == null || RteClient.ReadConnection(Game) is not { } conn)
        {
            DevInfo.Text = "Нет связи с плагином. " + Diagnose(RteClient.IsGameRunning(Game));
            return;
        }
        // Команды, которые меняют игру (release, transfer), — только после предложения сделать копию сейва
        var lines = DevInput.Text.Split('\n').Select(l => l.Trim().ToLowerInvariant());
        if (lines.Any(l => l.StartsWith("release ") || l.StartsWith("transfer ")) && !AskBackup()) return;
        DevRunBtn.IsEnabled = false;
        try
        {
            string? err;
            try { err = await _client.RunDevAsync(conn, DevInput.Text); }
            catch (Exception ex) { err = "плагин не ответил: " + ex.Message; }
            if (err != null) { DevInfo.Text = err; return; }
            DevInfo.Text = "Выполняю…";
            for (int i = 0; i < 900; i++)
            {
                await Task.Delay(500);
                var st = await _client.GetStatusAsync(conn);
                if (st == null || st.DevRunning) { DevInfo.Text = $"Выполняю… {i / 2} с"; continue; }
                DevInfo.Text = st.DevMessage;
                break;
            }
            var outFile = Path.Combine(ResearchFolder() ?? "", "dev_out.txt");
            if (File.Exists(outFile))
            {
                using var fs = new FileStream(outFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var rd = new StreamReader(fs);
                DevOutput.Text = await rd.ReadToEndAsync();
            }
        }
        finally
        {
            DevRunBtn.IsEnabled = true;
        }
    }

    private async void MemSearch_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null || _status == null || RteClient.ReadConnection(Game) is not { } conn)
        {
            MemInfo.Text = "Нет связи с плагином. " + Diagnose(RteClient.IsGameRunning(Game));
            return;
        }
        var values = MemValuesBox.Text.Trim();
        var count = values.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Length;
        if (count < 4 && string.IsNullOrWhiteSpace(MemNameBox.Text))
        {
            MemInfo.Text = "Впишите имя игрока и/или минимум 4 атрибута (лучше все).";
            return;
        }
        MemSearchBtn.IsEnabled = false;
        try
        {
            string? err;
            try { err = await _client.RunMemoryAsync(conn, values, MemNameBox.Text.Trim()); }
            catch (Exception ex) { err = "плагин не ответил: " + ex.Message; }
            if (err != null) { MemInfo.Text = err; return; }
            MemInfo.Text = "Поиск идёт. Это может занять до пары минут — игру не закрывайте.";
            for (int i = 0; i < 600; i++)
            {
                await Task.Delay(1000);
                var st = await _client.GetStatusAsync(conn);
                if (st == null) continue;
                MemInfo.Text = st.MemoryMessage + (st.MemoryRunning ? $" ({i + 1} с)" : "");
                if (!st.MemoryRunning) break;
            }
            MemInfo.Text += " Теперь нажмите «Собрать архив для отправки».";
        }
        finally
        {
            MemSearchBtn.IsEnabled = true;
        }
    }

    private async Task LoadResearchAsync(bool quiet)
    {
        ResearchSummaryDto? s = null;
        if (Game != null && _status != null && RteClient.ReadConnection(Game) is { } conn)
            s = await _client.GetResearchAsync(conn);
        else if (ResearchFolder() is { } folder && File.Exists(Path.Combine(folder, "summary.json")))
        {
            // Игра закрыта — показываем последний сохранённый отчёт.
            try
            {
                s = System.Text.Json.JsonSerializer.Deserialize<ResearchSummaryDto>(
                    await File.ReadAllTextAsync(Path.Combine(folder, "summary.json")), RteProtocol.Json);
            }
            catch { }
        }

        if (s == null)
        {
            if (!quiet) ResearchInfo.Text = "Отчёта пока нет. Запустите игру и нажмите «Запустить исследование».";
            return;
        }
        ResearchInfo.Text =
            $"{s.StartedAt}: сборок {s.AssembliesScanned}, типов {s.TotalTypes}, подходящих {s.MatchedTypes}, " +
            $"{s.Seconds} с.{(s.LooksObfuscated ? " ⚠ Похоже, имена классов обфусцированы." : "")}" +
            (s.SchemaDone
                ? $" Схема данных: классов {s.SchemaReferences}, свойств {s.SchemaProperties}" +
                  (s.SchemaErrors > 0 ? $", ошибок {s.SchemaErrors}" : "") + "."
                : " Схема данных ещё не выгружена — нажмите «Запустить исследование».") +
            (s.Errors.Count > 0 ? $" Ошибок: {s.Errors.Count} (см. report.md)." : "");
        TypesList.ItemsSource = s.TopTypes;
    }

    private async void TypesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypesList.SelectedItem is not TypeBriefDto b) return;
        TypeDetailDto? d = null;
        if (Game != null && _status != null && RteClient.ReadConnection(Game) is { } conn)
            d = await _client.GetTypeAsync(conn, b.FullName);
        else if (ResearchFolder() is { } folder && File.Exists(Path.Combine(folder, "types_matched.json")))
        {
            try
            {
                var all = System.Text.Json.JsonSerializer.Deserialize<List<TypeDetailDto>>(
                    await File.ReadAllTextAsync(Path.Combine(folder, "types_matched.json")), RteProtocol.Json);
                d = all?.FirstOrDefault(x => x.FullName == b.FullName);
            }
            catch { }
        }
        TypeDetails.Text = d == null ? "Нет данных по этому классу." : FormatType(d);
    }

    private static string FormatType(TypeDetailDto d)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{d.FullName}  [{d.Kind}, {d.Assembly}]");
        if (d.BaseTypes.Count > 0) sb.AppendLine("Базовые: " + string.Join(" → ", d.BaseTypes));
        sb.AppendLine();
        foreach (var m in d.Members.OrderByDescending(m => m.IsStatic))
            sb.AppendLine($"{(m.IsStatic ? "static " : "")}{m.Type} {m.Name}{(m.EntryPointCandidate ? "   ⚑ точка входа?" : "")}");
        if (d.EnumValues.Count > 0) { sb.AppendLine(); foreach (var v in d.EnumValues) sb.AppendLine(v); }
        if (d.Methods.Count > 0) { sb.AppendLine(); sb.AppendLine("Методы:"); foreach (var m in d.Methods) sb.AppendLine("  " + m); }
        return sb.ToString();
    }

    private string? ResearchFolder() =>
        Game == null ? null : Path.Combine(Installer.PluginDir(Game), "research");

    private void OpenResearchFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(ResearchFolder());

    private void ZipResearch_Click(object sender, RoutedEventArgs e)
    {
        if (Game == null)
        {
            ResearchInfo.Text = "Сначала выберите папку игры (раздел «Игра»).";
            return;
        }
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var zip = Path.Combine(desktop, $"FM27RTE_report_{DateTime.Now:yyyyMMdd_HHmm}.zip");
        var tmp = Path.Combine(Path.GetTempPath(), "fm27rte_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var folder = ResearchFolder();
            if (folder != null && Directory.Exists(folder))
            {
                var dst = Path.Combine(tmp, "research");
                Directory.CreateDirectory(dst);
                foreach (var f in Directory.GetFiles(folder)) CopyShared(f, Path.Combine(dst, Path.GetFileName(f)));
            }
            CopyShared(Path.Combine(Game, "BepInEx", "LogOutput.log"), Path.Combine(tmp, "LogOutput.log"));
            CopyShared(Path.Combine(Game, "BepInEx", "ErrorLog.log"), Path.Combine(tmp, "ErrorLog.log"));
            CopyShared(Path.Combine(Game, "doorstop_config.ini"), Path.Combine(tmp, "doorstop_config.ini"));
            CopyShared(Updater.LogPath, Path.Combine(tmp, "update.log"));
            File.WriteAllText(Path.Combine(tmp, "diagnostics.txt"), BuildDiagnostics());
            ZipFile.CreateFromDirectory(tmp, zip);
            ResearchInfo.Text = "Архив сохранён на рабочий стол: " + Path.GetFileName(zip) + ". Пришлите его в чат.";
            Process.Start("explorer.exe", $"/select,\"{zip}\"");
        }
        catch (Exception ex)
        {
            ResearchInfo.Text = "Не удалось собрать архив: " + ex.Message;
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static void CopyShared(string src, string dst)
    {
        if (!File.Exists(src)) return;
        // Файл может быть занят игрой — читаем с общим доступом.
        using var a = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var b = File.Create(dst);
        a.CopyTo(b);
    }

    private string BuildDiagnostics()
    {
        var g = Game!;
        bool running = RteClient.IsGameRunning(g) || _status != null;
        var sb = new StringBuilder();
        sb.AppendLine($"FM27 RTE {UpdateChecker.Current.ToString(3)}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Windows: {Environment.OSVersion}");
        sb.AppendLine($"Папка программы: {Updater.AppDir} (запись: {YesNo(Updater.CanWriteAppDir())})");
        sb.AppendLine($"Автообновление: {YesNo(_settings.AutoUpdate)}, на GitHub: {_update?.Latest.ToString(3) ?? "не проверялось"}");
        sb.AppendLine($"Загрузчик рядом с программой: {Updater.DllVersion(Updater.BundledPluginPath)?.ToString(3) ?? "нет"}, в игре: {Updater.DllVersion(Installer.PluginDll(g))?.ToString(3) ?? "нет"}");
        sb.AppendLine($"Логика рядом с программой: {Updater.DllVersion(Updater.BundledLogicPath)?.ToString(3) ?? "нет"}, в игре: {Updater.DllVersion(Installer.LogicPath(g))?.ToString(3) ?? "нет"}");
        if (_status != null) sb.AppendLine($"В памяти игры: загрузчик {_status.HostVersion}, логика {_status.PluginVersion}");
        sb.AppendLine($"Папка игры: {g}");
        sb.AppendLine($"Проверка папки: {GameLocator.Validate(g).Message}");
        sb.AppendLine($"Игра запущена: {YesNo(running)}");
        sb.AppendLine($"Связь с плагином: {(_status != null ? "есть" : "нет — " + Diagnose(running))}");
        sb.AppendLine();
        sb.AppendLine("Файлы в корне игры:");
        foreach (var f in Directory.GetFileSystemEntries(g).OrderBy(x => x))
            sb.AppendLine("  " + Path.GetFileName(f) + (Directory.Exists(f) ? "\\" : ""));
        foreach (var sub in new[] { "core", "plugins", "plugins\\FM27RTE", "config", "interop" })
        {
            var d = Path.Combine(g, "BepInEx", sub);
            sb.AppendLine();
            sb.AppendLine($"BepInEx\\{sub}: " + (Directory.Exists(d) ? "" : "нет папки"));
            if (!Directory.Exists(d)) continue;
            var entries = Directory.GetFileSystemEntries(d).OrderBy(x => x).ToList();
            foreach (var f in entries.Take(sub == "interop" ? 15 : 60))
                sb.AppendLine("  " + Path.GetFileName(f));
            if (entries.Count > (sub == "interop" ? 15 : 60)) sb.AppendLine($"  … всего {entries.Count}");
        }
        var cfg = RteClient.ConfigPath(g);
        sb.AppendLine();
        sb.AppendLine("Конфиг плагина: " + (File.Exists(cfg) ? "есть" : "нет"));
        if (File.Exists(cfg))
            foreach (var line in File.ReadAllLines(cfg))
                if (!line.TrimStart().StartsWith("Token", StringComparison.OrdinalIgnoreCase))
                    sb.AppendLine("  " + line);
        return sb.ToString();
    }

    // ---------- обновления ----------
    private bool _updating;

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckAndUpdateAsync(manual: true);

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_update != null) await InstallUpdateAsync(_update);
    }

    private void AutoUpdate_Changed(object sender, RoutedEventArgs e)
    {
        _settings.AutoUpdate = AutoUpdateBox.IsChecked == true;
        _settings.Save();
    }

    /// <param name="manual">Нажата кнопка «Проверить обновления» — показываем результат.</param>
    /// <param name="autoInstall">Ставить сразу (при запуске программы). Во время работы только показываем кнопку.</param>
    private async Task CheckAndUpdateAsync(bool manual, bool autoInstall = false)
    {
        if (_updating) return;
        if (manual) UpdateText.Text = "Проверяю…";
        var cur = UpdateChecker.Current;
        try
        {
            _update = await UpdateChecker.CheckAsync(_settings.UpdateRepo);
            if (_update == null || _update.Latest <= cur)
            {
                Updater.Log($"Проверка: новее нет (на GitHub {_update?.Latest.ToString(3) ?? "нет релизов"})");
                if (manual) UpdateText.Text = $"У вас последняя версия ({cur.ToString(3)}).";
                UpdateNowBtn.IsEnabled = false;
                UpdateBanner.Visibility = Visibility.Collapsed;
                return;
            }
            Updater.Log($"Проверка: доступна {_update.Latest.ToString(3)}, архив {(_update.ZipUrl != null ? "есть" : "НЕТ")}");
            UpdateNowBtn.IsEnabled = _update.ZipUrl != null;
            UpdateText.Text = $"Доступна версия {_update.Latest.ToString(3)} (у вас {cur.ToString(3)}).";
            UpdateBanner.Content = $"⬆  Обновить до {_update.Latest.ToString(3)}";
            UpdateBanner.Visibility = _update.ZipUrl != null ? Visibility.Visible : Visibility.Collapsed;
            if (autoInstall && _update.ZipUrl != null) await InstallUpdateAsync(_update);
        }
        catch (Exception ex)
        {
            Updater.Log("Проверка не удалась: " + ex.Message);
            if (manual) UpdateText.Text = "Не удалось проверить обновления: " + ex.Message;
        }
    }

    private async Task InstallUpdateAsync(UpdateInfo info)
    {
        if (_updating) return;
        _updating = true;
        UpdateNowBtn.IsEnabled = false;
        Updater.Log($"Ставлю обновление {info.Latest.ToString(3)}");
        UpdateBanner.IsEnabled = false;
        var log = new Progress<string>(m => { UpdateText.Text = m; VersionText.Text = m; Updater.Log(m); });
        try
        {
            await Updater.PrepareAndLaunchAsync(info, log);
            await Task.Delay(300);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateText.Text = "Не удалось обновиться: " + ex.Message;
            Updater.Log("ОШИБКА обновления: " + ex);
            UpdateBanner.IsEnabled = true;
            VersionText.Text = "версия " + UpdateChecker.Current.ToString(3);
            _updating = false;
            UpdateNowBtn.IsEnabled = true;
        }
    }

    private static void OpenFolder(string? path)
    {
        if (path != null && Directory.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
