using System.Windows;

namespace FM27RTE.App;

public partial class App : Application
{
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
            MessageBox.Show("Ошибка: " + ex.Exception.Message, "FM27 RTE", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
    }
}
