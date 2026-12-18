using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using Nox.Desktop.Presentation;
using Nox.Desktop.Themes;
using Nox.Infrastructure;

namespace Nox.Desktop;

public partial class App : Application
{
    private Mutex? instance;
    private DirectoryClient? directory;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == "--apply-update")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await UpdateInstaller.ApplyAsync(e.Args); }
            catch (Exception error)
            {
                MessageBox.Show(error is Nox.Domain.NoxException ? error.Message :
                    "Не удалось установить обновление. Прежняя папка сохранена. Закройте другие экземпляры NOX и повторите установку.",
                    "NOX / Обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown(); return;
        }
        if (e.Args.Length == 3 && e.Args[0] == "--proxy-watch" &&
            int.TryParse(e.Args[1], out var owner) && long.TryParse(e.Args[2], out var started))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await WindowsSystemProxy.WatchOwnerAsync(owner, started); } catch { }
            Shutdown(); return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--wait-for-parent" && int.TryParse(e.Args[1], out var pid))
            try { await Process.GetProcessById(pid).WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        instance = new Mutex(true, @"Local\NOX.VPN." + WindowsIdentity.GetCurrent().User!.Value, out var created);
        if (!created) { MessageBox.Show("NOX VPN уже запущен.", "NOX"); Shutdown(); return; }
        var proxy = new WindowsSystemProxy(DesktopPlatform.StartProxyWatchdog);
        try { proxy.RecoverIfOrphaned(); }
        catch
        {
            MessageBox.Show("Не удалось восстановить прежние настройки системного прокси. Проверьте настройки Windows → Сеть → Прокси.", "NOX");
            Shutdown(); return;
        }
        var platform = new DesktopPlatform();
        if (!platform.IsAdministrator)
        {
            MessageBox.Show("Для TUN нужны права администратора. Запустите NoxVpn.exe и подтвердите запрос Windows.", "NOX");
            Shutdown(); return;
        }
        ThemeManager.Apply(Nox.Domain.ThemeMode.Dark, false);
        directory = new DirectoryClient();
        var store = new ProtectedStateStore(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOX VPN", "profiles.dpapi"));
        var mode = platform.IsAdministrator ? Nox.Domain.ConnectionMode.Tun : Nox.Domain.ConnectionMode.SystemProxy;
        var model = new MainViewModel(directory, store, new WindowsTunnelEngine(mode, proxy), platform);
        var window = new MainWindow(model);
        MainWindow = window;
        window.Show();
        await model.InitializeAsync();
        await window.CheckAutomaticUpdateAsync();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        directory?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
