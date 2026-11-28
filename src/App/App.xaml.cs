using System.Windows;

namespace FM27RTE.App;

public partial class App : Application
{
    /// <summary>Показывает настоящую причину (самое внутреннее исключение) и пишет crash.log рядом с программой.</summary>
    internal static void ShowCrash(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "crash.log"),
                $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{ex}{Environment.NewLine}");
        }
        catch { }
        var hint = inner is MissingMethodException or MissingFieldException or TypeLoadException or System.IO.FileLoadException
            ? Environment.NewLine + Environment.NewLine + "Похоже, файлы программы обновились не полностью. Скачайте последнюю версию с GitHub (Releases) и распакуйте в новую папку."
            : "";
        MessageBox.Show($"Ошибка: {inner.GetType().Name}: {inner.Message}{hint}{Environment.NewLine}{Environment.NewLine}Подробности — crash.log в папке программы.",
            "FM27 RTE", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static System.Threading.Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Только одна копия программы: вторая держала бы файлы и мешала автообновлению.
        var name = "FM27RTE_" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToLowerInvariant())))[..16];
        _single = new System.Threading.Mutex(true, name, out bool first);
        if (!first)
        {
            // После обновления старая копия может ещё закрываться — даём ей пару секунд.
            bool got = false;
            try { got = _single.WaitOne(TimeSpan.FromSeconds(8)); } catch (System.Threading.AbandonedMutexException) { got = true; }
            if (!got)
            {
                MessageBox.Show("FM27 RTE уже открыта — переключитесь на её окно.", "FM27 RTE", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }
        DispatcherUnhandledException += (_, ex) =>
        {
            ShowCrash(ex.Exception);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => { if (ex.ExceptionObject is Exception e2) ShowCrash(e2); };
        base.OnStartup(e);
    }
}
