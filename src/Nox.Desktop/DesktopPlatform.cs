using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Nox.Desktop.Presentation;
using Nox.Infrastructure;

namespace Nox.Desktop;

public sealed class DesktopPlatform : IDesktopPlatform
{
    public static void StartProxyWatchdog(int pid, long started)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add("--proxy-watch");
        info.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        info.ArgumentList.Add(started.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var guard = Process.Start(info) ?? throw new Nox.Domain.NoxException("Не удалось запустить восстановление прокси.");
    }
    public bool IsAdministrator => WindowsTunnelEngine.IsAdministrator;
    public string ReadClipboard() => Clipboard.ContainsText() ? Clipboard.GetText() : "";
    public IEnumerable<string> SelectExcludedApplications()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Приложения вне VPN", Filter = "Приложения (*.exe)|*.exe", Multiselect = true
        };
        return picker.ShowDialog() == true ? picker.FileNames : [];
    }
    public bool ConfirmRemove(string name) => MessageBox.Show($"Удалить локальный конфиг «{name}»? Ключ на VPN-сервере это не отзывает.",
        "NOX / Удаление", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    public bool RestartElevated()
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
                Arguments = $"--wait-for-parent {Environment.ProcessId}"
            };
            if (Process.Start(info) is null) return false;
            if (Application.Current.MainWindow is MainWindow window) window.ExitApplication();
            else Application.Current.MainWindow?.Close();
            return true;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return false; }
    }
}
