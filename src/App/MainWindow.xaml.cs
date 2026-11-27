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
    private StatusDto? _status;
    private UpdateInfo? _update;
    private bool _busy;

    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x3F, 0xB5, 0x7A));
    private static readonly Brush Yellow = new SolidColorBrush(Color.FromRgb(0xE0, 0xB0, 0x40));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xD0, 0x5A, 0x5A));

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "версия " + UpdateChecker.Current.ToString(3);

        if (string.IsNullOrEmpty(_settings.GamePath))
        {
            var found = GameLocator.FindAll().FirstOrDefault();
            if (found != null) SetGamePath(found.Path, found.Source);
        }
        UpdateGameText();

        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        _timer.Start();
        _ = RefreshStatusAsync();
    }

    private string? Game => _settings.GamePath;

    // ---------- навигация ----------
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        var target = (sender as FrameworkElement)?.Tag as string;
        foreach (var page in new FrameworkElement[] { PageGame, PageInstall, PageResearch, PagePlayers, PageUpdates })
            page.Visibility = page.Name == target ? Visibility.Visible : Visibility.Collapsed;
        if (target == "PageResearch") _ = LoadResearchAsync(quiet: true);
    }

    // ---------- статус ----------
    private bool _refreshing;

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
        DotGame.Fill = running ? Green : Red;
        StGame.Text = Game == null ? "Игра: папка не выбрана" : running ? "Игра: запущена" : "Игра: не запущена";

        _status = null;
        if (Game != null && running && RteClient.ReadConnection(Game) is { } conn)
            _status = await _client.GetStatusAsync(conn);

        if (_status != null)
        {
            DotPlugin.Fill = Green;
            StPlugin.Text = $"Плагин: на связи (v{_status.PluginVersion})";
            DotSave.Fill = _status.SaveLoaded == true ? Green : Yellow;
            StSave.Text = _status.SaveLoaded switch
            {
                true => "Сейв: загружен",
                false => "Сейв: не загружен",
                null => "Сейв: появится на этапе 2"
            };
        }
        else
        {
            DotPlugin.Fill = running ? Yellow : Red;
            StPlugin.Text = running
                ? (Game != null && Installer.IsPluginInstalled(Game) ? "Плагин: ждёт загрузки игры…" : "Плагин: не установлен")
                : "Плагин: нет связи";
            DotSave.Fill = Brushes.Gray;
            StSave.Text = "Сейв: неизвестно";
        }

        InstallBtn.IsEnabled = UninstallBtn.IsEnabled = !_busy && Game != null && !running;
        RunResearchBtn.IsEnabled = _status != null && !_status.ResearchRunning;
        UpdateGameDetails(running);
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
        if (Game == null || RteClient.ReadConnection(Game) is not { } conn) return;
        var err = await _client.RunResearchAsync(conn);
        ResearchInfo.Text = err ?? "Исследование запущено. Обычно это занимает до минуты…";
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
        var folder = ResearchFolder();
        if (folder == null || !Directory.Exists(folder))
        {
            ResearchInfo.Text = "Папки research ещё нет — сначала запустите исследование.";
            return;
        }
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var zip = Path.Combine(desktop, $"FM27RTE_research_{DateTime.Now:yyyyMMdd_HHmm}.zip");
        var tmp = Path.Combine(Path.GetTempPath(), "fm27rte_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        foreach (var f in Directory.GetFiles(folder)) File.Copy(f, Path.Combine(tmp, Path.GetFileName(f)));
        var bepLog = Path.Combine(Game!, "BepInEx", "LogOutput.log");
        if (File.Exists(bepLog))
        {
            // Лог может быть занят игрой — читаем с общим доступом.
            using var src = new FileStream(bepLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var dst = File.Create(Path.Combine(tmp, "LogOutput.log"));
            src.CopyTo(dst);
        }
        ZipFile.CreateFromDirectory(tmp, zip);
        Directory.Delete(tmp, true);
        ResearchInfo.Text = "Архив сохранён на рабочий стол: " + Path.GetFileName(zip) + ". Пришлите его в чат.";
        Process.Start("explorer.exe", $"/select,\"{zip}\"");
    }

    // ---------- обновления ----------
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateText.Text = "Проверяю…";
        try
        {
            _update = await UpdateChecker.CheckAsync(_settings.UpdateRepo);
            if (_update == null) { UpdateText.Text = "Релизов пока нет."; return; }
            var cur = UpdateChecker.Current;
            UpdateText.Text = _update.Latest > cur
                ? $"Доступна версия {_update.Latest.ToString(3)} (у вас {cur.ToString(3)}). Автообновление появится на этапе 4 — пока скачайте архив со страницы релиза."
                : $"У вас последняя версия ({cur.ToString(3)}).";
            OpenReleaseBtn.IsEnabled = _update.Latest > cur;
        }
        catch (Exception ex)
        {
            UpdateText.Text = "Не удалось проверить: " + ex.Message;
        }
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_update != null) Process.Start(new ProcessStartInfo(_update.PageUrl) { UseShellExecute = true });
    }

    private static void OpenFolder(string? path)
    {
        if (path != null && Directory.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
