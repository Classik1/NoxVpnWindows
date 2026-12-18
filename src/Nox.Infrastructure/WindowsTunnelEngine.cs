using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Nox.Domain;

namespace Nox.Infrastructure;

public sealed class WindowsTunnelEngine : ITunnelEngine
{
    private readonly ConnectionMode mode;
    private readonly WindowsSystemProxy systemProxy;
    public WindowsTunnelEngine(ConnectionMode? mode = null, WindowsSystemProxy? systemProxy = null)
    {
        this.mode = mode ?? (IsAdministrator ? ConnectionMode.Tun : ConnectionMode.SystemProxy);
        this.systemProxy = systemProxy ?? new WindowsSystemProxy();
        state = new(TunnelPhase.Idle, Mode: this.mode);
    }
    private readonly SemaphoreSlim mutex = new(1, 1);
    private readonly List<Process> children = [];
    private readonly HashSet<int> privateConsoleChildren = [];
    private readonly Dictionary<int, CoreProcessLog> processLogs = [];
    private readonly Dictionary<int, Task[]> outputReaders = [];
    private string[] diagnosticSecrets = [];
    private WindowsJob? job;
    private IDisposable? binaries;
    private string? sessionDirectory;
    private CancellationTokenSource? lifetime;
    private bool tunnelStarted;
    private TunnelState state = new(TunnelPhase.Idle);
    public TunnelState State => state;
    public event Action<TunnelState>? StateChanged;
    public static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent())
        .IsInRole(WindowsBuiltInRole.Administrator);
    private void Publish(TunnelState value) { state = value with { Mode = mode }; StateChanged?.Invoke(state); }

    public async Task ConnectAsync(ServerProfile profile, UserSettings settings, CancellationToken cancellation)
    {
        await mutex.WaitAsync(cancellation);
        try
        {
            if (state.IsBusy) return;
            if (mode == ConnectionMode.Tun && !IsAdministrator) throw new NoxException("Для TUN требуются права администратора. Перезапустите NOX с повышением прав.");
            var link = ProxyLink.Parse(profile.Config);
            if (settings.Mtu is < 1280 or > 9000 || !IPAddress.TryParse(settings.Dns, out _))
                throw new NoxException("Некорректные параметры туннеля.");
            // Publish/capture cancellation before leaving the UI thread, so an immediate
            // second click cancels this attempt rather than racing the worker startup.
            lifetime?.Dispose();
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var token = lifetime.Token;
            Publish(new(TunnelPhase.Preparing, Message: "Проверка ядер"));
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            token.ThrowIfCancellationRequested();
            await CleanupAsync();
            binaries?.Dispose(); binaries = null;
            if (mode == ConnectionMode.Tun)
            {
                if (NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == "NOX-TUN" && n.OperationalStatus == OperationalStatus.Up))
                    throw new NoxException("Интерфейс NOX-TUN уже существует. Закройте другую копию NOX или перезапустите Windows.");
                var competing = FindCompetingTun(NetworkInterface.GetAllNetworkInterfaces()
                    .Select(n => (n.Name, n.Description, n.OperationalStatus == OperationalStatus.Up)));
                if (competing is not null)
                    throw new NoxException($"Уже активен другой TUN ({competing}). Отключите VPN в Hiddify / другом клиенте, затем подключите NOX. Закрывать другие программы автоматически NOX не будет.");
            }
            binaries = await NativeVerifier.AcquireAsync(token);
            var addresses = await Dns.GetHostAddressesAsync(link.Host, token).WaitAsync(TimeSpan.FromSeconds(10), token);
            var address = addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .FirstOrDefault() ?? throw new NoxException("Не удалось определить адрес сервера.");
            var engines = CorePlan.For(link, settings);
            var problems = new List<string>();
            foreach (var engine in engines)
            {
                token.ThrowIfCancellationRequested();
                await CleanupAsync();
                try
                {
                    Publish(new(TunnelPhase.Connecting, engine, "Запуск " + engine));
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(25));
                    await StartAttemptAsync(engine, profile.Config, link, address.ToString(), settings, attempt.Token);
                    token.ThrowIfCancellationRequested();
                    Publish(new(TunnelPhase.Connected, engine, mode == ConnectionMode.Tun
                        ? "TUN и соединение проверены" : "Системный прокси проверен. Не все приложения используют прокси Windows.", DateTimeOffset.UtcNow));
                    _ = MonitorAsync(token);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    problems.Add(engine + ": " + (error is NoxException ? error.Message
                        : error is OperationCanceledException ? "Превышено время запуска ядра." : "Ядро не завершило запуск."));
                    await CleanupAsync(); // An unsuccessful cleanup aborts fallback; never overlap cores.
                }
            }
            throw new NoxException("Не удалось подключиться.\n" + string.Join("\n", problems));
        }
        catch (OperationCanceledException)
        {
            await CleanupAsync();
            Publish(new(TunnelPhase.Idle));
        }
        catch (Exception error)
        {
            try { await CleanupAsync(); } catch { }
            Publish(new(TunnelPhase.Error, state.Engine, Message: error is NoxException ? error.Message : "Не удалось запустить VPN."));
        }
        finally
        {
            if (state.Phase != TunnelPhase.Connected && children.Count == 0) { binaries?.Dispose(); binaries = null; }
            mutex.Release();
        }
    }
    internal static string? FindCompetingTun(IEnumerable<(string Name, string Description, bool Up)> adapters) =>
        adapters.Where(n => n.Up && n.Name != "NOX-TUN" &&
            (n.Description.Contains("sing-tun", StringComparison.OrdinalIgnoreCase) ||
             n.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase)))
            .Select(n => n.Name[..Math.Min(n.Name.Length, 64)]).FirstOrDefault();
    private async Task StartAttemptAsync(string engine, string originalLink, ProxyLink link, string address, UserSettings settings, CancellationToken cancellation)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOX VPN", "runtime");
        sessionDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionDirectory);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(sessionDirectory).SetAccessControl(security);
        diagnosticSecrets = new[] { originalLink, link.Credential, link.Host, address, link.ServerName, sessionDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) }
            .Concat(new[] { "pbk", "sid", "encryption", "pqv" }.Select(k => link.Option(k))
                .Where(s => s.Length >= 4 && s != "none")).ToArray();
        job = new WindowsJob();
        if (mode == ConnectionMode.SystemProxy)
        {
            await StartProxyAttemptAsync(engine, originalLink, link, address, settings, cancellation);
            return;
        }
        var tunPath = Path.Combine(sessionDirectory, "tun.json");
        if (engine == "Hiddify")
        {
            var input = Path.Combine(sessionDirectory, "link.txt");
            var parsed = Path.Combine(sessionDirectory, "parsed.json");
            await File.WriteAllTextAsync(input, originalLink.Trim().Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase), cancellation);
            await ValidateAsync("HiddifyCore.exe", ["parse", input, "-o", parsed], cancellation);
            if (!File.Exists(parsed) || new FileInfo(parsed).Length > 1_048_576)
                throw new NoxException("Hiddify не создал конфигурацию сервера.");
            var content = CoreConfiguration.HiddifyTun(await File.ReadAllTextAsync(parsed, cancellation), link, address, settings);
            await File.WriteAllTextAsync(tunPath, content, cancellation);
            // parse invokes libbox.CheckConfig (construct/close only), without starting TUN.
            await ValidateAsync("HiddifyCore.exe", ["parse", tunPath, "-o", Path.Combine(sessionDirectory, "checked.json")], cancellation);
        }
        else if (engine == "Xray")
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var user = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            diagnosticSecrets = [.. diagnosticSecrets, user, password];
            var path = Path.Combine(sessionDirectory, "xray.json");
            await File.WriteAllTextAsync(path, CoreConfiguration.Xray(link, address, port, user, password), cancellation);
            await ValidateAsync("xray.exe", ["run", "-test", "-config", path], cancellation);
            Start("xray.exe", ["run", "-config", path], gracefulStop: true);
            await WaitForSocksAsync(port, cancellation);
            await File.WriteAllTextAsync(tunPath, CoreConfiguration.Tun(link, address, settings, port, user, password), cancellation);
        }
        else await File.WriteAllTextAsync(tunPath, CoreConfiguration.Tun(link, address, settings), cancellation);
        if (engine != "Hiddify") await ValidateAsync("sing-box.exe", ["check", "-c", tunPath], cancellation);
        Publish(new(TunnelPhase.Connecting, engine, "Создаём TUN-интерфейс"));
        if (engine == "Hiddify") Start("HiddifyCore.exe", ["srun", "-c", tunPath], gracefulStop: true);
        else Start("sing-box.exe", ["run", "-c", tunPath], gracefulStop: true);
        tunnelStarted = true;
        var ready = false;
        for (var i = 0; i < 80; i++)
        {
            EnsureChildren();
            ready = NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == "NOX-TUN" &&
                n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == "172.29.231.1"));
            if (ready) break;
            await Task.Delay(100, cancellation);
        }
        if (!ready) throw new NoxException("TUN-интерфейс не появился.");
        Publish(new(TunnelPhase.Connecting, engine, "Проверка интернета через TUN"));
        await VerifyInternetAsync(null, cancellation);
    }
    private async Task StartProxyAttemptAsync(string engine, string originalLink, ProxyLink link,
        string address, UserSettings settings, CancellationToken cancellation)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var path = Path.Combine(sessionDirectory!, "proxy.json");
        if (engine == "Xray")
        {
            await File.WriteAllTextAsync(path, CoreConfiguration.XrayHttp(link, address, port), cancellation);
            await ValidateAsync("xray.exe", ["run", "-test", "-config", path], cancellation);
            Start("xray.exe", ["run", "-config", path], gracefulStop: true);
        }
        else
        {
            string generated;
            if (engine == "Hiddify")
            {
                var input = Path.Combine(sessionDirectory!, "link.txt");
                var parsed = Path.Combine(sessionDirectory!, "parsed.json");
                await File.WriteAllTextAsync(input, originalLink.Trim().Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase), cancellation);
                await ValidateAsync("HiddifyCore.exe", ["parse", input, "-o", parsed], cancellation);
                if (!File.Exists(parsed) || new FileInfo(parsed).Length > 1_048_576)
                    throw new NoxException("Hiddify не создал конфигурацию сервера.");
                generated = CoreConfiguration.HiddifyTun(await File.ReadAllTextAsync(parsed, cancellation), link, address, settings);
            }
            else generated = CoreConfiguration.Tun(link, address, settings);
            await File.WriteAllTextAsync(path, CoreConfiguration.SystemProxy(generated, port), cancellation);
            if (engine == "Hiddify")
            {
                await ValidateAsync("HiddifyCore.exe", ["parse", path, "-o", Path.Combine(sessionDirectory!, "checked.json")], cancellation);
                Start("HiddifyCore.exe", ["srun", "-c", path], gracefulStop: true);
            }
            else
            {
                await ValidateAsync("sing-box.exe", ["check", "-c", path], cancellation);
                Start("sing-box.exe", ["run", "-c", path], gracefulStop: true);
            }
        }
        await WaitForSocksAsync(port, cancellation); // TCP listener readiness, not a SOCKS handshake.
        Publish(new(TunnelPhase.Connecting, engine, "Проверка соединения через локальный прокси"));
        await VerifyInternetAsync(port, cancellation);
        cancellation.ThrowIfCancellationRequested();
        // Change Windows only after the actual remote path works.
        systemProxy.Enable(port);
    }
    private async Task VerifyInternetAsync(int? proxyPort, CancellationToken cancellation)
    {
        // A fresh non-proxy HTTP connection from this process traverses the Windows TUN route.
        var verified = false;
        foreach (var url in new[] { "https://www.gstatic.com/generate_204", "https://cp.cloudflare.com/generate_204" })
        {
            try
            {
                using var handler = new HttpClientHandler { UseProxy = proxyPort.HasValue, AllowAutoRedirect = false,
                    Proxy = proxyPort.HasValue ? new WebProxy($"http://127.0.0.1:{proxyPort}") : null };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
                if (response.StatusCode == HttpStatusCode.NoContent) { verified = true; break; }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch { }
        }
        EnsureChildren();
        if (!verified) throw new NoxException(proxyPort.HasValue ? "Проверка интернета через прокси не пройдена. Настройки Windows не менялись."
            : "Проверка интернета через TUN не пройдена.");
    }
    private Process Start(string name, string[] arguments, bool gracefulStop = false)
    {
        var info = new ProcessStartInfo(Path.Combine(NativeVerifier.NativeDirectory, name))
        {
            UseShellExecute = false, CreateNoWindow = !gracefulStop, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = NativeVerifier.NativeDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new NoxException("Не удалось запустить ядро.");
        // Track the child before assignment, so even a failed Job assignment must be cleaned up.
        children.Add(process);
        if (gracefulStop) privateConsoleChildren.Add(process.Id);
        var log = new CoreProcessLog(diagnosticSecrets);
        processLogs[process.Id] = log;
        job!.Add(process);
        outputReaders[process.Id] = [DrainAsync(process.StandardOutput, log, 0), DrainAsync(process.StandardError, log, 1)];
        return process;
    }
    private static async Task DrainAsync(StreamReader stream, CoreProcessLog log, int channel)
    {
        try
        {
            var buffer = new char[1024];
            int count;
            while ((count = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0) log.Append(buffer, count, channel);
        }
        catch { } // Raw logs are never persisted; only the redacted bounded summary can reach UI.
        finally { log.Complete(channel); }
    }
    private async Task ValidateAsync(string executable, string[] args, CancellationToken cancellation)
    {
        var process = Start(executable, args);
        await process.WaitForExitAsync(cancellation);
        if (outputReaders.TryGetValue(process.Id, out var readers))
            try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(1), cancellation); } catch { }
        children.Remove(process);
        var code = process.ExitCode;
        var summary = processLogs.GetValueOrDefault(process.Id)?.Summary ?? "";
        processLogs.Remove(process.Id);
        outputReaders.Remove(process.Id);
        process.Dispose();
        if (code != 0) throw new NoxException($"{executable}: конфигурация отклонена (код {code}). {summary}");
    }
    private void EnsureChildren()
    {
        if (children.FirstOrDefault(p => p.HasExited) is { } failed)
        {
            var summary = processLogs.GetValueOrDefault(failed.Id)?.Summary ?? "";
            throw new NoxException($"{Path.GetFileName(failed.StartInfo.FileName)} завершилось (код {failed.ExitCode}). {summary}");
        }
    }
    private async Task WaitForSocksAsync(int port, CancellationToken cancellation)
    {
        for (var i = 0; i < 80; i++)
        {
            EnsureChildren();
            try
            {
                using var socket = new TcpClient();
                await socket.ConnectAsync(IPAddress.Loopback, port, cancellation);
                return;
            }
            catch (SocketException) { await Task.Delay(75, cancellation); }
        }
        throw new NoxException("Локальный прокси не запустился.");
    }
    private async Task MonitorAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(1500, cancellation);
                await mutex.WaitAsync(cancellation);
                try
                {
                    if (state.Phase != TunnelPhase.Connected) return;
                    if (!children.Any(p => p.HasExited)) continue;
                    await CleanupAsync();
                    binaries?.Dispose(); binaries = null;
                    Publish(new(TunnelPhase.Error, Message: "VPN-ядро остановлено. Подключитесь снова."));
                    return;
                }
                finally { mutex.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch { Publish(new(TunnelPhase.Error, Message: "Не удалось проверить состояние VPN.")); }
    }
    public async Task DisconnectAsync()
    {
        lifetime?.Cancel();
        await mutex.WaitAsync();
        try
        {
            if (children.Count > 0) Publish(new(TunnelPhase.Stopping, state.Engine, "Закрываем туннель"));
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await CleanupAsync();
            Publish(new(TunnelPhase.Idle));
        }
        catch
        {
            const string message = "Не удалось подтвердить остановку VPN. Повторите отключение; приложение не будет закрыто.";
            Publish(new(TunnelPhase.Error, Message: message));
            throw new NoxException(message);
        }
        finally
        {
            if (children.Count == 0) { binaries?.Dispose(); binaries = null; }
            mutex.Release();
        }
    }
    private async Task CleanupAsync()
    {
        // Restore Windows before closing its local listener. On restore failure leave the
        // working listener alive and propagate the failure, rather than silently breaking internet.
        systemProxy.Restore();
        // Go's os.Interrupt handler closes the TUN, routes and dynamic DNS filters cleanly.
        // Only our long-lived core processes get a hidden private console for this signal.
        var graceful = new List<Task>();
        foreach (var process in children.AsEnumerable().Reverse().ToArray())
        {
            try
            {
                if (privateConsoleChildren.Contains(process.Id) && WindowsCoreSignal.TryInterrupt(process))
                    graceful.Add(process.WaitForExitAsync());
            }
            catch { }
        }
        if (graceful.Count > 0)
            try { await Task.WhenAll(graceful).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        // A failure stopping one child must never skip the remaining children or Job close.
        // Closing the kill-on-close Job terminates even descendants not listed individually.
        foreach (var process in children.AsEnumerable().Reverse().ToArray())
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
        }
        job?.Dispose(); job = null;
        var exits = await Task.WhenAll(children.Select(async process =>
        {
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                return (Process: process, Stopped: true);
            }
            catch { return (Process: process, Stopped: false); }
        }).ToArray());
        foreach (var exit in exits.Where(e => e.Stopped))
        {
            privateConsoleChildren.Remove(exit.Process.Id);
            processLogs.Remove(exit.Process.Id);
            outputReaders.Remove(exit.Process.Id);
            children.Remove(exit.Process);
            exit.Process.Dispose();
        }
        if (children.Count > 0) throw new NoxException("Windows ещё не подтвердила завершение VPN-процессов.");
        if (tunnelStarted)
        {
            // Read-only observation of the owned adapter; never reset unrelated routes/firewalls.
            var released = false;
            for (var i = 0; i < 50; i++)
            {
                released = !NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == "NOX-TUN" &&
                    n.OperationalStatus == OperationalStatus.Up);
                if (released) break;
                await Task.Delay(100);
            }
            if (!released) throw new NoxException("NOX-TUN ещё активен после остановки ядра.");
            tunnelStarted = false;
        }
        if (sessionDirectory is { } folder)
        {
            // Only our random per-session directory; never recursive deletes on broad paths.
            foreach (var name in new[] { "xray.json", "tun.json", "proxy.json", "link.txt", "parsed.json", "checked.json" })
                try { File.Delete(Path.Combine(folder, name)); } catch { }
            try { Directory.Delete(folder); } catch { }
            sessionDirectory = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        lifetime?.Dispose();
        lifetime = null;
        job?.Dispose();
        binaries?.Dispose();
        binaries = null;
    }
}
