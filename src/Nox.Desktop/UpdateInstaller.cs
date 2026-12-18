using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Nox.Domain;
using Nox.Infrastructure;

namespace Nox.Desktop;

internal static class UpdateInstaller
{
    public static void Start(string payload)
    {
        var executable = Environment.ProcessPath ?? throw new NoxException("Не найден путь приложения.");
        using var file = File.OpenRead(executable);
        var hash = Convert.ToHexStringLower(SHA256.HashData(file));
        var info = new ProcessStartInfo(Path.Combine(payload, "NoxVpn.exe"))
        {
            UseShellExecute = true, WorkingDirectory = payload
        };
        info.ArgumentList.Add("--apply-update");
        info.ArgumentList.Add(AppContext.BaseDirectory);
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        info.ArgumentList.Add(Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString());
        info.ArgumentList.Add(hash);
        using var helper = Process.Start(info) ?? throw new NoxException("Не удалось запустить установку.");
    }

    public static async Task ApplyAsync(string[] args)
    {
        if (args.Length != 5 || !int.TryParse(args[2], out var pid) || !long.TryParse(args[3], out var ticks))
            throw new NoxException("Некорректные параметры обновления.");
        var source = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        var staging = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOX VPN", "updates") + "\\";
        var target = Path.GetFullPath(args[1]).TrimEnd('\\');
        if (!source.StartsWith(staging, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(source) != "payload" ||
            Path.GetPathRoot(target)?.TrimEnd('\\') == target || target.StartsWith(staging, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
            throw new NoxException("Недопустимый каталог установки.");
        CheckAncestors(source);
        CheckAncestors(target);
        var executable = Path.Combine(target, "NoxVpn.exe");
        if (!File.Exists(executable) || !File.Exists(Path.Combine(target, "NoxVpn.runtimeconfig.json")))
            throw new NoxException("В каталоге установки не найден NOX.");
        using (var stream = File.OpenRead(executable))
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) != args[4])
                throw new NoxException("Установленное приложение изменилось. Повторите обновление.");
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToUniversalTime().Ticks != ticks) throw new NoxException("Процесс приложения изменился.");
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (ArgumentException) { /* Parent already exited. */ }
        await NativeVerifier.VerifyAsync(CancellationToken.None);
        var candidate = target + ".new-" + Guid.NewGuid().ToString("N");
        var backup = target + ".backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        await Task.Run(() => CopyDirectory(source, candidate));
        // Keep the entire old portable folder, including any user-added files.
        Directory.Move(target, backup);
        try
        {
            Directory.Move(candidate, target);
            using var restarted = Process.Start(new ProcessStartInfo(Path.Combine(target, "NoxVpn.exe"))
            { UseShellExecute = true, WorkingDirectory = target }) ?? throw new IOException("Restart failed");
        }
        catch
        {
            if (Directory.Exists(target)) Directory.Move(target, target + ".failed-" + Guid.NewGuid().ToString("N"));
            Directory.Move(backup, target);
            throw;
        }
    }

    private static void CheckAncestors(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new NoxException("Обновление через ссылки каталогов не поддерживается.");
    }
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point in update");
            var target = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo) CopyDirectory(item.FullName, target);
            else File.Copy(item.FullName, target, false);
        }
    }
}
